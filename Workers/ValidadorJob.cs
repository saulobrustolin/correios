using CorreiosTracker.Repositories;
using CorreiosTracker.Services.Validator;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Quartz;

namespace CorreiosTracker.Workers;

// [DisallowConcurrentExecution] garante que apenas uma instância deste job roda por vez (por processo).
// Como o job nunca encerra (loop infinito), o Quartz simplesmente ignora os disparos
// subsequentes enquanto ele ainda está em execução — comportamento correto para polling contínuo.
// Várias instâncias (processos) podem rodar juntas: o SKIP LOCKED + status PROCESSANDO no banco
// garante que cada uma pegue códigos diferentes.
[DisallowConcurrentExecution]
public class ValidadorJob : IJob
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<ValidadorJob> _logger;
    private readonly int _delayLoteImaturoMs;
    private readonly int _delayPollingMs;
    private readonly int _timeoutProcessandoMinutos;
    private readonly int _lotesFronteira;
    private readonly int _pausaFronteiraMinutos;

    public ValidadorJob(
        IServiceScopeFactory scopeFactory,
        IHostApplicationLifetime lifetime,
        IConfiguration config,
        ILogger<ValidadorJob> logger)
    {
        _scopeFactory              = scopeFactory;
        _lifetime                  = lifetime;
        _logger                    = logger;
        _delayLoteImaturoMs        = config.GetValue<int>("Validador:DelayLoteImaturoMs", 30000);
        _delayPollingMs            = config.GetValue<int>("Validador:DelayPollingMs", 5000);
        _timeoutProcessandoMinutos = config.GetValue<int>("Validador:TimeoutProcessandoMinutos", 15);
        _lotesFronteira            = config.GetValue<int>("Gerador:LotesFronteira", 30);
        _pausaFronteiraMinutos     = config.GetValue<int>("Validador:PausaFronteiraMinutos", 30);
    }

    public async Task Execute(IJobExecutionContext context)
    {
        _logger.LogInformation("=== ValidadorJob iniciado (modo contínuo) ===");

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

            var totalValidados      = 0;
            var suspeitosConsecutivos = 0;

            // Ids dos códigos sem encomenda (já gravados como INVALIDO) da sequência atual de lotes
            // suspeitos. Se a sequência chegar ao limite da fronteira, voltam para PENDENTE; se um lote
            // com encomendas interromper a sequência, a lista é descartada e eles ficam INVALIDO.
            var invalidosDaSequencia = new List<int>();

            // Cursor por id: cada lote pega PENDENTE com id maior que o do lote anterior.
            // Assim, lotes suspeitos não são repetidos — o job avança pela fila, e só para
            // se N lotes DIFERENTES seguidos vierem sem encomenda. Códigos recolocados como
            // PENDENTE (ou em retry) ficam para trás do cursor e voltam na próxima passada.
            var cursorId = 0;

            while (!ct.IsCancellationRequested)
            {
                // Recoloca na fila códigos presos em PROCESSANDO (instância que caiu/foi morta).
                if (DateTime.UtcNow - ultimoRequeue > TimeSpan.FromMinutes(_timeoutProcessandoMinutos))
                {
                    await repo.RequeueStuckProcessandoAsync(_timeoutProcessandoMinutos, ct);
                    ultimoRequeue = DateTime.UtcNow;
                }

                await using var scope   = _scopeFactory.CreateAsyncScope();
                var service             = scope.ServiceProvider.GetRequiredService<IValidadorService>();
                var resultado           = await service.ValidarProximoLoteAsync(cursorId, ct);

                if (resultado.TeveCodigos)
                    cursorId = resultado.UltimoId;

                if (!resultado.TeveCodigos && cursorId > 0)
                {
                    // Chegou ao fim da fila: volta ao início para pegar o que ficou para trás.
                    _logger.LogInformation("[VALIDADOR] ↺ Fim da fila de PENDENTE (cursor {Cursor}) — voltando ao início", cursorId);
                    cursorId = 0;
                    continue;
                }

                if (!resultado.TeveCodigos)
                {
                    // Sem códigos PENDENTE no momento — aguarda e tenta de novo.
                    // Novos códigos podem chegar via GeradorJob a qualquer momento.
                    _logger.LogInformation("[VALIDADOR] ◌ Sem códigos PENDENTE — aguardando {Delay}s...", _delayPollingMs / 1000);
                    await Task.Delay(_delayPollingMs, ct);
                    continue;
                }

                totalValidados += resultado.Validados;

                if (resultado.SuspeitaFronteira)
                {
                    suspeitosConsecutivos++;
                    if (resultado.IdsInvalidados is { Count: > 0 })
                        invalidosDaSequencia.AddRange(resultado.IdsInvalidados);

                    _logger.LogWarning(
                        "[VALIDADOR] ⚠ Suspeita de fronteira ({N}/{Max} lotes consecutivos)",
                        suspeitosConsecutivos, _lotesFronteira);

                    if (suspeitosConsecutivos >= _lotesFronteira)
                    {
                        // Fronteira confirmada: os códigos dessa sequência voltam a ser PENDENTE.
                        await repo.ReverterInvalidosParaPendenteAsync(invalidosDaSequencia, CancellationToken.None);
                        _logger.LogWarning(
                            "[VALIDADOR] ↩ Fronteira confirmada: {Count} códigos de {N} lotes voltaram de INVALIDO para PENDENTE",
                            invalidosDaSequencia.Count, suspeitosConsecutivos);
                        invalidosDaSequencia.Clear();

                        if (_pausaFronteiraMinutos <= 0)
                        {
                            _logger.LogWarning(
                                "[VALIDADOR] ⛔ Fronteira de emissão dos Correios atingida após {N} lotes suspeitos — " +
                                "encerrando execução. Próximo disparo do Quartz retomará.",
                                suspeitosConsecutivos);
                            break;
                        }

                        // Pausa de verdade: repetir a varredura logo em seguida só gastaria dados/requisições
                        // consultando a mesma faixa que ainda não foi emitida.
                        _logger.LogWarning(
                            "[VALIDADOR] ⛔ Fronteira de emissão dos Correios atingida após {N} lotes suspeitos — " +
                            "pausando {Min} min antes de varrer de novo.",
                            suspeitosConsecutivos, _pausaFronteiraMinutos);

                        await Task.Delay(TimeSpan.FromMinutes(_pausaFronteiraMinutos), ct);
                        suspeitosConsecutivos = 0;
                        cursorId = 0;
                        continue;
                    }
                }
                else
                {
                    // Sequência interrompida por um lote com encomendas: não era fronteira, só um buraco.
                    // Os códigos sem encomenda dos lotes anteriores continuam INVALIDO.
                    suspeitosConsecutivos = 0;
                    invalidosDaSequencia.Clear();
                }

                if (!resultado.FoiProdutivo)
                {
                    _logger.LogWarning(
                        "Lote improdutivo. Aguardando {Delay}s antes do próximo lote.",
                        _delayLoteImaturoMs / 1000);
                    await Task.Delay(_delayLoteImaturoMs, ct);
                }
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("ValidadorJob cancelado (shutdown).");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ValidadorJob falhou");
            throw new JobExecutionException(ex, refireImmediately: false);
        }
    }
}
