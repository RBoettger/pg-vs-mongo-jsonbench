-- =============================================================================
--  Esquema e instrumentacao do lado PostgreSQL.
--
--  Roda uma vez, no initdb de cada container (a base e recriada por grupo de
--  carga de trabalho, entao isto roda uma vez por celula).
--
--  A TABELA E OS INDICES NAO SAO CRIADOS AQUI. Eles dependem do modo da
--  celula -- G2a cria os indices antes da carga, G2b depois -- e sao criados
--  pelo harness chamando as funcoes bench_create_* definidas abaixo. Manter o
--  DDL aqui, e nao em literais de string no C#, e o que torna o esquema
--  auditavel junto da matriz de paridade.
--
--  O database ja nasce com LC_COLLATE=C / LC_CTYPE=C / UTF8, via
--  POSTGRES_INITDB_ARGS no docker-compose.yml.
-- =============================================================================

-- Nivel A: contadores de tempo de execucao por statement.
-- Pre-carregado por shared_preload_libraries no postgresql.conf.
CREATE EXTENSION IF NOT EXISTS pg_stat_statements;

-- Confere que a biblioteca foi de fato pre-carregada. Sem isso a extensao
-- existe mas a view fica vazia, e a medicao do Nivel A seria silenciosamente
-- nula -- o tipo de falha que so aparece no fim da bancada.
DO $$
BEGIN
    IF current_setting('shared_preload_libraries') NOT LIKE '%pg_stat_statements%' THEN
        RAISE EXCEPTION
            'pg_stat_statements nao esta em shared_preload_libraries (valor: %)',
            current_setting('shared_preload_libraries');
    END IF;
END $$;


-- =============================================================================
--  doc_skus: extrai apenas os SKUs de items[]
--
--  POR QUE ESTA FUNCAO EXISTE, e nao um GIN sobre doc->'items'.
--
--  O jsonb_path_ops cria uma entrada de indice por VALOR-FOLHA. Um items[] de
--  L3 tem ~1.760 folhas por documento (medido por `Bench gen-budget`), o que
--  daria ~880 MILHOES de entradas em 500k de documentos. O indice {"items.sku":1}
--  do MongoDB indexa somente os SKUs: ~30 entradas por documento.
--
--  Essa assimetria de ~58x em tamanho e em tempo de construcao seria criada
--  pela MINHA escolha de indice, nao pelas engines -- exatamente o viés que
--  este projeto existe para evitar. Com a funcao imutavel, o GIN sobre text[]
--  tem uma entrada por item e os dois lados ficam em ~30M entradas em L3.
--
--  IMMUTABLE e obrigatorio para indexar por expressao, e faz o indice guardar
--  o array ja computado: a funcao nao e reavaliada no filtro da Q5.
--  COALESCE deixa a funcao total -- um documento sem items daria NULL e a
--  entrada de indice se comportaria de forma diferente.
-- =============================================================================
CREATE OR REPLACE FUNCTION doc_skus(j jsonb)
RETURNS text[]
LANGUAGE sql
IMMUTABLE
STRICT
PARALLEL SAFE
AS $$
    SELECT COALESCE(
        (SELECT array_agg(e->>'sku') FROM jsonb_array_elements(j->'items') e),
        '{}'::text[]
    );
$$;


-- =============================================================================
--  DDL da celula
-- =============================================================================

-- Sem coluna `id` separada: o indice unico por expressao sobre doc->>'_id' e o
-- equivalente exato do indice _id do MongoDB, e evita guardar o identificador
-- duas vezes em disco. jsonb e nao json, porque so o primeiro e indexavel.
CREATE OR REPLACE FUNCTION bench_create_table()
RETURNS void LANGUAGE plpgsql AS $$
BEGIN
    DROP TABLE IF EXISTS docs;
    CREATE TABLE docs (doc jsonb NOT NULL);

    -- EXTENDED e o default para jsonb; escrito para ficar auditavel, porque e
    -- ele que permite comprimir e, se preciso, mover para o TOAST.
    ALTER TABLE docs ALTER COLUMN doc SET STORAGE EXTENDED;
END $$;

-- Os cinco indices, um a um, para que o harness cronometre cada construcao
-- separadamente e compare com o indice correspondente do Mongo.
CREATE OR REPLACE FUNCTION bench_create_index(which text)
RETURNS void LANGUAGE plpgsql AS $$
BEGIN
    CASE which
        -- par: indice _id automatico do MongoDB
        WHEN 'id' THEN
            CREATE UNIQUE INDEX docs_id_uk ON docs ((doc->>'_id'));

        -- par: db.docs.createIndex({status: 1, created_at: 1})
        -- created_at e string ISO-8601 UTC nos dois lados: a ordem
        -- lexicografica E a cronologica, entao o BETWEEN do PG e o $gte/$lt do
        -- Mongo sao semanticamente identicos.
        WHEN 'status_created' THEN
            CREATE INDEX docs_status_created
                ON docs ((doc->>'status'), (doc->>'created_at'));

        -- par: db.docs.createIndex({"customer.address.city": 1})
        WHEN 'city' THEN
            CREATE INDEX docs_city
                ON docs ((doc->'customer'->'address'->>'city'));

        -- par: db.docs.createIndex({tags: 1}) -- multikey.
        -- tags e array plano de strings, entao jsonb_path_ops da UMA entrada
        -- por elemento: a mesma cardinalidade do multikey do Mongo.
        WHEN 'tags' THEN
            CREATE INDEX docs_tags_gin
                ON docs USING gin ((doc->'tags') jsonb_path_ops);

        -- par: db.docs.createIndex({"items.sku": 1}) -- multikey.
        -- Ver o comentario de doc_skus acima: e isto que iguala a cardinalidade.
        WHEN 'skus' THEN
            CREATE INDEX docs_skus_gin ON docs USING gin (doc_skus(doc));

        ELSE
            RAISE EXCEPTION 'indice desconhecido: %', which;
    END CASE;
END $$;


-- =============================================================================
--  Medicao de espaco em disco
--
--  O harness chama CHECKPOINT antes destas funcoes. Sem descarregar o pendente,
--  parte dos dados ainda esta em memoria e a comparacao de tamanho e ruido.
-- =============================================================================
-- O corpo cita a tabela `docs`, que NAO existe quando este script roda: quem a
-- cria e o harness, por celula, via bench_create_table(). Uma funcao LANGUAGE
-- sql tem o corpo VALIDADO NA CRIACAO, entao o PostgreSQL resolve `docs` aqui
-- e falha com "relation docs does not exist", abortando o init inteiro -- o que
-- deixa o container eternamente "starting" e nenhuma celula roda.
--
-- Desligado so em volta desta funcao, e religado logo depois, para que as
-- demais sigam validadas na criacao.
SET check_function_bodies = off;
CREATE OR REPLACE FUNCTION bench_sizes()
RETURNS TABLE (
    object text,
    bytes  bigint
) LANGUAGE sql AS $$
    SELECT 'table_main',   pg_relation_size('docs', 'main')
    UNION ALL
    SELECT 'table_fsm',    pg_relation_size('docs', 'fsm')
    UNION ALL
    SELECT 'table_vm',     pg_relation_size('docs', 'vm')
    -- pg_table_size inclui o TOAST; a diferenca contra 'main' da o TOAST
    UNION ALL
    SELECT 'table_total',  pg_table_size('docs')
    UNION ALL
    SELECT 'toast_total',  COALESCE(pg_total_relation_size(reltoastrelid), 0)
      FROM pg_class WHERE oid = 'docs'::regclass
    UNION ALL
    SELECT 'indexes_total', pg_indexes_size('docs')
    UNION ALL
    SELECT 'relation_total', pg_total_relation_size('docs')
    UNION ALL
    SELECT 'index:' || c.relname, pg_relation_size(i.indexrelid)
      FROM pg_index i JOIN pg_class c ON c.oid = i.indexrelid
     WHERE i.indrelid = 'docs'::regclass;
$$;
RESET check_function_bodies;

-- =============================================================================
--  Calibracao do regime de TOAST -- verificada, nao presumida
--
--  O limiar sao 2032 bytes, mas cruza-lo NAO manda o valor para fora da linha:
--  o PostgreSQL primeiro comprime o atributo mais largo, remede a tupla e so
--  entao move para o TOAST. Para chegar a tabela TOAST, o tamanho JA
--  COMPRIMIDO precisa passar de 2032 B.
--
--  MEDIDO no PG 18 com lz4 (nao estimado): o JSON comprime 1,29x em L1, 2,12x
--  em L2 e 3,15x em L3, entao os TRES niveis ficam fora da linha, com 2 / 5 /
--  12,6 chunks por documento. Uma estimativa anterior (3-5x, L1 inline) estava
--  errada. O eixo mede a intensidade de TOAST, nao a presenca dele.
--
--  Esperado (ver ToastRegime.Expected): ~2, ~5 e ~12,6 chunks por documento.
--  Se um nivel sair da faixa, os tres niveis podem ter deixado de medir tres
--  cargas de TOAST diferentes e o eixo de complexidade perde o sentido.
-- =============================================================================
CREATE OR REPLACE FUNCTION bench_toast_stats(sample_rows int DEFAULT 2000)
RETURNS TABLE (
    docs              bigint,
    stored_avg        double precision,   -- pg_column_size: ja comprimido
    logical_avg       double precision,   -- octet_length do texto
    compression_ratio double precision,
    toast_chunks      bigint,
    chunks_per_doc    double precision
) LANGUAGE plpgsql AS $$
DECLARE
    toast_rel oid;
    n_docs    bigint;
    n_chunks  bigint := 0;
    s_avg     double precision;
    l_avg     double precision;
BEGIN
    SELECT reltoastrelid INTO toast_rel
      FROM pg_class WHERE oid = 'docs'::regclass;

    SELECT count(*) INTO n_docs FROM docs;

    IF toast_rel IS NOT NULL AND toast_rel <> 0 THEN
        EXECUTE format('SELECT count(*) FROM %s', toast_rel::regclass) INTO n_chunks;
    END IF;

    -- Amostra, porque octet_length(doc::text) forca o detoast completo de cada
    -- linha: em 500k de documentos de L3 isso leria ~33 GB so para medir.
    SELECT avg(pg_column_size(doc)), avg(octet_length(doc::text))
      INTO s_avg, l_avg
      FROM (SELECT doc FROM docs LIMIT sample_rows) t;

    RETURN QUERY SELECT
        n_docs,
        s_avg,
        l_avg,
        CASE WHEN s_avg > 0 THEN l_avg / s_avg ELSE NULL END,
        n_chunks,
        CASE WHEN n_docs > 0 THEN n_chunks::double precision / n_docs ELSE 0 END;
END $$;

-- =============================================================================
--  Equivalencia de indice: numero de entradas de cada indice.
--
--  Se o GIN de SKUs e o multikey {"items.sku":1} divergirem por mais de alguns
--  por cento, indexei coisas diferentes dos dois lados e a comparacao de
--  consulta nao vale. Esperado em L3: ~30M entradas nos dois.
-- =============================================================================
-- O corpo cita a tabela `docs`, que NAO existe quando este script roda: quem a
-- cria e o harness, por celula, via bench_create_table(). Uma funcao LANGUAGE
-- sql tem o corpo VALIDADO NA CRIACAO, entao o PostgreSQL resolve `docs` aqui
-- e falha com "relation docs does not exist", abortando o init inteiro -- o que
-- deixa o container eternamente "starting" e nenhuma celula roda.
--
-- Desligado so em volta desta funcao, e religado logo depois, para que as
-- demais sigam validadas na criacao.
SET check_function_bodies = off;
CREATE OR REPLACE FUNCTION bench_index_entries()
RETURNS TABLE (
    index_name     text,
    entries        bigint
) LANGUAGE sql AS $$
    SELECT 'docs_tags_gin',
           (SELECT COALESCE(sum(jsonb_array_length(doc->'tags')), 0) FROM docs)
    UNION ALL
    SELECT 'docs_skus_gin',
           (SELECT COALESCE(sum(cardinality(doc_skus(doc))), 0) FROM docs)
    UNION ALL
    SELECT 'docs_id_uk', (SELECT count(*) FROM docs)
    UNION ALL
    SELECT 'docs_status_created', (SELECT count(*) FROM docs)
    UNION ALL
    SELECT 'docs_city', (SELECT count(*) FROM docs);
$$;
RESET check_function_bodies;
