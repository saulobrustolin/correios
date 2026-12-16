using CorreiosTracker.Repositories;
using CorreiosTracker.Services.Cainiao;

namespace CorreiosTracker.Services.Despacho;

public class DespachoCidadeService : IDespachoCidadeService
{
    private const string Tag = "DESPACHO-CIDADE";

    private readonly ICodigoRepository _repo;
    private readonly CainiaoClient _cainiao;
    private readonly ILogger<DespachoCidadeService> _logger;
    private readonly int _tamanhoDeLote;
    private readonly int _retentativaMinutos;
    private readonly int _delayEntreRequisicoesMs;

    public DespachoCidadeService(
        ICodigoRepository repo,
        CainiaoClient cainiao,
        IConfiguration config,
        ILogger<DespachoCidadeService> logger)
    {
        _repo                    = repo;
        _cainiao                 = cainiao;
        _logger                  = logger;
        _tamanhoDeLote           = config.GetValue<int>("Despacho:TamanhoDeLoteCidade", 100);
        _retentativaMinutos      = config.GetValue<int>("Despacho:CidadeRetentativaMinutos", 360);
        _delayEntreRequisicoesMs = config.GetValue<int>("Despacho:DelayEntreRequisicoesMs", 0);
    }

    public async Task<DespachoCidadeResult> ResolverProximoLoteAsync(int afterId = 0, CancellationToken ct = default)
    {
        var codigos = await _repo.AcquireAguardandoSemCidadeBatchAsync(_tamanhoDeLote, afterId, _retentativaMinutos, ct);
        if (codigos.Count == 0)
            return DespachoCidadeResult.Vazio;

        var ultimoId = codigos.Max(c => c.Id);

        _logger.LogInformation(
            "[{Tag}] ▶ Lote de {Count} códigos aguardando despacho sem cidade | {Primeiro} → {Ultimo}",
            Tag, codigos.Count, codigos[0].CodigoPostal, codigos[^1].CodigoPostal);

        var resolvidos = 0;
        var idsApiFalhou = new List<int>();
        var idsConsultados = new HashSet<int>();   // já consultados nesta rodada (com ou sem cidade)

        try
        {
            // getCity.json aceita apenas UM código por requisição.
            for (var i = 0; i < codigos.Count; i++)
            {
                var codigo = codigos[i];

                var (cidade, apiFalhou) = await _cainiao.BuscarCidadeAsync(codigo.CodigoPostal, Tag, ct);
                idsConsultados.Add(codigo.Id);
                if (apiFalhou)
                    idsApiFalhou.Add(codigo.Id);

                if (cidade != null)
                {
                    // Grava por código: se a instância for encerrada, o que já foi resolvido não se perde.
                    await _repo.UpdateDestinoAguardandoAsync(codigo.Id, cidade, ct);
                    _logger.LogInformation("[{Tag}] ✔ {Codigo} → {Cidade}", Tag, codigo.CodigoPostal, cidade);
                    resolvidos++;
                }

                if (_delayEntreRequisicoesMs > 0 && i < codigos.Count - 1)
                    await Task.Delay(_delayEntreRequisicoesMs, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Encerramento: libera o carimbo só dos que NÃO chegaram a ser consultados e dos que falharam
            // por erro da API. Quem foi consultado e a Cainiao não tinha cidade mantém o carimbo (retenta
            // só depois do intervalo); quem foi resolvido já tem destino.
            var liberar = codigos.Where(c => !idsConsultados.Contains(c.Id)).Select(c => c.Id)
                                 .Concat(idsApiFalhou).ToList();
            await _repo.LiberarCidadeTentadaAsync(liberar, CancellationToken.None);
            _logger.LogWarning(
                "[{Tag}] ↩ Encerramento: {Count} códigos liberados para nova tentativa ({Consultados} já consultados mantidos)",
                Tag, liberar.Count, idsConsultados.Count - idsApiFalhou.Count);
            throw;
        }

        // Falha da API (rede, proxy, bloqueio) não é "sem cidade": libera o carimbo para tentar de novo logo.
        await _repo.LiberarCidadeTentadaAsync(idsApiFalhou, CancellationToken.None);

        _logger.LogInformation(
            "[{Tag}] ■ Lote concluído — resolvidos: {R} | sem cidade ainda: {S} (falha da API: {F})",
            Tag, resolvidos, codigos.Count - resolvidos, idsApiFalhou.Count);

        return new DespachoCidadeResult(codigos.Count, resolvidos, codigos.Count - resolvidos, ultimoId);
    }
}
