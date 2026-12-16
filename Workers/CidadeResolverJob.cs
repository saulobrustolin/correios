using CorreiosTracker.Repositories;
using CorreiosTracker.Services.CityResolver;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Quartz;

namespace CorreiosTracker.Workers;

[DisallowConcurrentExecution]
public class CidadeResolverJob : IJob
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<CidadeResolverJob> _logger;
    private readonly int _delayLoteImaturoMs;
    private readonly int _delayPollingMs;
    private readonly int _timeoutProcessandoMinutos;

    public CidadeResolverJob(
        IServiceScopeFactory scopeFactory,
        IHostApplicationLifetime lifetime,
        IConfiguration config,
        ILogger<CidadeResolverJob> logger)
    {
        _scopeFactory              = scopeFactory;
        _lifetime                  = lifetime;
        _logger                    = logger;
        _delayLoteImaturoMs        = config.GetValue<int>("Validador:DelayLoteImaturoMs", 30000);
        _delayPollingMs            = config.GetValue<int>("Validador:DelayPollingMs", 5000);
        _timeoutProcessandoMinutos = config.GetValue<int>("Validador:TimeoutProcessandoMinutos", 15);
    }

    public async Task Execute(IJobExecutionContext context)
    {
        _logger.LogInformation("=== CidadeResolverJob iniciado (modo contínuo) ===");

        // Encerra também quando a aplicação é parada (Ctrl+C, arquivo de parada, limite de tráfego).
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            context.CancellationToken, _lifetime.ApplicationStopping);
        var ct = linked.Token;

        try
        {
            await using var setupScope = _scopeFactory.CreateAsyncScope();
            var repo = setupScope.ServiceProvider.GetRequiredService<ICodigoRepository>();
            await repo.RequeueStuckProcessandoAsync(_timeoutProcessandoMinutos, ct);
            var ultimoRequeue = DateTime.UtcNow;

            var totalResolvidos = 0;

            while (!ct.IsCancellationRequested)
            {
                // Recoloca na fila códigos presos em PROCESSANDO (instância que caiu/foi morta).
                if (DateTime.UtcNow - ultimoRequeue > TimeSpan.FromMinutes(_timeoutProcessandoMinutos))
                {
                    await repo.RequeueStuckProcessandoAsync(_timeoutProcessandoMinutos, ct);
                    ultimoRequeue = DateTime.UtcNow;
                }

                await using var scope   = _scopeFactory.CreateAsyncScope();
                var service             = scope.ServiceProvider.GetRequiredService<ICidadeResolverService>();
                var resultado           = await service.ResolverProximoLoteAsync(ct);

                if (!resultado.TeveCodigos)
                {
                    // Sem VALIDADO_SEM_CIDADE no momento — aguarda.
                    // Novos códigos nesse status chegam conforme o ValidadorJob processa.
                    _logger.LogInformation("[CIDADE] ◌ Sem códigos VALIDADO_SEM_CIDADE — aguardando {Delay}s...", _delayPollingMs / 1000);
                    await Task.Delay(_delayPollingMs, ct);
                    continue;
                }

                totalResolvidos += resultado.Resolvidos;

                if (resultado.Resolvidos == 0)
                {
                    _logger.LogWarning("Nenhuma cidade resolvida no lote. Aguardando {Delay}s.", _delayLoteImaturoMs / 1000);
                    await Task.Delay(_delayLoteImaturoMs, ct);
                }
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("CidadeResolverJob cancelado (shutdown).");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "CidadeResolverJob falhou");
            throw new JobExecutionException(ex, refireImmediately: false);
        }
    }
}
