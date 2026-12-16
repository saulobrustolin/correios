using System.Net;
using System.Net.Http.Json;
using CorreiosTracker.Models.Cainiao;
using CorreiosTracker.Services.Traffic;

namespace CorreiosTracker.Services.Cainiao;

/// <summary>
/// Chamadas à Cainiao com retentativas, usadas pelos serviços do status AGUARDANDO_DESPACHO.
/// Todas passam pelo <see cref="ControleTrafego"/> (pausa em bloqueio, intervalo mínimo, limite de dados).
/// </summary>
public class CainiaoClient
{
    // Valor genérico devolvido pela Cainiao quando não há cidade para o código.
    private const string DestinoGenerico = "Destino";

    private readonly HttpClient _http;
    private readonly ControleTrafego _controle;
    private readonly ILogger<CainiaoClient> _logger;
    private readonly int _maxTentativas;
    private readonly int _delayFalhaMs;

    public CainiaoClient(
        IHttpClientFactory httpFactory,
        IConfiguration config,
        ControleTrafego controle,
        ILogger<CainiaoClient> logger)
    {
        _http          = httpFactory.CreateClient("cainiao");
        _controle      = controle;
        _logger        = logger;
        _maxTentativas = config.GetValue<int>("Validador:MaxTentativasLote", 3);
        _delayFalhaMs  = config.GetValue<int>("Validador:DelayFalhaMs", 3000);
    }

    /// <summary>detail.json com vários códigos de uma vez. Retorna null se todas as tentativas falharem.</summary>
    public async Task<List<CainiaoModule>?> BuscarDetalhesAsync(
        IReadOnlyList<string> mailNos, string tag, CancellationToken ct)
    {
        var url = $"/global/detail.json?mailNos={string.Join(',', mailNos)}";

        for (var tentativa = 1; tentativa <= _maxTentativas; tentativa++)
        {
            await _controle.AntesDeRequisicaoAsync(ct);

            try
            {
                _logger.LogInformation(
                    "[{Tag}] → GET {Url} (tentativa {N}/{Max})",
                    tag, new Uri(_http.BaseAddress!, url), tentativa, _maxTentativas);

                var resposta = await _http.GetFromJsonAsync<CainiaoResponse>(url, ct);
                if (resposta?.Module?.Count > 0)
                    return resposta.Module;

                _logger.LogWarning(
                    "[{Tag}] ← Resposta vazia da Cainiao (tentativa {N}/{Max})", tag, tentativa, _maxTentativas);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw; // encerramento: não é falha da API
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    "[{Tag}] ← Erro na requisição (tentativa {N}/{Max}): {Msg}", tag, tentativa, _maxTentativas, ex.Message);
            }

            if (tentativa < _maxTentativas)
                await Task.Delay(_delayFalhaMs, ct);
        }

        return null;
    }

    /// <summary>
    /// getCity.json de UM código (com vários ele devolve "Destino"). Retorna a cidade em caixa alta;
    /// Cidade = null com ApiFalhou = false significa "a Cainiao ainda não sabe a cidade", e
    /// ApiFalhou = true significa que todas as tentativas falharam (rede, proxy ou bloqueio).
    /// </summary>
    public async Task<(string? Cidade, bool ApiFalhou)> BuscarCidadeAsync(string mailNo, string tag, CancellationToken ct)
    {
        var url = $"/global/getCity.json?mailNo={Uri.EscapeDataString(mailNo)}&lang=pt-BR&language=pt-BR";

        for (var tentativa = 1; tentativa <= _maxTentativas; tentativa++)
        {
            await _controle.AntesDeRequisicaoAsync(ct);

            try
            {
                var resposta = await _http.GetFromJsonAsync<CainiaoCityResponse>(url, ct);
                if (resposta is { Success: true })
                    return (NormalizarCidade(resposta.Module), false);

                _logger.LogWarning(
                    "[{Tag}] ← {Codigo}: resposta sem sucesso (tentativa {N}/{Max})", tag, mailNo, tentativa, _maxTentativas);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    "[{Tag}] ← {Codigo}: erro na requisição (tentativa {N}/{Max}): {Msg}",
                    tag, mailNo, tentativa, _maxTentativas, ex.Message);
            }

            if (tentativa < _maxTentativas)
                await Task.Delay(_delayFalhaMs, ct);
        }

        return (null, true);
    }

    // "Rio+de+Janeiro" -> "RIO DE JANEIRO". null para vazio ou para o texto genérico "Destino".
    private static string? NormalizarCidade(string? module)
    {
        if (string.IsNullOrWhiteSpace(module)) return null;

        var cidade = WebUtility.UrlDecode(module).Trim();
        if (cidade.Length == 0) return null;
        if (cidade.Equals(DestinoGenerico, StringComparison.OrdinalIgnoreCase)) return null;

        return cidade.ToUpperInvariant();
    }
}
