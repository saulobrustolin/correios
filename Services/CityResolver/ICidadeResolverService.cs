namespace CorreiosTracker.Services.CityResolver;

public record CidadeResult(int Total, int Resolvidos, int SemEvento)
{
    public static readonly CidadeResult Vazio = new(0, 0, 0);
    public bool TeveCodigos => Total > 0;
}

public interface ICidadeResolverService
{
    /// <summary>
    /// Processa um único lote de códigos com status VALIDADO_SEM_CIDADE,
    /// consultando a cidade de cada código (uma requisição por código) na rota getCity.json da Cainiao.
    /// </summary>
    Task<CidadeResult> ResolverProximoLoteAsync(CancellationToken ct = default);
}
