namespace CorreiosTracker.Services.Validator;

public record ValidacaoResult(
    int Total, int Validados, int Recolocados, bool FoiProdutivo,
    bool SuspeitaFronteira = false, int UltimoId = 0, int Aguardando = 0,
    IReadOnlyList<int>? IdsInvalidados = null)
{
    public static readonly ValidacaoResult Vazio = new(0, 0, 0, true);
    public bool TeveCodigos => Total > 0;
}

public interface IValidadorService
{
    /// <summary>
    /// Processa um único lote de até <c>TamanhoDeLoteCainiao</c> códigos PENDENTES com id maior que
    /// <paramref name="afterId"/>. <see cref="ValidacaoResult.UltimoId"/> é o maior id do lote,
    /// para o chamador usar como cursor do próximo lote.
    /// Retorna <see cref="ValidacaoResult.Vazio"/> quando não há mais códigos depois do cursor.
    /// </summary>
    Task<ValidacaoResult> ValidarProximoLoteAsync(int afterId = 0, CancellationToken ct = default);
}
