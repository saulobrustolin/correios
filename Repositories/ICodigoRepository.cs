using CorreiosTracker.Models;

namespace CorreiosTracker.Repositories;

public interface ICodigoRepository
{
    // --- Gerador ---
    Task InsertBatchAsync(IReadOnlyList<string> codigos, CancellationToken ct = default);
    Task<EstadoGerador> GetEstadoGeradorAsync(int prefixoInicial, CancellationToken ct = default);
    Task SaveEstadoGeradorAsync(EstadoGerador estado, CancellationToken ct = default);

    // --- Validador (PROCESSANDO evita duplicação entre instâncias distribuídas) ---
    // afterId: só considera códigos com id maior que ele (cursor para avançar pela fila de PENDENTE).
    // cooldownMinutos: pula PENDENTE consultado (e ainda não pronto) há menos que isso, em todas as instâncias.
    Task<List<Codigo>> AcquirePendingBatchAsync(
        int size, int maxTentativas, int afterId = 0, int cooldownMinutos = 0, CancellationToken ct = default);
    Task UpdateValidacaoBatchAsync(IReadOnlyList<CodigoUpdate> updates, CancellationToken ct = default);
    Task IncrementTentativasPendenteAsync(IReadOnlyList<int> ids, int maxTentativas, CancellationToken ct = default);
    Task MarkAsInvalidoAsync(IReadOnlyList<int> ids, CancellationToken ct = default);
    Task RequeueProcessandoToPendenteAsync(IReadOnlyList<int> ids, CancellationToken ct = default);
    // Fronteira confirmada: devolve para PENDENTE os códigos que o validador marcou INVALIDO nessa sequência.
    Task ReverterInvalidosParaPendenteAsync(IReadOnlyList<int> ids, CancellationToken ct = default);

    // --- Cidade Resolver ---
    Task<List<Codigo>> AcquireSemCidadeBatchAsync(int size, int maxTentativas, CancellationToken ct = default);
    Task UpdateCidadeAsync(int id, string destino, CancellationToken ct = default);
    Task IncrementTentativasSemCidadeAsync(IReadOnlyList<int> ids, int maxTentativas, CancellationToken ct = default);

    // --- Aguardando despacho (validador de despacho + cidade do despacho) ---
    Task MarcarAguardandoDespachoAsync(IReadOnlyList<int> ids, CancellationToken ct = default);
    // apenasLoteCompleto: só devolve (e carimba) se houver 'size' códigos elegíveis; senão devolve lista vazia.
    Task<List<Codigo>> AcquireAguardandoBatchAsync(
        int size, int afterId, int revisaoMinutos, bool apenasLoteCompleto = true, CancellationToken ct = default);
    Task PromoverDespachoAsync(IReadOnlyList<int> ids, IReadOnlyList<DateOnly> postagens, CancellationToken ct = default);
    Task LiberarVerificacaoDespachoAsync(IReadOnlyList<int> ids, CancellationToken ct = default);
    Task<List<Codigo>> AcquireAguardandoSemCidadeBatchAsync(int size, int afterId, int retentativaMinutos, CancellationToken ct = default);
    Task UpdateDestinoAguardandoAsync(int id, string destino, CancellationToken ct = default);
    Task LiberarCidadeTentadaAsync(IReadOnlyList<int> ids, CancellationToken ct = default);

    // --- Manutenção ---
    Task RequeueStuckProcessandoAsync(int timeoutMinutos, CancellationToken ct = default);
    Task DevolverProcessandoAsync(IReadOnlyList<int> ids, CancellationToken ct = default);
    Task<Dictionary<string, long>> ContarPorStatusAsync(CancellationToken ct = default);

    // --- API ---
    Task<List<Codigo>> QueryValidadosAsync(DateOnly data, string? cidade, CancellationToken ct = default);
}
