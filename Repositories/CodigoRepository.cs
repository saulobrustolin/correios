using CorreiosTracker.Models;
using Npgsql;
using NpgsqlTypes;

namespace CorreiosTracker.Repositories;

public class CodigoRepository : ICodigoRepository
{
    private readonly NpgsqlDataSource _ds;

    public CodigoRepository(NpgsqlDataSource ds) => _ds = ds;

    // ---------------------------------------------------------------------------
    // Gerador
    // ---------------------------------------------------------------------------

    public async Task InsertBatchAsync(IReadOnlyList<string> codigos, CancellationToken ct = default)
    {
        if (codigos.Count == 0) return;

        await using var conn = await _ds.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO codigos (codigo)
            SELECT UNNEST(@codigos::varchar[])
            ON CONFLICT (codigo) DO NOTHING
            """;
        cmd.Parameters.AddWithValue("codigos", codigos.ToArray());
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<EstadoGerador> GetEstadoGeradorAsync(int prefixoInicial, CancellationToken ct = default)
    {
        await using var conn = await _ds.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT prefixo_atual, ultimo_numero_gerado, prefixo_letras FROM estado_gerador WHERE id = 1";

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (await reader.ReadAsync(ct))
            return new EstadoGerador
            {
                PrefixoAtual        = reader.GetInt32(0),
                UltimoNumeroGerado  = reader.GetInt32(1),
                PrefixoLetras       = reader.GetString(2)
            };

        return new EstadoGerador { PrefixoAtual = prefixoInicial, UltimoNumeroGerado = -1 };
    }

    public async Task SaveEstadoGeradorAsync(EstadoGerador estado, CancellationToken ct = default)
    {
        await using var conn = await _ds.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO estado_gerador (id, prefixo_atual, ultimo_numero_gerado, prefixo_letras)
            VALUES (1, @prefixo, @ultimo, @letras)
            ON CONFLICT (id) DO UPDATE SET
                prefixo_atual        = EXCLUDED.prefixo_atual,
                ultimo_numero_gerado = EXCLUDED.ultimo_numero_gerado,
                prefixo_letras       = EXCLUDED.prefixo_letras,
                atualizado_em        = NOW()
            """;
        cmd.Parameters.AddWithValue("prefixo", estado.PrefixoAtual);
        cmd.Parameters.AddWithValue("ultimo", estado.UltimoNumeroGerado);
        cmd.Parameters.AddWithValue("letras", estado.PrefixoLetras);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // ---------------------------------------------------------------------------
    // Validador
    // ---------------------------------------------------------------------------

    public async Task<List<Codigo>> AcquirePendingBatchAsync(
        int size, int maxTentativas, int afterId = 0, int cooldownMinutos = 0, CancellationToken ct = default)
    {
        await using var conn = await _ds.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        // O UPDATE atomicamente marca os registros como PROCESSANDO enquanto os bloqueia com SKIP LOCKED.
        // Instâncias em servidores diferentes nunca receberão as mesmas linhas.
        //
        // Cooldown: atualizado_em marca a última vez que o código foi realmente consultado e ainda não
        // estava pronto (volta para PENDENTE com atualizado_em = NOW()). Esses códigos ficam de fora por
        // @cooldownMinutos, em TODAS as instâncias e mesmo após reiniciar. Código nunca consultado tem
        // atualizado_em = criado_em (os dois DEFAULT NOW() do mesmo INSERT) e entra direto.
        cmd.CommandText = """
            WITH batch AS (
                SELECT id FROM codigos
                WHERE status = 'PENDENTE'
                  AND tentativas_validacao < @maxTentativas
                  AND id > @afterId
                  AND (atualizado_em = criado_em
                       OR atualizado_em < NOW() - (@cooldownMinutos * INTERVAL '1 minute'))
                ORDER BY id
                LIMIT @size
                FOR UPDATE SKIP LOCKED
            )
            UPDATE codigos
            SET status = 'PROCESSANDO', atualizado_em = NOW()
            FROM batch
            WHERE codigos.id = batch.id
            RETURNING codigos.id, codigos.codigo, codigos.tentativas_validacao, codigos.criado_em
            """;
        cmd.Parameters.AddWithValue("size", size);
        cmd.Parameters.AddWithValue("maxTentativas", maxTentativas);
        cmd.Parameters.AddWithValue("afterId", afterId);
        cmd.Parameters.AddWithValue("cooldownMinutos", cooldownMinutos);
        return await ReadCodigosAsync(cmd, ct);
    }

    public async Task UpdateValidacaoBatchAsync(IReadOnlyList<CodigoUpdate> updates, CancellationToken ct = default)
    {
        if (updates.Count == 0) return;

        var ids       = updates.Select(u => u.Id).ToArray();
        var statuses  = updates.Select(u => u.Status.ToDbString()).ToArray();
        // DateOnly?[] com NpgsqlDbType explícito — evita InvalidCastException com object[] no Npgsql 9
        var postagens = updates.Select(u => u.Postagem).ToArray();
        var destinos  = updates.Select(u => u.Destino).ToArray();

        await using var conn = await _ds.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE codigos
            SET status                = v.status,
                postagem              = v.postagem,
                destino               = COALESCE(v.destino, codigos.destino),
                tentativas_validacao  = 0,
                atualizado_em         = NOW()
            FROM UNNEST(@ids, @statuses, @postagens, @destinos) AS v(id, status, postagem, destino)
            WHERE codigos.id = v.id
            """;
        cmd.Parameters.Add(new NpgsqlParameter("ids",       NpgsqlDbType.Array | NpgsqlDbType.Integer) { Value = ids });
        cmd.Parameters.Add(new NpgsqlParameter("statuses",  NpgsqlDbType.Array | NpgsqlDbType.Varchar) { Value = statuses });
        cmd.Parameters.Add(new NpgsqlParameter("postagens", NpgsqlDbType.Array | NpgsqlDbType.Date)    { Value = postagens });
        cmd.Parameters.Add(new NpgsqlParameter("destinos",  NpgsqlDbType.Array | NpgsqlDbType.Varchar) { Value = destinos });
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task IncrementTentativasPendenteAsync(IReadOnlyList<int> ids, int maxTentativas, CancellationToken ct = default)
    {
        if (ids.Count == 0) return;

        await using var conn = await _ds.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            UPDATE codigos
            SET tentativas_validacao = tentativas_validacao + 1,
                status = CASE
                    WHEN (tentativas_validacao + 1) >= @max THEN 'INVALIDO'
                    ELSE 'PENDENTE'
                END,
                atualizado_em = NOW()
            WHERE id = ANY(@ids)
            """;
        cmd.Parameters.AddWithValue("ids", ids.ToArray());
        cmd.Parameters.AddWithValue("max", maxTentativas);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task MarkAsInvalidoAsync(IReadOnlyList<int> ids, CancellationToken ct = default)
    {
        if (ids.Count == 0) return;

        await using var conn = await _ds.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE codigos
            SET status        = 'INVALIDO',
                atualizado_em = NOW()
            WHERE id = ANY(@ids)
            """;
        cmd.Parameters.AddWithValue("ids", ids.ToArray());
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // Retorna códigos de PROCESSANDO para PENDENTE sem penalidade de tentativas.
    // Usado quando se detecta que os códigos ainda não foram emitidos pelos Correios.
    public async Task RequeueProcessandoToPendenteAsync(IReadOnlyList<int> ids, CancellationToken ct = default)
    {
        if (ids.Count == 0) return;

        await using var conn = await _ds.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE codigos
            SET status        = 'PENDENTE',
                atualizado_em = NOW()
            WHERE id = ANY(@ids)
            """;
        cmd.Parameters.AddWithValue("ids", ids.ToArray());
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // Fronteira de emissão confirmada (limite de lotes suspeitos seguidos): os códigos sem encomenda dessa
    // sequência, que foram gravados como INVALIDO, voltam para PENDENTE. atualizado_em = NOW() aplica o
    // cooldown (acabaram de ser consultados). Só mexe em quem ainda está INVALIDO.
    public async Task ReverterInvalidosParaPendenteAsync(IReadOnlyList<int> ids, CancellationToken ct = default)
    {
        if (ids.Count == 0) return;

        await using var conn = await _ds.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE codigos
            SET status               = 'PENDENTE',
                tentativas_validacao = 0,
                atualizado_em        = NOW()
            WHERE id = ANY(@ids)
              AND status = 'INVALIDO'
            """;
        cmd.Parameters.AddWithValue("ids", ids.ToArray());
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // ---------------------------------------------------------------------------
    // Cidade Resolver
    // ---------------------------------------------------------------------------

    public async Task<List<Codigo>> AcquireSemCidadeBatchAsync(int size, int maxTentativas, CancellationToken ct = default)
    {
        await using var conn = await _ds.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            WITH batch AS (
                SELECT id FROM codigos
                WHERE status = 'VALIDADO_SEM_CIDADE'
                  AND tentativas_validacao < @maxTentativas
                ORDER BY atualizado_em ASC, id ASC
                LIMIT @size
                FOR UPDATE SKIP LOCKED
            )
            UPDATE codigos
            SET status = 'PROCESSANDO', atualizado_em = NOW()
            FROM batch
            WHERE codigos.id = batch.id
            RETURNING codigos.id, codigos.codigo, codigos.tentativas_validacao, codigos.postagem, codigos.criado_em
            """;
        cmd.Parameters.AddWithValue("size", size);
        cmd.Parameters.AddWithValue("maxTentativas", maxTentativas);
        return await ReadCodigosAsync(cmd, ct, includePostagem: true);
    }

    public async Task UpdateCidadeAsync(int id, string destino, CancellationToken ct = default)
    {
        await using var conn = await _ds.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE codigos
            SET status               = 'VALIDADO',
                destino              = @destino,
                tentativas_validacao = 0,
                atualizado_em        = NOW()
            WHERE id = @id
            """;
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("destino", destino);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task IncrementTentativasSemCidadeAsync(IReadOnlyList<int> ids, int maxTentativas, CancellationToken ct = default)
    {
        if (ids.Count == 0) return;

        await using var conn = await _ds.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE codigos
            SET tentativas_validacao = tentativas_validacao + 1,
                status = CASE
                    WHEN (tentativas_validacao + 1) >= @max THEN 'INVALIDO'
                    ELSE 'VALIDADO_SEM_CIDADE'
                END,
                atualizado_em = NOW()
            WHERE id = ANY(@ids)
            """;
        cmd.Parameters.AddWithValue("ids", ids.ToArray());
        cmd.Parameters.AddWithValue("max", maxTentativas);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // ---------------------------------------------------------------------------
    // Aguardando despacho (pedido real, vendedor ainda não despachou)
    // ---------------------------------------------------------------------------

    // Chamado pelo validador (que só trabalha com PENDENTE): tira os códigos da fila de PENDENTE.
    public async Task MarcarAguardandoDespachoAsync(IReadOnlyList<int> ids, CancellationToken ct = default)
    {
        if (ids.Count == 0) return;

        await using var conn = await _ds.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        // despacho_verificado_em = NOW(): acabaram de ser consultados; a próxima revisão só depois do intervalo.
        cmd.CommandText = """
            UPDATE codigos
            SET status                 = 'AGUARDANDO_DESPACHO',
                tentativas_validacao   = 0,
                despacho_verificado_em = NOW(),
                atualizado_em          = NOW()
            WHERE id = ANY(@ids)
            """;
        cmd.Parameters.AddWithValue("ids", ids.ToArray());
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // Lote para o validador de despacho. O próprio acquire carimba despacho_verificado_em = NOW(), o que
    // (1) agenda a próxima revisão e (2) impede que outra instância pegue as mesmas linhas no intervalo.
    //
    // apenasLoteCompleto = true: tudo ou nada. Só carimba e devolve os códigos se houver @size elegíveis;
    // com menos que isso não toca em nada (devolve lista vazia) e o chamador espera juntar um lote inteiro.
    // A checagem é atômica na mesma instrução, então duas instâncias nunca dividem um lote incompleto.
    public async Task<List<Codigo>> AcquireAguardandoBatchAsync(
        int size, int afterId, int revisaoMinutos, bool apenasLoteCompleto = true, CancellationToken ct = default)
    {
        await using var conn = await _ds.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            WITH batch AS (
                SELECT id FROM codigos
                WHERE status = 'AGUARDANDO_DESPACHO'
                  AND id > @afterId
                  AND (despacho_verificado_em IS NULL
                       OR despacho_verificado_em < NOW() - (@revisaoMinutos * INTERVAL '1 minute'))
                ORDER BY id
                LIMIT @size
                FOR UPDATE SKIP LOCKED
            ),
            qtd AS (SELECT COUNT(*) AS n FROM batch)
            UPDATE codigos
            SET despacho_verificado_em = NOW()
            FROM batch, qtd
            WHERE codigos.id = batch.id
              AND (NOT @apenasLoteCompleto OR qtd.n >= @size)
            RETURNING codigos.id, codigos.codigo, codigos.tentativas_validacao, codigos.criado_em
            """;
        cmd.Parameters.AddWithValue("size", size);
        cmd.Parameters.AddWithValue("afterId", afterId);
        cmd.Parameters.AddWithValue("revisaoMinutos", revisaoMinutos);
        cmd.Parameters.AddWithValue("apenasLoteCompleto", apenasLoteCompleto);
        return await ReadCodigosAsync(cmd, ct);
    }

    // Apareceram eventos: grava a postagem e promove. O status final é decidido na hora da escrita:
    // se o destino já foi resolvido (job de cidade do despacho) vira VALIDADO; senão VALIDADO_SEM_CIDADE
    // e o resolver comum busca a cidade.
    public async Task PromoverDespachoAsync(
        IReadOnlyList<int> ids, IReadOnlyList<DateOnly> postagens, CancellationToken ct = default)
    {
        if (ids.Count == 0) return;

        await using var conn = await _ds.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE codigos
            SET postagem             = v.postagem,
                status               = CASE WHEN codigos.destino IS NOT NULL THEN 'VALIDADO' ELSE 'VALIDADO_SEM_CIDADE' END,
                tentativas_validacao = 0,
                atualizado_em        = NOW()
            FROM UNNEST(@ids, @postagens) AS v(id, postagem)
            WHERE codigos.id = v.id
              AND codigos.status = 'AGUARDANDO_DESPACHO'
            """;
        cmd.Parameters.Add(new NpgsqlParameter("ids",       NpgsqlDbType.Array | NpgsqlDbType.Integer) { Value = ids.ToArray() });
        cmd.Parameters.Add(new NpgsqlParameter("postagens", NpgsqlDbType.Array | NpgsqlDbType.Date)    { Value = postagens.ToArray() });
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // A API falhou ou a instância foi encerrada: os códigos não foram revisados de fato, então
    // limpa o carimbo para eles voltarem a ser elegíveis já.
    public async Task LiberarVerificacaoDespachoAsync(IReadOnlyList<int> ids, CancellationToken ct = default)
    {
        if (ids.Count == 0) return;

        await using var conn = await _ds.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE codigos
            SET despacho_verificado_em = NULL
            WHERE id = ANY(@ids)
              AND status = 'AGUARDANDO_DESPACHO'
            """;
        cmd.Parameters.AddWithValue("ids", ids.ToArray());
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // Lote para o resolver de cidade do despacho: AGUARDANDO_DESPACHO ainda sem destino.
    // Mesmo esquema de carimbo (cidade_tentada_em) para retentativa com intervalo e para duas instâncias.
    public async Task<List<Codigo>> AcquireAguardandoSemCidadeBatchAsync(
        int size, int afterId, int retentativaMinutos, CancellationToken ct = default)
    {
        await using var conn = await _ds.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            WITH batch AS (
                SELECT id FROM codigos
                WHERE status = 'AGUARDANDO_DESPACHO'
                  AND destino IS NULL
                  AND id > @afterId
                  AND (cidade_tentada_em IS NULL
                       OR cidade_tentada_em < NOW() - (@retentativaMinutos * INTERVAL '1 minute'))
                ORDER BY id
                LIMIT @size
                FOR UPDATE SKIP LOCKED
            )
            UPDATE codigos
            SET cidade_tentada_em = NOW()
            FROM batch
            WHERE codigos.id = batch.id
            RETURNING codigos.id, codigos.codigo, codigos.tentativas_validacao, codigos.criado_em
            """;
        cmd.Parameters.AddWithValue("size", size);
        cmd.Parameters.AddWithValue("afterId", afterId);
        cmd.Parameters.AddWithValue("retentativaMinutos", retentativaMinutos);
        return await ReadCodigosAsync(cmd, ct);
    }

    // Só grava se o código continua AGUARDANDO_DESPACHO (se já foi promovido, o resolver comum cuida da cidade).
    public async Task UpdateDestinoAguardandoAsync(int id, string destino, CancellationToken ct = default)
    {
        await using var conn = await _ds.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE codigos
            SET destino       = @destino,
                atualizado_em = NOW()
            WHERE id = @id
              AND status = 'AGUARDANDO_DESPACHO'
              AND destino IS NULL
            """;
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("destino", destino);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task LiberarCidadeTentadaAsync(IReadOnlyList<int> ids, CancellationToken ct = default)
    {
        if (ids.Count == 0) return;

        await using var conn = await _ds.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE codigos
            SET cidade_tentada_em = NULL
            WHERE id = ANY(@ids)
              AND status = 'AGUARDANDO_DESPACHO'
              AND destino IS NULL
            """;
        cmd.Parameters.AddWithValue("ids", ids.ToArray());
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // ---------------------------------------------------------------------------
    // Manutenção
    // ---------------------------------------------------------------------------

    // Devolve à fila os códigos que ainda estão PROCESSANDO (ex.: instância sendo encerrada no meio
    // de um lote, ou API fora do ar). Linhas que já mudaram de status são ignoradas. Sem penalidade
    // de tentativas e SEM cooldown: voltando para PENDENTE, atualizado_em = criado_em ("nunca
    // consultado"), pois o código não chegou a ser verificado.
    public async Task DevolverProcessandoAsync(IReadOnlyList<int> ids, CancellationToken ct = default)
    {
        if (ids.Count == 0) return;

        await using var conn = await _ds.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE codigos
            SET status = CASE WHEN postagem IS NOT NULL THEN 'VALIDADO_SEM_CIDADE' ELSE 'PENDENTE' END,
                atualizado_em = CASE WHEN postagem IS NOT NULL THEN NOW() ELSE criado_em END
            WHERE id = ANY(@ids)
              AND status = 'PROCESSANDO'
            """;
        cmd.Parameters.AddWithValue("ids", ids.ToArray());
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<Dictionary<string, long>> ContarPorStatusAsync(CancellationToken ct = default)
    {
        await using var conn = await _ds.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT status, COUNT(*) FROM codigos GROUP BY status ORDER BY 2 DESC";

        var resultado = new Dictionary<string, long>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            resultado[reader.GetString(0)] = reader.GetInt64(1);

        return resultado;
    }

    public async Task RequeueStuckProcessandoAsync(int timeoutMinutos, CancellationToken ct = default)
    {
        await using var conn = await _ds.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        // Recoloca como PENDENTE quaisquer registros travados em PROCESSANDO por mais de N minutos.
        // Isso cobre crashes de instâncias remotas sem que os códigos fiquem presos para sempre.
        cmd.CommandText = """
            UPDATE codigos
            SET status = CASE WHEN postagem IS NOT NULL THEN 'VALIDADO_SEM_CIDADE' ELSE 'PENDENTE' END,
                atualizado_em = CASE WHEN postagem IS NOT NULL THEN NOW() ELSE criado_em END
            WHERE status = 'PROCESSANDO'
              AND atualizado_em < NOW() - (@minutos * INTERVAL '1 minute')
            """;
        cmd.Parameters.AddWithValue("minutos", timeoutMinutos);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // ---------------------------------------------------------------------------
    // API
    // ---------------------------------------------------------------------------

    public async Task<List<Codigo>> QueryValidadosAsync(DateOnly data, string? cidade, CancellationToken ct = default)
    {
        await using var conn = await _ds.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, codigo, destino, postagem, status, tentativas_validacao, criado_em
            FROM codigos
            WHERE status = 'VALIDADO'
              AND postagem = @data
              AND (@cidade::varchar IS NULL OR LOWER(destino) = LOWER(@cidade))
            ORDER BY destino, codigo
            """;
        cmd.Parameters.AddWithValue("data", data);
        cmd.Parameters.AddWithValue("cidade", (object?)cidade ?? DBNull.Value);
        return await ReadCodigosAsync(cmd, ct, includePostagem: true, includeDestino: true, includeStatus: true);
    }

    // ---------------------------------------------------------------------------
    // Helpers internos
    // ---------------------------------------------------------------------------

    private static async Task<List<Codigo>> ReadCodigosAsync(
        NpgsqlCommand cmd,
        CancellationToken ct,
        bool includePostagem = false,
        bool includeDestino = false,
        bool includeStatus = false)
    {
        var lista = new List<Codigo>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);

        while (await reader.ReadAsync(ct))
        {
            var c = new Codigo
            {
                Id                  = reader.GetInt32(reader.GetOrdinal("id")),
                CodigoPostal        = reader.GetString(reader.GetOrdinal("codigo")),
                TentativasValidacao = reader.GetInt32(reader.GetOrdinal("tentativas_validacao")),
                CriadoEm           = reader.GetDateTime(reader.GetOrdinal("criado_em"))
            };

            if (includePostagem)
            {
                var ord = reader.GetOrdinal("postagem");
                c.Postagem = reader.IsDBNull(ord) ? null : reader.GetFieldValue<DateOnly>(ord);
            }

            if (includeDestino)
            {
                var ord = reader.GetOrdinal("destino");
                c.Destino = reader.IsDBNull(ord) ? null : reader.GetString(ord);
            }

            if (includeStatus)
            {
                var ord = reader.GetOrdinal("status");
                c.Status = StatusCodigoExtensions.FromDbString(reader.GetString(ord));
            }

            lista.Add(c);
        }

        return lista;
    }
}
