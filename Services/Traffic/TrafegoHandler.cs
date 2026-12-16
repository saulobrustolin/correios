using System.IO.Compression;
using System.Net.Http.Headers;

namespace CorreiosTracker.Services.Traffic;

/// <summary>
/// Handler do HttpClient "cainiao":
/// - pede gzip (a resposta do detail.json cai de ~100 KB para ~30 KB a cada 30 códigos);
/// - descomprime aqui, para poder contar os bytes que realmente trafegaram (o que o proxy cobra);
/// - informa o <see cref="ControleTrafego"/> (consumo e detecção de bloqueio);
/// - trata uma página HTML no lugar do JSON (verificação anti-robô do Alibaba, devolvida com status 200)
///   como bloqueio: pausa a instância e lança uma exceção clara em vez de deixar o parser de JSON falhar.
/// </summary>
public sealed class TrafegoHandler : DelegatingHandler
{
    private readonly ControleTrafego _controle;

    public TrafegoHandler(ControleTrafego controle) => _controle = controle;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("gzip"));

        var response = await base.SendAsync(request, ct);
        long bytesNoFio = 0;
        var html = false;

        try
        {
            var bruto = await response.Content.ReadAsByteArrayAsync(ct);
            bytesNoFio = bruto.LongLength;
            var conteudo = bruto;

            if (response.Content.Headers.ContentEncoding.Any(e => e.Equals("gzip", StringComparison.OrdinalIgnoreCase)))
            {
                await using var origem  = new MemoryStream(bruto);
                await using var gzip    = new GZipStream(origem, CompressionMode.Decompress);
                using var descomprimido = new MemoryStream();
                await gzip.CopyToAsync(descomprimido, ct);
                conteudo = descomprimido.ToArray();

                var novo = new ByteArrayContent(conteudo);
                foreach (var cabecalho in response.Content.Headers)
                {
                    if (cabecalho.Key.Equals("Content-Encoding", StringComparison.OrdinalIgnoreCase) ||
                        cabecalho.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                        continue;

                    novo.Headers.TryAddWithoutValidation(cabecalho.Key, cabecalho.Value);
                }

                response.Content.Dispose();
                response.Content = novo;
            }

            html = ComecaComHtml(conteudo);
        }
        catch
        {
            _controle.Registrar(response.StatusCode, bytesNoFio);
            response.Dispose();
            throw;
        }

        _controle.Registrar(response.StatusCode, bytesNoFio, respostaHtml: html);

        if (html)
        {
            var status = response.StatusCode;
            response.Dispose();
            throw new HttpRequestException(
                "A Cainiao devolveu uma página HTML (verificação anti-robô) no lugar do JSON — provável bloqueio deste IP.",
                inner: null,
                statusCode: status);
        }

        return response;
    }

    // As rotas usadas (detail.json, getCity.json) devolvem JSON; um corpo que começa com '<' é página HTML.
    private static bool ComecaComHtml(byte[] dados)
    {
        var i = 0;
        // ignora BOM UTF-8 e espaços em branco iniciais
        if (dados.Length >= 3 && dados[0] == 0xEF && dados[1] == 0xBB && dados[2] == 0xBF) i = 3;

        for (; i < dados.Length && i < 256; i++)
        {
            var b = dados[i];
            if (b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') continue;
            return b == (byte)'<';
        }

        return false;
    }
}
