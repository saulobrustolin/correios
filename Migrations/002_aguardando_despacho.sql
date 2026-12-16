-- ============================================================
-- Migração 002: status AGUARDANDO_DESPACHO
-- Aplique UMA vez no banco que já está rodando (pode ser repetida: usa IF NOT EXISTS).
--
--   psql -U postgres -h localhost -d codigos -f Migrations\002_aguardando_despacho.sql
--
-- É seguro com as instâncias rodando: as colunas são NULL (sem reescrever a tabela) e os índices
-- são criados com CONCURRENTLY (não bloqueiam escrita). Cada CREATE INDEX CONCURRENTLY precisa
-- rodar fora de transação, por isso este arquivo NÃO usa BEGIN/COMMIT.
-- ============================================================

-- Se alguma instância estiver com uma transação longa, o ALTER desiste em vez de travar todo mundo.
SET lock_timeout = '15s';

-- Última vez que o validador de despacho revisou o código (agendamento + proteção contra duas instâncias).
ALTER TABLE codigos ADD COLUMN IF NOT EXISTS despacho_verificado_em TIMESTAMPTZ;

-- Última vez que o resolver de cidade do despacho tentou o getCity (retentativa com intervalo).
ALTER TABLE codigos ADD COLUMN IF NOT EXISTS cidade_tentada_em TIMESTAMPTZ;

RESET lock_timeout;

-- Índices parciais: só existem para as linhas AGUARDANDO_DESPACHO, ordenados por id (cursor dos jobs).
CREATE INDEX CONCURRENTLY IF NOT EXISTS idx_codigos_aguardando
    ON codigos (id)
    WHERE status = 'AGUARDANDO_DESPACHO';

CREATE INDEX CONCURRENTLY IF NOT EXISTS idx_codigos_aguardando_sem_cidade
    ON codigos (id)
    WHERE status = 'AGUARDANDO_DESPACHO' AND destino IS NULL;

-- Para desfazer:
--   DROP INDEX CONCURRENTLY IF EXISTS idx_codigos_aguardando;
--   DROP INDEX CONCURRENTLY IF EXISTS idx_codigos_aguardando_sem_cidade;
--   ALTER TABLE codigos DROP COLUMN IF EXISTS despacho_verificado_em, DROP COLUMN IF EXISTS cidade_tentada_em;
--   (e antes: UPDATE codigos SET status = 'PENDENTE' WHERE status = 'AGUARDANDO_DESPACHO';)
