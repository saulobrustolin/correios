namespace CorreiosTracker.Workers;

/// <summary>
/// Permite parar a instância de forma graciosa a partir de outro processo (o script
/// instancias.ps1): quando o arquivo <c>Instancia:ArquivoParada</c> aparece, a aplicação é encerrada
/// e os jobs devolvem à fila os códigos que estavam em processamento.
/// </summary>
public sealed class ParadaPorArquivoService : BackgroundService
{
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<ParadaPorArquivoService> _logger;
    private readonly string? _arquivo;

    public ParadaPorArquivoService(
        IHostApplicationLifetime lifetime,
        IConfiguration config,
        ILogger<ParadaPorArquivoService> logger)
    {
        _lifetime = lifetime;
        _logger   = logger;
        _arquivo  = config["Instancia:ArquivoParada"];
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (string.IsNullOrWhiteSpace(_arquivo))
            return;

        try
        {
            // Um arquivo de parada esquecido de uma execução anterior não pode matar a instância nova.
            if (File.Exists(_arquivo)) File.Delete(_arquivo);

            while (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);

                if (!File.Exists(_arquivo)) continue;

                try { File.Delete(_arquivo); } catch { /* o script também remove */ }
                _logger.LogWarning("[INSTANCIA] Pedido de parada recebido ({Arquivo}) — encerrando graciosamente...", _arquivo);
                _lifetime.StopApplication();
                return;
            }
        }
        catch (OperationCanceledException)
        {
            // encerramento normal
        }
    }
}
