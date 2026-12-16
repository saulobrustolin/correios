using CorreiosTracker.Models;
using CorreiosTracker.Models.Cainiao;
using CorreiosTracker.Repositories;
using CorreiosTracker.Services.Cainiao;

namespace CorreiosTracker.Services.Despacho;

public class DespachoValidadorService : IDespachoValidadorService
{
    private const string Tag = "DESPACHO";

    private readonly ICodigoRepository _repo;
    private readonly CainiaoClient _cainiao;
    private readonly ILogger<DespachoValidadorService> _logger;
    private readonly int _tamanhoDeLote;
    private readonly int _revisaoMinutos;
    private readonly bool _exigirLoteCompleto;

    public DespachoValidadorService(
        ICodigoRepository repo,
        CainiaoClient cainiao,
        IConfiguration config,
        ILogger<DespachoValidadorService> logger)
    {
        _repo           = repo;
        _cainiao        = cainiao;
        _logger         = logger;
        _tamanhoDeLote  = config.GetValue<int>("Despacho:TamanhoDeLote", 30);
        _revisaoMinutos = config.GetValue<int>("Despacho:RevisaoMinutos", 360);
        // Só faz a requisição quando há um lote inteiro (TamanhoDeLote) de códigos para revisar.
        _exigirLoteCompleto = config.GetValue<bool>("Despacho:ExigirLoteCompleto", true);
    }

    public async Task<DespachoResult> ValidarProximoLoteAsync(int afterId = 0, CancellationToken ct = default)
    {
        var codigos = await _repo.AcquireAguardandoBatchAsync(
            _tamanhoDeLote, afterId, _revisaoMinutos, _exigirLoteCompleto, ct);
        if (codigos.Count == 0)
            return DespachoResult.Vazio;

        try
        {
            return await ProcessarLoteAsync(codigos, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Encerramento no meio do lote: libera o carimbo para outra instância revisar já.
            await _repo.LiberarVerificacaoDespachoAsync(codigos.Select(c => c.Id).ToList(), CancellationToken.None);
            _logger.LogWarning("[{Tag}] ↩ Encerramento: {Count} códigos do lote liberados para nova revisão", Tag, codigos.Count);
            throw;
        }
    }

    private async Task<DespachoResult> ProcessarLoteAsync(List<Codigo> codigos, CancellationToken ct)
    {
        var ultimoId = codigos.Max(c => c.Id);

        _logger.LogInformation(
            "[{Tag}] ▶ Revisando {Count} códigos aguardando despacho | {Primeiro} → {Ultimo}",
            Tag, codigos.Count, codigos[0].CodigoPostal, codigos[^1].CodigoPostal);

        var modulos = await _cainiao.BuscarDetalhesAsync(codigos.Select(c => c.CodigoPostal).ToList(), Tag, ct);
        if (modulos == null)
        {
            // API falhou (rede, proxy ou bloqueio): não foram revisados — libera para tentar de novo.
            await _repo.LiberarVerificacaoDespachoAsync(codigos.Select(c => c.Id).ToList(), CancellationToken.None);
            _logger.LogWarning("[{Tag}] ✗ API falhou — {Count} códigos liberados para nova revisão", Tag, codigos.Count);
            return new DespachoResult(codigos.Count, 0, 0, codigos.Count, ultimoId, FalhouApi: true);
        }

        var idsPromover   = new List<int>();
        var postagens     = new List<DateOnly>();
        var idsInvalidos  = new List<int>();

        foreach (var modulo in modulos)
        {
            if (string.IsNullOrEmpty(modulo.MailNo)) continue;

            var codigo = codigos.FirstOrDefault(c =>
                c.CodigoPostal.Equals(modulo.MailNo, StringComparison.OrdinalIgnoreCase));
            if (codigo == null) continue;

            if (modulo.DetailList is { Count: > 0 })
            {
                var postagem = modulo.PostagemDate();
                if (postagem != null)
                {
                    idsPromover.Add(codigo.Id);
                    postagens.Add(postagem.Value);
                    _logger.LogInformation("[{Tag}] ✔ {Codigo} — despachado, postagem: {Data:yyyy-MM-dd}", Tag, modulo.MailNo, postagem.Value);
                }
                // com eventos mas sem data legível: continua aguardando (revisa no próximo ciclo)
                continue;
            }

            if (string.Equals(modulo.StatusDesc, "Abnormal status", StringComparison.OrdinalIgnoreCase))
            {
                // Mesmo critério do resolver de cidade: status anormal = código descartado.
                idsInvalidos.Add(codigo.Id);
                _logger.LogInformation("[{Tag}] ✗ {Codigo} — descartado (Abnormal status)", Tag, modulo.MailNo);
            }
            // senão: segue aguardando despacho
        }

        await _repo.PromoverDespachoAsync(idsPromover, postagens, ct);
        await _repo.MarkAsInvalidoAsync(idsInvalidos, ct);

        var aguardando = codigos.Count - idsPromover.Count - idsInvalidos.Count;
        _logger.LogInformation(
            "[{Tag}] ■ Lote concluído — promovidos: {P} | ainda aguardando: {A} | descartados: {D}",
            Tag, idsPromover.Count, aguardando, idsInvalidos.Count);

        return new DespachoResult(codigos.Count, idsPromover.Count, idsInvalidos.Count, aguardando, ultimoId);
    }
}
