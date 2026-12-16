-- ============================================================
-- Migração: schema completo para o CorreiosTracker (.NET)
-- Aplique no banco PostgreSQL antes de iniciar a aplicação.
-- ============================================================

-- Tabela principal (compatível com a estrutura original)
CREATE TABLE IF NOT EXISTS codigos (
    id                   SERIAL PRIMARY KEY,
    codigo               VARCHAR(13) UNIQUE NOT NULL,
    destino              VARCHAR(255),
    postagem             DATE,
    status               VARCHAR(50)  NOT NULL DEFAULT 'PENDENTE',
    tentativas_validacao INT          NOT NULL DEFAULT 0,
    criado_em            TIMESTAMPTZ  NOT NULL DEFAULT NOW(),
    atualizado_em        TIMESTAMPTZ  NOT NULL DEFAULT NOW(), -- adicionado vs. schema original
    -- Status AGUARDANDO_DESPACHO (ver Migrations/002_aguardando_despacho.sql para bancos já existentes)
    despacho_verificado_em TIMESTAMPTZ,
    cidade_tentada_em      TIMESTAMPTZ
);

-- Índice de performance para consultas por status + tentativas
CREATE INDEX IF NOT EXISTS idx_codigos_status_tentativas
    ON codigos (status, tentativas_validacao);

-- Índices dos jobs do status AGUARDANDO_DESPACHO (cursor por id)
CREATE INDEX IF NOT EXISTS idx_codigos_aguardando
    ON codigos (id)
    WHERE status = 'AGUARDANDO_DESPACHO';

CREATE INDEX IF NOT EXISTS idx_codigos_aguardando_sem_cidade
    ON codigos (id)
    WHERE status = 'AGUARDANDO_DESPACHO' AND destino IS NULL;

-- Índice para a rota de API (busca por data + cidade)
CREATE INDEX IF NOT EXISTS idx_codigos_validado_postagem
    ON codigos (postagem, destino)
    WHERE status = 'VALIDADO';

-- ============================================================
-- Estado do gerador (substitui o arquivo estado_gerador.json)
-- ============================================================
CREATE TABLE IF NOT EXISTS estado_gerador (
    id                   INT PRIMARY KEY DEFAULT 1,
    prefixo_atual        INT         NOT NULL DEFAULT 909,
    ultimo_numero_gerado INT         NOT NULL DEFAULT -1,
    -- Altere este campo no banco para mudar as letras iniciais do código (ex: 'NM', 'NN')
    prefixo_letras       VARCHAR(2)  NOT NULL DEFAULT 'NN',
    atualizado_em        TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

-- Insere estado inicial apenas se não existir
INSERT INTO estado_gerador (id, prefixo_atual, ultimo_numero_gerado, prefixo_letras)
VALUES (1, 909, -1, 'NN')
ON CONFLICT (id) DO NOTHING;

-- ============================================================
-- Se você já tem o banco rodando, execute APENAS as linhas abaixo:
-- ============================================================
-- ALTER TABLE codigos ADD COLUMN IF NOT EXISTS atualizado_em TIMESTAMPTZ NOT NULL DEFAULT NOW();
-- ALTER TABLE estado_gerador ADD COLUMN IF NOT EXISTS prefixo_letras VARCHAR(2) NOT NULL DEFAULT 'NN';

-- Para mudar o prefixo de letras ou numérico em runtime (sem reiniciar a app):
-- UPDATE estado_gerador SET prefixo_letras = 'NM', prefixo_atual = 100, ultimo_numero_gerado = -1 WHERE id = 1;
