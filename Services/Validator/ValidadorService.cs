using System.Net.Http.Json;
using CorreiosTracker.Models;
using CorreiosTracker.Models.Cainiao;
using CorreiosTracker.Repositories;
using CorreiosTracker.Services.Traffic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace CorreiosTracker.Services.Validator;

public class ValidadorService : IValidadorService
{
    private readonly ICodigoRepository _repo;
    private readonly HttpClient _http;
    private readonly ControleTrafego _controle;
    private readonly ILogger<ValidadorService> _logger;

    private readonly int _tamanhoDeLote;
    private readonly int _maxTentativasIndividuais;
    private readonly int _maxTentativasLote;
    private readonly int _delayFalhaMs;
    private readonly double _limiarImaturo;
    private readonly double _limiarFronteira;
    private readonly int _cooldownMinutos;

    public ValidadorService(
        ICodigoRepository repo,
        IHttpClientFactory httpFactory,
        IConfiguration config,
        ControleTrafego controle,
        ILogger<ValidadorService> logger)
    {
        _repo                     = repo;
        _http                     = httpFactory.CreateClient("cainiao");
        _controle                 = controle;
        _logger                   = logger;
        _tamanhoDeLote            = config.GetValue<int>("Validador:TamanhoDeLoteCainiao", 30);
        _maxTentativasIndividuais = config.GetValue<int>("Validador:MaxTentativasIndividuais", 999999);
        _maxTentativasLote        = config.GetValue<int>("Validador:MaxTentativasLote", 3);
        _delayFalhaMs             = config.GetValue<int>("Validador:DelayFalhaMs", 3000);
        _limiarImaturo            = config.GetValue<double>("Validador:LimiarImaturo", 0.40);
        _limiarFronteira          = config.GetValue<double>("Validador:LimiarFronteira", 0.80);
        _cooldownMinutos          = config.GetValue<int>("Validador:CooldownRetentativaMinutos", 60);
    }

    public async Task<ValidacaoResult> ValidarProximoLoteAsync(int afterId = 0, CancellationToken ct = default)
    {
        var codigos = await _repo.AcquirePendingBatchAsync(
            _tamanhoDeLote, _maxTentativasIndividuais, afterId, _cooldownMinutos, ct);
        if (codigos.Count == 0)
            return ValidacaoResult.Vazio;

        try
        {
            return await ProcessarLoteAsync(codigos, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Instância sendo encerrada no meio do lote: devolve à fila o que ainda está PROCESSANDO,
            // para outra instância pegar sem esperar o timeout.
            await _repo.DevolverProcessandoAsync(codigos.Select(c => c.Id).ToList(), CancellationToken.None);
            _logger.LogWarning("[VALIDADOR] ↩ Encerramento: {Count} códigos do lote devolvidos à fila", codigos.Count);
            throw;
        }
    }

    private async Task<ValidacaoResult> ProcessarLoteAsync(List<Codigo> codigos, CancellationToken ct)
    {
        // RETURNING não garante ordem: usa o maior id como cursor do próximo lote.
        var ultimoId = codigos.Max(c => c.Id);

        var primeiro = codigos.First().CodigoPostal;
        var ultimo   = codigos.Last().CodigoPostal;

        _logger.LogInformation(
            "[VALIDADOR] ▶ Lote de {Count} códigos | {Primeiro} → {Ultimo}",
            codigos.Count, primeiro, ultimo);

        var mailNos = codigos.Select(c => c.CodigoPostal).ToList();
        var modulos = await FetchCainiaoWithRetriesAsync(mailNos, ct);

        if (modulos == null)
        {
            // A API falhou (rede, proxy ou bloqueio): os códigos NÃO foram consultados. Devolve à fila sem
            // penalidade e sem cooldown, para serem tentados assim que a API voltar.
            var ids = codigos.Select(c => c.Id).ToList();
            await _repo.DevolverProcessandoAsync(ids, CancellationToken.None);
            _logger.LogWarning(
                "[VALIDADOR] ✗ API falhou após {N} tentativas — {Count} códigos devolvidos à fila (sem penalidade)",
                _maxTentativasLote, ids.Count);
            return new ValidacaoResult(codigos.Count, 0, codigos.Count, false, UltimoId: ultimoId);
        }

        var updates      = new List<CodigoUpdate>();
        var idsInvalidos = new List<int>();   // Cainiao conhece o código mas não tem encomenda real
        var idsParaRetry = new List<int>();   // Cainiao não conhece o código — pode aparecer no futuro
        var idsAguardando = new List<int>();  // pedido real, vendedor ainda não despachou (sem eventos)
        var encontrados  = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var modulo in modulos)
        {
            if (string.IsNullOrEmpty(modulo.MailNo)) continue;
            encontrados.Add(modulo.MailNo);

            var match = codigos.FirstOrDefault(c =>
                c.CodigoPostal.Equals(modulo.MailNo, StringComparison.OrdinalIgnoreCase));
            if (match == null) continue;

            // detailList vazio/nulo = sem eventos.
            if (modulo.DetailList == null || modulo.DetailList.Count == 0)
            {
                // "Awaiting seller dispatch": o pedido existe, só não foi despachado. Sai da fila de PENDENTE
                // (este validador só trabalha com PENDENTE) e vai para AGUARDANDO_DESPACHO, que tem
                // validador e resolver de cidade próprios.
                if (modulo.AguardandoDespacho)
                {
                    _logger.LogDebug("[VALIDADOR] ⏳ {Codigo} — aguardando despacho", modulo.MailNo);
                    idsAguardando.Add(match.Id);
                    continue;
                }

                // Qualquer outro caso sem eventos (ex.: "Abnormal status") = sem encomenda real.
                _logger.LogDebug("[VALIDADOR] ✗ {Codigo} — descartado (sem encomenda)", modulo.MailNo);
                idsInvalidos.Add(match.Id);
                continue;
            }

            var postagem = ParsePostagemDate(modulo.DetailList);
            if (postagem == null)
            {
                // Tem eventos mas sem data de postagem legível — retentar mais tarde
                idsParaRetry.Add(match.Id);
                continue;
            }

            // A cidade não é mais extraída aqui: todo código validado segue como VALIDADO_SEM_CIDADE
            // e o CidadeResolverJob resolve a cidade via /global/getCity.json.
            _logger.LogInformation(
                "[VALIDADOR] ✔ {Codigo} — postagem: {Data}",
                modulo.MailNo, postagem.Value.ToString("yyyy-MM-dd"));

            updates.Add(new CodigoUpdate(match.Id, StatusCodigo.ValidadoSemCidade, postagem));
        }

        // Códigos que a Cainiao não retornou — ainda desconhecidos, retentar futuramente
        foreach (var c in codigos.Where(c => !encontrados.Contains(c.CodigoPostal)))
            idsParaRetry.Add(c.Id);

        // Detecta possível fronteira de emissão dos Correios:
        // se a maioria dos códigos que a API reconheceu voltou com detailList vazia,
        // é provável que esses códigos ainda não foram emitidos — não descartamos como INVALIDO.
        var razaoInvalidos     = codigos.Count > 0 ? (double)idsInvalidos.Count / codigos.Count : 0;
        var suspeitaFronteira  = razaoInvalidos >= _limiarFronteira;

        await _repo.UpdateValidacaoBatchAsync(updates, ct);
        await _repo.MarcarAguardandoDespachoAsync(idsAguardando, ct);
        await _repo.IncrementTentativasPendenteAsync(idsParaRetry, _maxTentativasIndividuais, ct);

        // Códigos sem encomenda viram INVALIDO na hora, mesmo em lote suspeito de fronteira. Quem decide
        // devolvê-los para PENDENTE é o ValidadorJob: só se a sequência de lotes suspeitos chegar ao
        // limite da fronteira (Gerador:LotesFronteira). Para isso o resultado devolve os ids invalidados.
        await _repo.MarkAsInvalidoAsync(idsInvalidos, ct);

        if (suspeitaFronteira)
        {
            _logger.LogWarning(
                "[VALIDADOR] ⚠ Lote suspeito de fronteira — {D} códigos sem encomenda marcados INVALIDO (razão: {R:P0}); " +
                "voltam para PENDENTE se a fronteira for confirmada",
                idsInvalidos.Count, razaoInvalidos);
        }

        var foiProdutivo = idsParaRetry.Count < codigos.Count * _limiarImaturo;

        _logger.LogInformation(
            "[VALIDADOR] ■ Lote concluído — validados (aguardando cidade): {V} | aguardando despacho: {A} | sem encomenda (INVALIDO): {D} | retry: {R} | produtivo: {P}",
            updates.Count, idsAguardando.Count, idsInvalidos.Count, idsParaRetry.Count, foiProdutivo ? "sim" : "não");

        return new ValidacaoResult(
            codigos.Count, updates.Count, idsParaRetry.Count, foiProdutivo, suspeitaFronteira, ultimoId,
            idsAguardando.Count, idsInvalidos);
    }

    private async Task<List<CainiaoModule>?> FetchCainiaoWithRetriesAsync(List<string> mailNos, CancellationToken ct)
    {
        var url = $"/global/detail.json?mailNos={string.Join(',', mailNos)}";

        for (var attempt = 1; attempt <= _maxTentativasLote; attempt++)
        {
            // Espera pausa por bloqueio / intervalo mínimo; lança OperationCanceledException no encerramento.
            await _controle.AntesDeRequisicaoAsync(ct);

            try
            {
                _logger.LogInformation(
                    "[VALIDADOR] → GET {Url} (tentativa {N}/{Max})",
                    new Uri(_http.BaseAddress!, url), attempt, _maxTentativasLote);

                var response = await _http.GetFromJsonAsync<CainiaoResponse>(url, ct);
                if (response?.Module?.Count > 0)
                    return response.Module;

                _logger.LogWarning(
                    "[VALIDADOR] ← Resposta vazia da Cainiao (tentativa {N}/{Max})",
                    attempt, _maxTentativasLote);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw; // encerramento: não é falha da API
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    "[VALIDADOR] ← Erro na requisição (tentativa {N}/{Max}): {Msg}",
                    attempt, _maxTentativasLote, ex.Message);
            }

            if (attempt < _maxTentativasLote)
                await Task.Delay(_delayFalhaMs, ct);
        }

        return null;
    }

    private static DateOnly? ParsePostagemDate(List<CainiaoDetail>? detailList)
    {
        if (detailList == null || detailList.Count == 0) return null;

        // O último elemento é o evento mais antigo (postagem inicial).
        // ParseTime() trata tanto string quanto Unix timestamp em ms.
        return detailList[^1].ParseTime();
    }
}
