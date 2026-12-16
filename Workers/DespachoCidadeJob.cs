using CorreiosTracker.Services.Despacho;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Quartz;

namespace CorreiosTracker.Workers;

/// <summary>
/// Descobre a cidade dos códigos AGUARDANDO_DESPACHO ainda sem destino (um getCity por código).
/// Roda em loop contínuo; várias instâncias podem rodar juntas (SKIP LOCKED + carimbo cidade_tentada_em).
/// </summary>
[DisallowConcurrentExecution]
public class DespachoCidadeJob : IJob
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<DespachoCidadeJob> _logger;
    private readonly bool _habilitado;
    private readonly int _delayPollingMs;

    public DespachoCidadeJob(
        IServiceScopeFactory scopeFactory,
        IHostApplicationLifetime lifetime,
        IConfiguration config,
        ILogger<DespachoCidadeJob> logger)
    {
        _scopeFactory   = scopeFactory;
        _lifetime       = lifetime;
        _logger         = logger;
        _habilitado     = config.GetValue<bool>("Despacho:CidadeHabilitada", true);
        _delayPollingMs = config.GetValue<int>("Despacho:DelayPollingMs", 60000);
    }

    public async Task Execute(IJobExecutionContext context)
    {
        if (!_habilitado)
        {
            _logger.LogDebug("DespachoCidadeJob desabilitado nesta instância (Despacho:CidadeHabilitada=false).");
            return;
        }

        _logger.LogInformation("=== DespachoCidadeJob iniciado (modo contínuo) ===");

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            context.CancellationToken, _lifetime.ApplicationStopping);
        var ct = linked.Token;

        try
        {
            var cursorId = 0;

            while (!ct.IsCancellationRequested)
            {
                await using var scope = _scopeFactory.CreateAsyncScope();
                var service   = scope.ServiceProvider.GetRequiredService<IDespachoCidadeService>();
                var resultado = await service.ResolverProximoLoteAsync(cursorId, ct);

                if (resultado.TeveCodigos)
                    cursorId = resultado.UltimoId;

                if (!resultado.TeveCodigos && cursorId > 0)
                {
                    _logger.LogInformation("[DESPACHO-CIDADE] ↺ Fim da fila (cursor {Cursor}) — voltando ao início", cursorId);
                    cursorId = 0;
                    continue;
                }

                if (!resultado.TeveCodigos)
                {
                    _logger.LogInformation("[DESPACHO-CIDADE] ◌ Nenhum código sem cidade agora — aguardando {Delay}s...", _delayPollingMs / 1000);
                    await Task.Delay(_delayPollingMs, ct);
                }
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("DespachoCidadeJob cancelado (shutdown).");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "DespachoCidadeJob falhou");
            throw new JobExecutionException(ex, refireImmediately: false);
        }
    }
}
