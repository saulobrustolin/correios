using System.Net;
using System.Net.Http.Json;
using CorreiosTracker.Models.Cainiao;
using CorreiosTracker.Repositories;
using CorreiosTracker.Services.Traffic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace CorreiosTracker.Services.CityResolver;

public class CidadeResolverService : ICidadeResolverService
{
    // Valor genérico devolvido pela Cainiao quando não há cidade para o código.
    private const string DestinoGenerico = "Destino";

    private readonly ICodigoRepository _repo;
    private readonly HttpClient _http;
    private readonly ControleTrafego _controle;
    private readonly ILogger<CidadeResolverService> _logger;

    private readonly int _tamanhoDeLote;
    private readonly int _maxTentativasIndividuais;
    private readonly int _maxTentativasRequisicao;
    private readonly int _delayFalhaMs;
    private readonly int _delayEntreRequisicoesMs;

    public CidadeResolverService(
        ICodigoRepository repo,
        IHttpClientFactory httpFactory,
        IConfiguration config,
        ControleTrafego controle,
        ILogger<CidadeResolverService> logger)
    {
        _repo                     = repo;
        _http                     = httpFactory.CreateClient("cainiao");
        _controle                 = controle;
        _logger                   = logger;
        _tamanhoDeLote            = config.GetValue<int>("Validador:TamanhoDeLoteCidade", 100);
        _maxTentativasIndividuais = config.GetValue<int>("Validador:MaxTentativasIndividuais", 999999);
        _maxTentativasRequisicao  = config.GetValue<int>("Validador:MaxTentativasLote", 3);
        _delayFalhaMs             = config.GetValue<int>("Validador:DelayFalhaMs", 3000);
        _delayEntreRequisicoesMs  = config.GetValue<int>("Validador:DelayEntreRequisicoesCidadeMs", 0);
    }

    public async Task<CidadeResult> ResolverProximoLoteAsync(CancellationToken ct = default)
    {
        var codigos = await _repo.AcquireSemCidadeBatchAsync(_tamanhoDeLote, _maxTentativasIndividuais, ct);
        if (codigos.Count == 0)
            return CidadeResult.Vazio;

        _logger.LogInformation(
            "[CIDADE] ▶ Lote de {Count} códigos | {Primeiro} → {Ultimo}",
            codigos.Count, codigos.First().CodigoPostal, codigos.Last().CodigoPostal);

        var resolvidos = 0;
        var semCidade  = new List<int>();

        try
        {
            // A rota getCity.json aceita apenas UM código por requisição
            // (com vários códigos ela devolve "Destino"), então o lote é processado em sequência.
            for (var i = 0; i < codigos.Count; i++)
            {
                var codigo = codigos[i];

                var cidade = await BuscarCidadeAsync(codigo.CodigoPostal, ct);
                if (cidade != null)
                {
                    // Grava por código: se o job for interrompido, o que já foi resolvido não se perde.
                    await _repo.UpdateCidadeAsync(codigo.Id, cidade, ct);
                    _logger.LogInformation("[CIDADE] ✔ {Codigo} → {Cidade}", codigo.CodigoPostal, cidade);
                    resolvidos++;
                }
                else
                {
                    semCidade.Add(codigo.Id);
                }

                if (_delayEntreRequisicoesMs > 0 && i < codigos.Count - 1)
                    await Task.Delay(_delayEntreRequisicoesMs, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Instância sendo encerrada: o que já foi resolvido está gravado; o resto volta para a fila.
            await _repo.DevolverProcessandoAsync(codigos.Select(c => c.Id).ToList(), CancellationToken.None);
            _logger.LogWarning("[CIDADE] ↩ Encerramento: {Count} códigos não resolvidos devolvidos à fila", codigos.Count - resolvidos);
            throw;
        }

        await _repo.IncrementTentativasSemCidadeAsync(semCidade, _maxTentativasIndividuais, ct);

        _logger.LogInformation(
            "[CIDADE] ■ Lote concluído — resolvidos: {R} | sem cidade ainda: {S}",
            resolvidos, semCidade.Count);

        return new CidadeResult(codigos.Count, resolvidos, semCidade.Count);
    }

    /// <summary>
    /// Consulta a cidade de um único código. Retorna null se a Cainiao não souber a cidade
    /// ou se todas as tentativas falharem.
    /// </summary>
    private async Task<string?> BuscarCidadeAsync(string mailNo, CancellationToken ct)
    {
        var url = $"/global/getCity.json?mailNo={Uri.EscapeDataString(mailNo)}&lang=pt-BR&language=pt-BR";

        for (var tentativa = 1; tentativa <= _maxTentativasRequisicao; tentativa++)
        {
            // Espera pausa por bloqueio / intervalo mínimo; lança OperationCanceledException no encerramento.
            await _controle.AntesDeRequisicaoAsync(ct);

            try
            {
                var response = await _http.GetFromJsonAsync<CainiaoCityResponse>(url, ct);

                if (response is { Success: true })
                    return NormalizarCidade(response.Module);

                _logger.LogWarning(
                    "[CIDADE] ← {Codigo}: resposta sem sucesso (tentativa {N}/{Max})",
                    mailNo, tentativa, _maxTentativasRequisicao);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw; // shutdown: não tratar como falha da API
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    "[CIDADE] ← {Codigo}: erro na requisição (tentativa {N}/{Max}): {Msg}",
                    mailNo, tentativa, _maxTentativasRequisicao, ex.Message);
            }

            if (tentativa < _maxTentativasRequisicao)
                await Task.Delay(_delayFalhaMs, ct);
        }

        return null;
    }

    // "Rio+de+Janeiro" -> "RIO DE JANEIRO". Retorna null para vazio ou para o texto genérico "Destino".
    // Mantém caixa alta para ser consistente com as cidades já gravadas pelo fluxo anterior.
    private static string? NormalizarCidade(string? module)
    {
        if (string.IsNullOrWhiteSpace(module)) return null;

        var cidade = WebUtility.UrlDecode(module).Trim();
        if (cidade.Length == 0) return null;
        if (cidade.Equals(DestinoGenerico, StringComparison.OrdinalIgnoreCase)) return null;

        return cidade.ToUpperInvariant();
    }
}
