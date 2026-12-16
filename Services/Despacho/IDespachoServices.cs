namespace CorreiosTracker.Services.Despacho;

public record DespachoResult(
    int Total, int Promovidos, int Invalidos, int Aguardando, int UltimoId, bool FalhouApi = false)
{
    public static readonly DespachoResult Vazio = new(0, 0, 0, 0, 0);
    public bool TeveCodigos => Total > 0;
}

public record DespachoCidadeResult(int Total, int Resolvidos, int SemCidade, int UltimoId)
{
    public static readonly DespachoCidadeResult Vazio = new(0, 0, 0, 0);
    public bool TeveCodigos => Total > 0;
}

/// <summary>
/// Revisa os códigos AGUARDANDO_DESPACHO no detail.json (em lote). Quando aparecem eventos com data,
/// o código sai desse status: VALIDADO (se já tem cidade) ou VALIDADO_SEM_CIDADE.
/// </summary>
public interface IDespachoValidadorService
{
    Task<DespachoResult> ValidarProximoLoteAsync(int afterId = 0, CancellationToken ct = default);
}

/// <summary>
/// Descobre a cidade (getCity.json, um código por requisição) dos códigos AGUARDANDO_DESPACHO sem destino.
/// O código continua AGUARDANDO_DESPACHO; só ganha o destino.
/// </summary>
public interface IDespachoCidadeService
{
    Task<DespachoCidadeResult> ResolverProximoLoteAsync(int afterId = 0, CancellationToken ct = default);
}
