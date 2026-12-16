using CorreiosTracker.Services.Despacho;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Quartz;

namespace CorreiosTracker.Workers;

/// <summary>
/// Revisa os códigos AGUARDANDO_DESPACHO (o ValidadorJob só trabalha com PENDENTE). Roda em loop contínuo,
/// como os outros jobs; várias instâncias podem rodar juntas (SKIP LOCKED + carimbo despacho_verificado_em).
/// </summary>
[DisallowConcurrentExecution]
public class DespachoValidadorJob : IJob
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<DespachoValidadorJob> _logger;
    private readonly bool _habilitado;
    private readonly int _delayPollingMs;
    private readonly int _delayFalhaApiMs;
    private readonly int _tamanhoDeLote;

    public DespachoValidadorJob(
        IServiceScopeFactory scopeFactory,
        IHostApplicationLifetime lifetime,
        IConfiguration config,
        ILogger<DespachoValidadorJob> logger)
    {
        _scopeFactory    = scopeFactory;
        _lifetime        = lifetime;
        _logger          = logger;
        _habilitado      = config.GetValue<bool>("Despacho:ValidadorHabilitado", true);
        _delayPollingMs  = config.GetValue<int>("Despacho:DelayPollingMs", 60000);
        _delayFalhaApiMs = config.GetValue<int>("Validador:DelayLoteImaturoMs", 30000);
        _tamanhoDeLote   = config.GetValue<int>("Despacho:TamanhoDeLote", 30);
    }

    public async Task Execute(IJobExecutionContext context)
    {
        if (!_habilitado)
        {
            _logger.LogDebug("DespachoValidadorJob desabilitado nesta instância (Despacho:ValidadorHabilitado=false).");
            return;
        }

        _logger.LogInformation("=== DespachoValidadorJob iniciado (modo contínuo) ===");

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            context.CancellationToken, _lifetime.ApplicationStopping);
        var ct = linked.Token;

        try
        {
            // Cursor por id: percorre a fila de AGUARDANDO_DESPACHO em ordem e volta ao início no fim.
            var cursorId = 0;

            while (!ct.IsCancellationRequested)
            {
                await using var scope = _scopeFactory.CreateAsyncScope();
                var service   = scope.ServiceProvider.GetRequiredService<IDespachoValidadorService>();
                var resultado = await service.ValidarProximoLoteAsync(cursorId, ct);

                if (resultado.TeveCodigos)
                    cursorId = resultado.UltimoId;

                if (!resultado.TeveCodigos && cursorId > 0)
                {
                    _logger.LogInformation("[DESPACHO] ↺ Fim da fila (cursor {Cursor}) — voltando ao início", cursorId);
                    cursorId = 0;
                    continue;
                }

                if (!resultado.TeveCodigos)
                {
                    // Sem lote completo elegível agora (tudo revisado há pouco, ou menos de TamanhoDeLote
                    // códigos aguardando): espera juntar um lote inteiro.
                    _logger.LogInformation(
                        "[DESPACHO] ◌ Sem lote completo de {Lote} códigos para revisar — aguardando {Delay}s...",
                        _tamanhoDeLote, _delayPollingMs / 1000);
                    await Task.Delay(_delayPollingMs, ct);
                    continue;
                }

                if (resultado.FalhouApi)
                {
                    _logger.LogWarning("[DESPACHO] Lote não revisado (API falhou). Aguardando {Delay}s.", _delayFalhaApiMs / 1000);
                    await Task.Delay(_delayFalhaApiMs, ct);
                }
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("DespachoValidadorJob cancelado (shutdown).");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "DespachoValidadorJob falhou");
            throw new JobExecutionException(ex, refireImmediately: false);
        }
    }
}
