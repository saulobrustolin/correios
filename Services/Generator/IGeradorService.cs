namespace CorreiosTracker.Services.Generator;

public record GeradorResult(int CodigosGerados, int PrefixoConcluido, int ProximoPrefixo);

public interface IGeradorService
{
    Task<GeradorResult> GerarBlocoAsync(CancellationToken ct = default);
}
