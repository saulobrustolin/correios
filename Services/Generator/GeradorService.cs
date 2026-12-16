using CorreiosTracker.Models;
using CorreiosTracker.Repositories;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace CorreiosTracker.Services.Generator;

public class GeradorService : IGeradorService
{
    private readonly ICodigoRepository _repo;
    private readonly ILogger<GeradorService> _logger;
    private readonly int _prefixoInicial;
    private readonly int _tamanhoDeLote;

    // Pesos Módulo 11 padrão dos Correios
    private static readonly int[] Pesos = [8, 6, 4, 2, 3, 5, 9, 7];

    public GeradorService(ICodigoRepository repo, IConfiguration config, ILogger<GeradorService> logger)
    {
        _repo          = repo;
        _logger        = logger;
        _prefixoInicial = config.GetValue<int>("Gerador:PrefixoInicial", 909);
        _tamanhoDeLote  = config.GetValue<int>("Gerador:TamanhoDeLote", 1000);
    }

    public async Task<GeradorResult> GerarBlocoAsync(CancellationToken ct = default)
    {
        var estado = await _repo.GetEstadoGeradorAsync(_prefixoInicial, ct);

        // Prefixo numérico ocupa exatamente 3 dígitos no código (formato: LLnnnNNNNNdBR = 13 chars).
        // Ao chegar em 1000 o código ultrapassaria VARCHAR(13). Nesse ponto todos os blocos
        // do prefixo de letras atual foram esgotados — altere prefixo_letras no banco para continuar.
        if (estado.PrefixoAtual > 999)
        {
            _logger.LogWarning(
                "[GERADOR] Prefixo {P} esgotado (máximo 999). " +
                "Altere prefixo_letras no banco de dados para continuar a geração com novas letras.",
                estado.PrefixoAtual);
            return new GeradorResult(0, estado.PrefixoAtual, estado.PrefixoAtual);
        }

        _logger.LogInformation(
            "Iniciando geração. Prefixo: {Letras}{Prefixo:D3}, próximo número: {Proximo}",
            estado.PrefixoLetras, estado.PrefixoAtual, estado.UltimoNumeroGerado + 1);

        var lote = new List<string>(_tamanhoDeLote);
        var totalGerados = 0;

        for (var i = estado.UltimoNumeroGerado + 1; i <= 99999; i++)
        {
            lote.Add(GerarCodigoCompleto(estado.PrefixoLetras, estado.PrefixoAtual, i));

            if (lote.Count >= _tamanhoDeLote)
            {
                await _repo.InsertBatchAsync(lote, ct);
                totalGerados += lote.Count;
                estado.UltimoNumeroGerado = i;
                await _repo.SaveEstadoGeradorAsync(estado, ct);
                _logger.LogInformation("Lote salvo. Progresso: {N}/100000 do prefixo {P}", i + 1, estado.PrefixoAtual);
                lote.Clear();
            }
        }

        if (lote.Count > 0)
        {
            await _repo.InsertBatchAsync(lote, ct);
            totalGerados += lote.Count;
        }

        var prefixoConcluido = estado.PrefixoAtual;
        estado.PrefixoAtual        = estado.PrefixoAtual + 1;
        estado.UltimoNumeroGerado  = -1;
        await _repo.SaveEstadoGeradorAsync(estado, ct);

        _logger.LogInformation(
            "Bloco do prefixo {Prefixo} concluído. {Total} códigos gerados. Próximo prefixo: {Proximo}",
            prefixoConcluido, totalGerados, estado.PrefixoAtual);

        return new GeradorResult(totalGerados, prefixoConcluido, estado.PrefixoAtual);
    }

    // ---------------------------------------------------------------------------
    // Algoritmo Módulo 11 (Correios)
    // Formato: NN[prefixo:3d][numero:5d][dv]BR
    // ---------------------------------------------------------------------------

    internal static string GerarCodigoCompleto(string letras, int prefixo, int numero)
    {
        var corpo = $"{prefixo:D3}{numero:D5}";
        var dv    = CalcularDigitoVerificador(corpo);
        return $"{letras}{corpo}{dv}BR";
    }

    internal static char CalcularDigitoVerificador(string oitoDigitos)
    {
        var soma = 0;
        for (var i = 0; i < 8; i++)
            soma += (oitoDigitos[i] - '0') * Pesos[i];

        var resto = soma % 11;
        return resto switch
        {
            0 => '5',
            1 => '0',
            _ => (char)('0' + (11 - resto))
        };
    }
}
