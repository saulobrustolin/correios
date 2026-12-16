using CorreiosTracker.Services.Generator;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Quartz;

namespace CorreiosTracker.Workers;

[DisallowConcurrentExecution]
public class GeradorJob : IJob
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<GeradorJob> _logger;
    private readonly bool _habilitado;

    public GeradorJob(
        IServiceScopeFactory scopeFactory,
        IHostApplicationLifetime lifetime,
        IConfiguration config,
        ILogger<GeradorJob> logger)
    {
        _scopeFactory = scopeFactory;
        _lifetime     = lifetime;
        _logger       = logger;
        // Com várias instâncias, só UMA deve gerar códigos (as outras usam Gerador:Habilitado=false).
        _habilitado   = config.GetValue<bool>("Gerador:Habilitado", true);
    }

    public async Task Execute(IJobExecutionContext context)
    {
        if (!_habilitado)
        {
            _logger.LogDebug("GeradorJob desabilitado nesta instância (Gerador:Habilitado=false).");
            return;
        }

        _logger.LogInformation("=== GeradorJob iniciado ===");

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            context.CancellationToken, _lifetime.ApplicationStopping);

        try
        {
            await using var scope   = _scopeFactory.CreateAsyncScope();
            var service             = scope.ServiceProvider.GetRequiredService<IGeradorService>();
            var resultado           = await service.GerarBlocoAsync(linked.Token);

            _logger.LogInformation(
                "=== GeradorJob concluído. {Total} códigos gerados. Próximo prefixo: {Proximo} ===",
                resultado.CodigosGerados, resultado.ProximoPrefixo);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            _logger.LogWarning("GeradorJob cancelado (shutdown). O progresso já salvo é retomado na próxima execução.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "GeradorJob falhou");
            throw new JobExecutionException(ex, refireImmediately: false);
        }
    }
}
