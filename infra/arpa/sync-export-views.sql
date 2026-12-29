-- =====================================================================
-- sync_export: views read-only lidas pelo SyncAgent no banco Arpa.
--
-- ARQUIVO UNICO E GENERICO. Nao editar por cliente. E executado uma vez
-- por conexao pelo botao "Preparar views" (Configuracoes > Arpa) com uma
-- credencial DBA transitoria informada na hora e nunca gravada.
--
-- O bloco DO abaixo introspecta o schema real do Arpa (nomes de tabela e
-- coluna variam entre versoes) e (re)cria:
--   sync_export.produtos   -> cadastro + preco (precocusto/precovenda)
--   sync_export.clientes
--   sync_export.estoque    -> so se houver coluna de quantidade em produtos
--   sync_export.vendas / .financeiro -> best-effort, so se as tabelas padrao existirem
--
-- occurred_at_utc (o SyncAgent so re-le linhas com occurred_at_utc >
-- watermark) vem, em ordem de preferencia:
--   1. tabela de log de alteracao companheira (alterados / alterados_clientes /
--      produtos_altera_quantidade) -> sincronizacao incremental de verdade;
--   2. coluna temporal na propria tabela (updated_at / data_alteracao / ...);
--   3. timestamp fixo 2000-01-01 (carga inicial: sincroniza uma vez e para).
--
-- Timestamps sem timezone sao interpretados no fuso do servidor quando ele e
-- um offset fixo; senao no horario de Brasilia fixo (Etc/GMT+3, sem DST) e
-- convertidos para instante UTC.
--
-- Contrato de cada view: entity_key text, occurred_at_utc timestamptz,
-- payload_json text, trace_id text.
-- =====================================================================

-- Nao usar CREATE SCHEMA IF NOT EXISTS: ele exige CREATE no banco inteiro mesmo com o
-- schema ja existente, e o usuario das views (ararasuite_sync_ddl, atualizacao automatica)
-- so e dono de sync_export - nao pode criar outros schemas.
DO $schema$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_namespace WHERE nspname = 'sync_export') THEN
        CREATE SCHEMA sync_export;
    END IF;
END
$schema$;

-- Helpers de introspecao (ficam no schema; o usuario runtime nao recebe
-- GRANT neles, so nas views).
CREATE OR REPLACE FUNCTION sync_export._pick(p_table text, p_candidates text[])
RETURNS text LANGUAGE sql STABLE AS $fn$
    SELECT c.column_name::text
    FROM information_schema.columns c
    WHERE c.table_schema = 'public' AND c.table_name::text = p_table
      AND c.column_name::text = ANY (p_candidates)
    ORDER BY array_position(p_candidates, c.column_name::text)
    LIMIT 1
$fn$;

CREATE OR REPLACE FUNCTION sync_export._first_table(p_candidates text[])
RETURNS text LANGUAGE sql STABLE AS $fn$
    SELECT t.table_name::text
    FROM information_schema.tables t
    WHERE t.table_schema = 'public' AND t.table_name::text = ANY (p_candidates)
    ORDER BY array_position(p_candidates, t.table_name::text)
    LIMIT 1
$fn$;

CREATE OR REPLACE FUNCTION sync_export._coltype(p_table text, p_col text)
RETURNS text LANGUAGE sql STABLE AS $fn$
    SELECT c.data_type::text
    FROM information_schema.columns c
    WHERE c.table_schema = 'public' AND c.table_name::text = p_table AND c.column_name::text = p_col
    LIMIT 1
$fn$;

-- occurred_at_utc a partir de uma coluna temporal, respeitando o tipo dela.
CREATE OR REPLACE FUNCTION sync_export._occurred_expr(p_alias text, p_table text, p_col text, p_tz text)
RETURNS text LANGUAGE plpgsql STABLE AS $fn$
DECLARE t text;
BEGIN
    t := sync_export._coltype(p_table, p_col);
    IF t = 'timestamp with time zone' THEN
        RETURN format('%s.%I', p_alias, p_col);
    ELSIF t = 'date' THEN
        RETURN format('(%s.%I::timestamp AT TIME ZONE %L)', p_alias, p_col, p_tz);
    ELSE  -- timestamp without time zone (ou desconhecido)
        RETURN format('(%s.%I AT TIME ZONE %L)', p_alias, p_col, p_tz);
    END IF;
END;
$fn$;

-- Data e hora da venda (timestamptz). No Arpa a data do cabecalho costuma ser
-- `date` (ex.: cabecalho_ordem_servico.dataordem) e a hora fica numa coluna
-- separada; sem juntar as duas a venda chegava ao ERP como 00:00.
--   - sem coluna de hora, ou data ja timestamptz -> igual a _occurred_expr;
--   - hora time/timetz/timestamp -> data::date + hora::time;
--   - hora texto -> so quando bate HH:MM[:SS] valido (texto ruim nao derruba a
--     view: fica a data pura);
--   - data timestamp que ja traz hora (<> 00:00) e mantida como esta.
-- O resultado e interpretado no fuso p_tz (mesma regra de _occurred_expr).
-- Expressao `time` de uma coluna de hora (NULL na linha quando a hora falta ou e
-- texto invalido); NULL quando o tipo da coluna nao serve como hora.
CREATE OR REPLACE FUNCTION sync_export._hora_expr(p_alias text, p_table text, p_time text)
RETURNS text LANGUAGE plpgsql STABLE AS $fn$
DECLARE tt text; h text;
BEGIN
    IF p_time IS NULL THEN RETURN NULL; END IF;
    tt := sync_export._coltype(p_table, p_time);
    h := format('%s.%I', p_alias, p_time);
    IF tt LIKE 'time %' OR tt LIKE 'timestamp%' THEN
        RETURN format('%s::time', h);
    ELSIF tt IN ('text', 'character varying', 'character') THEN
        RETURN format('(CASE WHEN btrim(%1$s) ~ ''^([01]?[0-9]|2[0-3]):[0-5][0-9](:[0-5][0-9])?$'' THEN btrim(%1$s)::time END)', h);
    END IF;
    RETURN NULL;
END;
$fn$;

CREATE OR REPLACE FUNCTION sync_export._venda_ts_expr(p_alias text, p_table text, p_date text, p_time text, p_tz text)
RETURNS text LANGUAGE plpgsql STABLE AS $fn$
DECLARE dt text; d text; hexpr text; naive text;
BEGIN
    dt := sync_export._coltype(p_table, p_date);
    hexpr := sync_export._hora_expr(p_alias, p_table, p_time);
    IF hexpr IS NULL OR dt = 'timestamp with time zone' THEN
        RETURN sync_export._occurred_expr(p_alias, p_table, p_date, p_tz);
    END IF;
    d := format('%s.%I', p_alias, p_date);
    IF dt = 'date' THEN
        naive := format('COALESCE(%1$s + %2$s, %1$s::timestamp)', d, hexpr);
    ELSE  -- timestamp without time zone: so completa a hora quando ela veio zerada
        naive := format('(CASE WHEN %1$s::time <> TIME ''00:00'' THEN %1$s::timestamp ELSE COALESCE(%1$s::date + %2$s, %1$s::timestamp) END)', d, hexpr);
    END IF;
    RETURN format('(%s AT TIME ZONE %L)', naive, p_tz);
END;
$fn$;

-- Data que ainda nao chegou vira NULL (some do GREATEST/COALESCE do occurred_at).
-- Nao usar LEAST(now(), ...): o occurred_at viraria now() e mudaria a cada leitura,
-- e cada leitura geraria um event_id novo (o SyncAgent pagina por occurred_at e
-- o usa no event_id). Assim o valor so muda uma vez, quando a data chega.
CREATE OR REPLACE FUNCTION sync_export._nao_futuro(p_ts timestamptz)
RETURNS timestamptz LANGUAGE sql STABLE AS $fn$
    SELECT CASE WHEN p_ts <= now() THEN p_ts END
$fn$;

-- LEFT JOIN de no maximo UMA linha de p_table por chave (DISTINCT ON), ligada por
-- texto (o tipo da chave varia entre bases Arpa). Subconsulta + igualdade deixa o
-- Postgres fazer hash join; um LATERAL ... LIMIT 1 com CAST faria uma varredura
-- completa da tabela por linha (21 mil parcelas x 14 mil duplicatas em Brasilia).
-- p_order: coluna para escolher a linha mais recente quando a chave repete.
CREATE OR REPLACE FUNCTION sync_export._join_uma_por_chave(p_alias text, p_table text, p_key text, p_outer text, p_order text DEFAULT NULL)
RETURNS text LANGUAGE sql STABLE AS $fn$
    SELECT format(
        ' LEFT JOIN (SELECT DISTINCT ON (CAST(x.%1$I AS TEXT)) CAST(x.%1$I AS TEXT) AS _sync_chave, x.* FROM public.%2$I x ORDER BY CAST(x.%1$I AS TEXT)%3$s) %4$I ON %4$I._sync_chave = CAST(%5$s AS TEXT)',
        p_key, p_table,
        CASE WHEN p_order IS NOT NULL THEN format(', x.%I DESC NULLS LAST', p_order) ELSE '' END,
        p_alias, p_outer)
$fn$;

-- Expressao da primeira coluna existente entre p_candidates, ou NULL tipado quando
-- nenhuma existe (a chave vai no payload mesmo assim). Texto vazio vira NULL;
-- p_tipo 'boolean' aceita coluna texto ('t', 'true', '1', 's', 'sim').
CREATE OR REPLACE FUNCTION sync_export._primeira_col_or_null(p_alias text, p_table text, p_candidates text[], p_tipo text)
RETURNS text LANGUAGE plpgsql STABLE AS $fn$
DECLARE c text;
BEGIN
    c := sync_export._pick(p_table, p_candidates);
    IF c IS NULL THEN
        RETURN format('NULL::%s', p_tipo);
    END IF;
    IF p_tipo = 'boolean' THEN
        IF sync_export._coltype(p_table, c) = 'boolean' THEN
            RETURN format('%s.%I', p_alias, c);
        END IF;
        RETURN format('(lower(btrim(%s.%I::text)) IN (''t'', ''true'', ''1'', ''s'', ''sim''))', p_alias, c);
    END IF;
    RETURN format('NULLIF(btrim(%s.%I::text), '''')', p_alias, c);
END;
$fn$;

-- Igualdade entre duas colunas de codigo. O tipo varia entre bases Arpa, por isso a
-- comparacao por texto; mas ela impede o uso de indice, e numa subconsulta por linha
-- isso e uma varredura completa por venda/parcela (Brasilia: vendas em 76 s, e o
-- financeiro estourava os 30 s do agente). Com inteiro dos dois lados, compara direto.
CREATE OR REPLACE FUNCTION sync_export._igual(p_alias_a text, p_table_a text, p_col_a text, p_alias_b text, p_table_b text, p_col_b text)
RETURNS text LANGUAGE sql STABLE AS $fn$
    SELECT CASE WHEN sync_export._coltype(p_table_a, p_col_a) IN ('smallint', 'integer', 'bigint')
                 AND sync_export._coltype(p_table_b, p_col_b) IN ('smallint', 'integer', 'bigint')
        THEN format('%I.%I = %I.%I', p_alias_a, p_col_a, p_alias_b, p_col_b)
        ELSE format('CAST(%I.%I AS TEXT) = CAST(%I.%I AS TEXT)', p_alias_a, p_col_a, p_alias_b, p_col_b) END
$fn$;

DO $sync_export$
DECLARE
    v_tz        text := 'America/Sao_Paulo';
    fixed       text := 'TIMESTAMPTZ ''2000-01-01 00:00:00+00''';

    -- produto
    p_t text; p_code text; p_name text; p_bc text; p_fab text; p_ncm text;
    p_cost text; p_sale text; p_active text;
    p_qty text; p_min text; p_max text; p_loc text; p_unid text; p_updated text;
    p_log text; p_log_key text; p_log_time text;
    p_qlog text; p_qlog_key text; p_qlog_time text;

    -- cliente
    c_t text; c_code text; c_name text; c_doc text; c_email text; c_phone text; c_active text; c_updated text;
    c_log text; c_log_key text; c_log_time text;

    occ text; frm text; active_expr text; pairs text; sql text; src text;
BEGIN
    -- ---- fuso para interpretar os timestamps naive do Arpa ----
    -- Default: horario de Brasilia FIXO (Etc/GMT+3 = UTC-3, sem DST). Nomes de
    -- regiao IANA (ex.: America/Sao_Paulo) em PostgreSQL antigo (piloto e 9.6,
    -- tzdata pre-2019) aplicam DST fantasma no verao e erram 1h. So aproveitamos
    -- o TimeZone do servidor quando ele ja e um offset fixo (sem '/').
    BEGIN
        v_tz := 'Etc/GMT+3';
        IF current_setting('TimeZone') IS NOT NULL
           AND position('/' in current_setting('TimeZone')) = 0
           AND upper(current_setting('TimeZone')) NOT IN ('GMT', 'UTC', 'UCT', 'ZULU', 'GREENWICH', 'LOCALTIME', 'FACTORY') THEN
            v_tz := current_setting('TimeZone');
        END IF;
    EXCEPTION WHEN OTHERS THEN
        v_tz := 'Etc/GMT+3';
    END;

    -- =================== PRODUTOS + ESTOQUE ===================
  BEGIN
    p_t := sync_export._first_table(ARRAY['produtos', 'produto']);
    IF p_t IS NULL THEN
        RAISE NOTICE 'sync_export: tabela de produtos nao encontrada; produtos e estoque pulados.';
    ELSE
        p_code   := sync_export._pick(p_t, ARRAY['codigo', 'cod_produto', 'id']);
        p_name   := sync_export._pick(p_t, ARRAY['descricao', 'nome', 'descricao_produto']);
        p_bc     := sync_export._pick(p_t, ARRAY['codigodebarras', 'codigo_barras', 'codigobarras', 'codbarra', 'ean', 'gtin', 'ean13', 'barcode']);
        p_fab    := sync_export._pick(p_t, ARRAY['codigodefabrica', 'codigo_fabrica', 'cod_fabrica', 'referencia']);
        p_ncm    := sync_export._pick(p_t, ARRAY['cod_ncm', 'ncm', 'codigo_ncm']);
        p_cost   := sync_export._pick(p_t, ARRAY['precocusto', 'preco_custo', 'custo', 'valorcusto', 'vlr_custo']);
        p_sale   := sync_export._pick(p_t, ARRAY['precovenda', 'preco_venda', 'preco', 'valorvenda', 'vlr_venda']);
        p_active := sync_export._pick(p_t, ARRAY['ativo', 'status', 'situacao']);
        p_qty    := sync_export._pick(p_t, ARRAY['quantidade', 'qtd', 'estoque', 'saldo', 'qtde']);
        p_min    := sync_export._pick(p_t, ARRAY['estoqueminimo', 'estoque_minimo', 'minimo', 'qtd_minima']);
        p_max    := sync_export._pick(p_t, ARRAY['estoquemaximo', 'estoque_maximo', 'maximo', 'qtd_maxima']);
        p_loc    := sync_export._pick(p_t, ARRAY['localizacao', 'local', 'endereco_estoque', 'prateleira']);
        p_unid   := sync_export._pick(p_t, ARRAY['unidade', 'unidademedida', 'unidade_medida', 'sigla_unidade', 'un']);
        p_updated := sync_export._pick(p_t, ARRAY['updated_at_utc', 'atualizado_em', 'updated_at', 'data_alteracao', 'dt_alteracao', 'ultima_alteracao', 'data_atualizacao']);

        p_log := sync_export._first_table(ARRAY['alterados', 'produtos_alterados', 'produto_alterados', 'log_produtos', 'produtos_log_alteracao']);
        IF p_log IS NOT NULL THEN
            p_log_key  := sync_export._pick(p_log, ARRAY['produto', 'codigo', 'cod_produto', 'id_produto']);
            p_log_time := sync_export._pick(p_log, ARRAY['data', 'datahora', 'data_alteracao', 'updated_at', 'data_hora']);
            IF p_log_key IS NULL OR p_log_time IS NULL THEN p_log := NULL; END IF;
        END IF;

        p_qlog := sync_export._first_table(ARRAY['produtos_altera_quantidade', 'produto_altera_quantidade', 'log_estoque', 'movimento_estoque_log']);
        IF p_qlog IS NOT NULL THEN
            p_qlog_key  := sync_export._pick(p_qlog, ARRAY['produto', 'codigo', 'cod_produto', 'id_produto']);
            p_qlog_time := sync_export._pick(p_qlog, ARRAY['data', 'datahora', 'data_movimento', 'data_alteracao']);
            IF p_qlog_key IS NULL OR p_qlog_time IS NULL THEN p_qlog := NULL; END IF;
        END IF;

        IF p_code IS NULL OR p_name IS NULL THEN
            RAISE NOTICE 'sync_export: produtos sem codigo/descricao detectaveis; produtos e estoque pulados.';
        ELSE
            -- ativo: Arpa Sistemas legado usa numerico invertido (0/A = ativo)
            IF p_active IS NULL THEN
                active_expr := 'true';
            ELSIF p_active IN ('status', 'situacao') THEN
                active_expr := format(
                    $x$CASE WHEN upper(cast(p.%1$I AS text)) IN ('A','ATIVO','1','TRUE','T','SIM','S') THEN true
                            WHEN upper(cast(p.%1$I AS text)) IN ('I','INATIVO','0','FALSE','F','NAO','N') THEN false
                            ELSE true END$x$, p_active);
            ELSE
                active_expr := format(
                    $x$CASE WHEN upper(cast(p.%1$I AS text)) IN ('0','FALSE','F','A','ATIVO') THEN true
                            WHEN upper(cast(p.%1$I AS text)) IN ('1','TRUE','T','I','INATIVO') THEN false
                            ELSE true END$x$, p_active);
            END IF;

            -- occurred_at + FROM
            IF p_log IS NOT NULL THEN
                frm := format(' FROM public.%I p JOIN public.%I chg ON chg.%I = p.%I', p_t, p_log, p_log_key, p_code);
                occ := format('COALESCE(%s, %s)', sync_export._occurred_expr('chg', p_log, p_log_time, v_tz), fixed);
                src := 'log ' || p_log;
            ELSIF p_updated IS NOT NULL THEN
                frm := format(' FROM public.%I p', p_t);
                occ := format('COALESCE(%s, %s)', sync_export._occurred_expr('p', p_t, p_updated, v_tz), fixed);
                src := 'coluna ' || p_updated;
            ELSE
                frm := format(' FROM public.%I p', p_t);
                occ := fixed;
                src := 'timestamp fixo (carga inicial)';
            END IF;

            pairs := format('''codigo'', p.%I, ''descricao'', p.%I', p_code, p_name);
            IF p_fab  IS NOT NULL THEN pairs := pairs || format(', ''codigodefabrica'', p.%I', p_fab); END IF;
            IF p_ncm  IS NOT NULL THEN pairs := pairs || format(', ''cod_ncm'', p.%I', p_ncm); END IF;
            IF p_bc   IS NOT NULL THEN pairs := pairs || format(', ''codigodebarras'', p.%I', p_bc); END IF;
            IF p_cost IS NOT NULL THEN pairs := pairs || format(', ''precocusto'', p.%I', p_cost); END IF;
            IF p_sale IS NOT NULL THEN pairs := pairs || format(', ''precovenda'', p.%I', p_sale); END IF;
            IF p_unid IS NOT NULL THEN pairs := pairs || format(', ''unidade'', p.%I', p_unid); END IF;
            pairs := pairs || ', ''ativo'', ' || active_expr;

            sql := 'CREATE OR REPLACE VIEW sync_export.produtos AS SELECT '
                || format('p.%I::text', p_code) || ' AS entity_key, '
                || occ || ' AS occurred_at_utc, '
                || 'jsonb_build_object(' || pairs || ')::text AS payload_json, '
                || format('(''arpa-produto-'' || p.%I)::text', p_code) || ' AS trace_id'
                || frm
                || format(' WHERE p.%I IS NOT NULL', p_code);
            EXECUTE sql;
            RAISE NOTICE 'sync_export.produtos criada (occurred_at via %).', src;

            -- =================== ESTOQUE ===================
            IF p_qty IS NULL THEN
                RAISE NOTICE 'sync_export: sem coluna de quantidade em produtos; estoque pulado.';
            ELSE
                IF p_qlog IS NOT NULL THEN
                    -- max() de um timestamp sem tz continua sem tz -> converte no fuso do servidor
                    frm := format(
                        ' FROM public.%I p JOIN (SELECT %I AS k, max(%I) AS d FROM public.%I GROUP BY %I) q ON q.k = p.%I',
                        p_t, p_qlog_key, p_qlog_time, p_qlog, p_qlog_key, p_code);
                    occ := format('COALESCE((q.d AT TIME ZONE %L), %s)', v_tz, fixed);
                    src := 'log ' || p_qlog;
                ELSIF p_log IS NOT NULL THEN
                    frm := format(' FROM public.%I p JOIN public.%I chg ON chg.%I = p.%I', p_t, p_log, p_log_key, p_code);
                    occ := format('COALESCE(%s, %s)', sync_export._occurred_expr('chg', p_log, p_log_time, v_tz), fixed);
                    src := 'log ' || p_log;
                ELSE
                    frm := format(' FROM public.%I p', p_t);
                    occ := fixed;
                    src := 'timestamp fixo (carga inicial)';
                END IF;

                pairs := format('''codigo'', p.%I, ''quantidade'', p.%I', p_code, p_qty);
                IF p_min IS NOT NULL THEN pairs := pairs || format(', ''estoqueminimo'', p.%I', p_min); END IF;
                IF p_max IS NOT NULL THEN pairs := pairs || format(', ''estoquemaximo'', p.%I', p_max); END IF;
                IF p_loc IS NOT NULL THEN pairs := pairs || format(', ''localizacao'', p.%I', p_loc); END IF;

                sql := 'CREATE OR REPLACE VIEW sync_export.estoque AS SELECT '
                    || format('p.%I::text', p_code) || ' AS entity_key, '
                    || occ || ' AS occurred_at_utc, '
                    || 'jsonb_build_object(' || pairs || ')::text AS payload_json, '
                    || format('(''arpa-estoque-'' || p.%I)::text', p_code) || ' AS trace_id'
                    || frm
                    || format(' WHERE p.%I IS NOT NULL', p_code);
                EXECUTE sql;
                RAISE NOTICE 'sync_export.estoque criada (occurred_at via %).', src;
            END IF;
        END IF;
    END IF;
  EXCEPTION WHEN OTHERS THEN
    RAISE NOTICE 'sync_export: produtos/estoque nao criados (%).', SQLERRM;
  END;

    -- =================== CLIENTES ===================
  BEGIN
    c_t := sync_export._first_table(ARRAY['clientes', 'cliente']);
    IF c_t IS NULL THEN
        RAISE NOTICE 'sync_export: tabela de clientes nao encontrada; clientes pulado.';
    ELSE
        c_code   := sync_export._pick(c_t, ARRAY['codigo', 'id', 'cod_cliente']);
        c_name   := sync_export._pick(c_t, ARRAY['nome', 'razao_social', 'razao', 'fantasia']);
        c_doc    := sync_export._pick(c_t, ARRAY['cpf_cnpj', 'cnpj_cpf', 'cnpjcpf', 'cnpj', 'cpf', 'documento', 'doc']);
        c_email  := sync_export._pick(c_t, ARRAY['email', 'e_mail']);
        c_phone  := sync_export._pick(c_t, ARRAY['fone', 'telefone', 'celular', 'fone1', 'telefone1']);
        c_active := sync_export._pick(c_t, ARRAY['status', 'ativo', 'situacao']);
        c_updated := sync_export._pick(c_t, ARRAY['updated_at_utc', 'atualizado_em', 'updated_at', 'data_alteracao', 'dt_alteracao', 'ultima_alteracao']);

        c_log := sync_export._first_table(ARRAY['alterados_clientes', 'clientes_alterados', 'cliente_alterados', 'cliente_log_alteracoes', 'log_clientes']);
        IF c_log IS NOT NULL THEN
            c_log_key  := sync_export._pick(c_log, ARRAY['cliente', 'codigo', 'cod_cliente', 'id_cliente']);
            c_log_time := sync_export._pick(c_log, ARRAY['data', 'datahora', 'data_alteracao', 'updated_at', 'data_hora']);
            IF c_log_key IS NULL OR c_log_time IS NULL THEN c_log := NULL; END IF;
        END IF;

        IF c_code IS NULL OR c_name IS NULL THEN
            RAISE NOTICE 'sync_export: clientes sem codigo/nome detectaveis; clientes pulado.';
        ELSE
            IF c_active IS NULL THEN
                active_expr := 'true';
            ELSE
                active_expr := format(
                    $x$CASE WHEN upper(cast(c.%1$I AS text)) IN ('A','ATIVO','1','TRUE','T','SIM','S') THEN true
                            WHEN upper(cast(c.%1$I AS text)) IN ('I','INATIVO','0','FALSE','F','NAO','N') THEN false
                            ELSE true END$x$, c_active);
            END IF;

            IF c_log IS NOT NULL THEN
                frm := format(' FROM public.%I c JOIN public.%I chg ON chg.%I = c.%I', c_t, c_log, c_log_key, c_code);
                occ := format('COALESCE(%s, %s)', sync_export._occurred_expr('chg', c_log, c_log_time, v_tz), fixed);
                src := 'log ' || c_log;
            ELSIF c_updated IS NOT NULL THEN
                frm := format(' FROM public.%I c', c_t);
                occ := format('COALESCE(%s, %s)', sync_export._occurred_expr('c', c_t, c_updated, v_tz), fixed);
                src := 'coluna ' || c_updated;
            ELSE
                frm := format(' FROM public.%I c', c_t);
                occ := fixed;
                src := 'timestamp fixo (carga inicial)';
            END IF;

            pairs := format('''codigo'', c.%I, ''nome'', c.%I', c_code, c_name);
            IF c_doc   IS NOT NULL THEN pairs := pairs || format(', ''documento'', c.%I', c_doc); END IF;
            IF c_email IS NOT NULL THEN pairs := pairs || format(', ''email'', c.%I', c_email); END IF;
            IF c_phone IS NOT NULL THEN pairs := pairs || format(', ''telefone'', c.%I', c_phone); END IF;
            pairs := pairs || ', ''ativo'', ' || active_expr;

            sql := 'CREATE OR REPLACE VIEW sync_export.clientes AS SELECT '
                || format('c.%I::text', c_code) || ' AS entity_key, '
                || occ || ' AS occurred_at_utc, '
                || 'jsonb_build_object(' || pairs || ')::text AS payload_json, '
                || format('(''arpa-cliente-'' || c.%I)::text', c_code) || ' AS trace_id'
                || frm
                || format(' WHERE c.%I IS NOT NULL', c_code);
            EXECUTE sql;
            RAISE NOTICE 'sync_export.clientes criada (occurred_at via %).', src;
        END IF;
    END IF;
  EXCEPTION WHEN OTHERS THEN
    RAISE NOTICE 'sync_export: clientes nao criado (%).', SQLERRM;
  END;
END;
$sync_export$;

-- =================== VENDAS / FINANCEIRO ===================
-- 1) Tenta primeiro o schema padrao historico (pedidos/itenspedido/
--    contas_receber/contas_pagar com nomes fixos) - rapido, e o que ja
--    funciona em clientes com esse layout.
-- 2) Se a view ainda nao existir, cai num fallback dinamico
--    (_first_table + _pick) que cobre outros layouts (ex.:
--    cabecalho_ordem_servico/itens_os, parcelas/parcela) - a mesma
--    introspeccao que o ERP ja usa nos importadores diretos legados
--    (core/admin_views.py::_find_arpa_sales_source /
--    _find_arpa_sales_items_source; financeiro/a_pagar.py e
--    financeiro/a_receber.py::_consultar_titulos_*_arpa). So o essencial
--    do payload do contrato Sync foi portado - sem boleto/duplicata/
--    historico de cancelamento, que sao enriquecimento da tela do ERP,
--    fora do escopo desta view.
DO $vf$
DECLARE
    -- Ramo padrao criou a view NESTA execucao? O fallback roda quando nao criou.
    -- Nao usar to_regclass(...) IS NULL: no re-preparo a view antiga ja existe e o
    -- fallback era pulado, deixando a definicao velha com a versao nova gravada.
    vendas_padrao_ok boolean := false;
    fin_padrao_ok    boolean := false;
    fin_receber_sql text;
    fin_pagar_sql   text := '';
    fixed text := 'TIMESTAMPTZ ''2000-01-01 00:00:00+00''';
    -- occurred_at do financeiro: data da venda (cabecalho) / emissao do titulo e
    -- data da baixa - NUNCA o vencimento (data futura levava o watermark do agente
    -- para o futuro e todo titulo novo ou baixa ficava para tras para sempre).
    fv_t text; fv_ord text; fv_date text; r_emis text; venda_dt_expr text; pg_dt_expr text;

    v_time text; v_ts text; v_ts_abertura text; v_fdate text; v_ftime text; v_fh text;
    v_t text; v_ord text; v_date text; v_cust text; v_status text; v_cancel text;
    v_cancel_h text; v_cancel_ts text;
    -- nota fiscal da venda (views 2026.12.28.3, contrato 2.27.0)
    v_nota text; nt_t text; nt_ord text; nt_nota text; nt_serie text; nt_emis text; nt_hora text;
    nt_canc text; nt_tipo text;
    nt_join text; nt_ts text; nota_expr text; occ_extra text;
    v_disc text; v_especie text; v_vend text; v_cond text;
    -- cadastro de vendedores do Arpa: nome/documento do vendedor da venda (o ERP
    -- registra o vendedor na Conexao Arpa e vincula ao usuario do ERP).
    vd_t text; vd_code text; vd_name text; vd_doc text;
    -- vinculos da Conexao Arpa no ERP (condicao, especie e conta bancaria da baixa).
    -- Estrutura real do Arpa (Anapolis): cabecalho_ordem_servico.condicao_pgto -> vencimentos,
    -- especie da baixa em especie_parcela / apagar_especie, conta da baixa em
    -- lctbancarios (receber: parcela; pagar: origem=4 + item_origem) ou caixa (receber).
    t_venc text; t_esp text; t_esp_parc text; t_esp_pag text; t_lct text; t_cxa text; t_cta text;
    esp_expr text; conta_expr text; conta_nome_expr text; conta_join text := '';
    it_t text; it_ord text; it_prod text; it_qty text; it_unit text; it_disc text;
    cl_t text; cl_code text; cl_name text; cl_doc text;
    fo_t text; fo_code text; fo_name text;
    r_t text; r_code text; r_cust text; r_venc text; r_valor text; r_pago text;
    r_datapg text; r_status text; r_doc text; r_forma text; r_ordem text;
    p_t2 text; p_code2 text; p_forn text; p_venc2 text; p_valor2 text; p_pago2 text;
    p_datapg2 text; p_status2 text; p_doc2 text; p_emissao2 text; p_ordem2 text;
    pairs text; sql text; itens_expr text; cli_join text; cli_nome_expr text; cli_doc_expr text;
    occ_expr text; receber_ok boolean := false; pagar_ok boolean := false;

    -- cliente via cabecalho da venda, quando a tabela de parcelas nao guarda
    -- o cliente direto (ex.: "parcelas" do Anapolis so tem ordem/parcela/valor/
    -- vencimento - o cliente mora em cabecalho_ordem_servico.cliente).
    cli_ref_expr text; cos_t text; cos_cli text; cos_join text;
    -- quitadas: valor pago / data de pagamento / status derivado quando a
    -- tabela de titulos nao tem essas colunas (fica em "*_quitadas").
    q_t text; q_parcela text; q_valor text; q_data text;
    q_join text; q_pago_expr text; q_datapg_expr text; q_status_synth text;
    -- quando a linha foi gravada no Arpa (titulo e baixa), ver grav_expr abaixo.
    r_grav text; r_grav_h text; q_grav text; q_grav_h text; p_lanc2 text; p_lanc_h2 text; grav_expr text;
    -- cancelamento (parcelas_canceladas / apagar_canceladas), duplicata/boleto
    -- (parcelas_duplicata) e numero da parcela - views 2026.12.03.1.
    pc_t text; pc_parc text; pc_data text; pc_hora text; pc_compl text; pc_join text; pc_ts text;
    dp_t text; dp_parc text; dp_data text; dp_hora text; dp_join text; dp_ts text;
    r_parc_num text; st_expr text;
    -- vinculo apagar -> compra: quando nao ha coluna de ordem/pedido direta em
    -- "apagar", o Anapolis liga via apagar_nota_compra.nota -> cabecalho_nota_compra
    -- (mesma cadeia de financeiro/a_pagar.py::_consultar_titulos_pagar_arpa).
    anc_t text; anc_apagar text; anc_nota text; cnc_t text; cnc_cod text; cnc_nota text;
    compra_expr text;
BEGIN
    BEGIN
        EXECUTE $v$
            CREATE OR REPLACE VIEW sync_export.vendas AS
            SELECT v.codigo::text AS entity_key,
                COALESCE(v.updated_at_utc, v.data, TIMESTAMPTZ '2000-01-01 00:00:00+00')::timestamptz AS occurred_at_utc,  -- nunca now(): mudaria a cada leitura e o coletor (limite = agora) nunca leria
                jsonb_build_object(
                    'codigo_venda_arpa', v.codigo, 'data', COALESCE(v.data, v.updated_at_utc),
                    'status', v.status, 'vendedor_codigo', v.codvendedor,
                    'desconto_total', v.desconto, 'especie_pagamento', v.forma_pagamento,
                    'cliente_documento', c.cnpj_cpf, 'cliente_nome', c.nome,
                    'itens', COALESCE((SELECT jsonb_agg(jsonb_build_object(
                        'codigo_produto_arpa', i.codproduto, 'quantidade', i.quantidade,
                        'valor_unitario', i.valorunitario, 'desconto', i.desconto))
                        FROM public.itenspedido i WHERE i.codpedido = v.codigo), '[]'::jsonb)
                )::text AS payload_json,
                concat('arpa-venda-', v.codigo)::text AS trace_id
            FROM public.pedidos v
            LEFT JOIN public.clientes c ON c.codigo = v.codcliente
            WHERE v.codigo IS NOT NULL
        $v$;
        RAISE NOTICE 'sync_export.vendas criada (schema padrao pedidos/itenspedido).';
        vendas_padrao_ok := true;
    EXCEPTION WHEN OTHERS THEN
        RAISE NOTICE 'sync_export.vendas (schema padrao) pulada (%).', SQLERRM;
    END;

    -- ---- fallback dinamico de VENDAS ----
    BEGIN
      IF NOT vendas_padrao_ok THEN
        v_t := sync_export._first_table(ARRAY['cabecalho_ordem_servico','cabecalho_os','cabecalho_venda',
            'vendas','venda','pedidos','pedido']);
        IF v_t IS NULL THEN
            RAISE NOTICE 'sync_export.vendas pulada (tabela de vendas nao encontrada).';
        ELSE
            v_ord  := sync_export._pick(v_t, ARRAY['ordem','codigo','id','numero','pedido','os']);
            v_date := sync_export._pick(v_t, ARRAY['dataordem','data_venda','data','emissao','data_emissao',
                'data_abertura','abertura','data_cadastro','data_criacao','dt_cadastro','created_at','criado_em',
                'data_fechamento','fechamento','data_finalizacao','data_finalizado','encerrado_em']);
            IF v_ord IS NULL OR v_date IS NULL THEN
                RAISE NOTICE 'sync_export.vendas pulada (tabela % sem coluna de ordem/data).', v_t;
            ELSE
                -- hora da venda: por nome; senao a primeira coluna do tipo time da tabela
                v_time := sync_export._pick(v_t, ARRAY['horaordem','hora_ordem','hora','horario','hora_venda',
                    'hora_abertura','hora_emissao','hora_cadastro','hr_ordem','hora_os']);
                IF v_time IS NULL THEN
                    SELECT c.column_name::text INTO v_time
                    FROM information_schema.columns c
                    WHERE c.table_schema = 'public' AND c.table_name::text = v_t
                      AND c.data_type IN ('time without time zone', 'time with time zone')
                    ORDER BY c.ordinal_position
                    LIMIT 1;
                END IF;
                v_ts := sync_export._venda_ts_expr('v', v_t, v_date, v_time, 'Etc/GMT+3');
                v_ts_abertura := v_ts;  -- vai no payload como data_abertura (contrato 2.22.0)
                -- venda fechada: vale a data/hora do fechamento (no Arpa de Anapolis a abertura se
                -- repete entre vendas); aberta ou sem fechamento completo: a abertura acima
                v_fdate := sync_export._pick(v_t, ARRAY['data_fechamento','data_finalizacao','data_encerramento']);
                v_ftime := sync_export._pick(v_t, ARRAY['hora_fechamento','hora_finalizacao','hora_encerramento']);
                v_fh    := sync_export._hora_expr('v', v_t, v_ftime);
                IF v_fdate IS NOT NULL AND v_fh IS NOT NULL THEN
                    -- hora de fechamento vazia/invalida tambem cai na abertura (nao vira 00:00)
                    v_ts := format('COALESCE(CASE WHEN v.%I IS NOT NULL AND %s IS NOT NULL THEN %s END, %s)',
                        v_fdate, v_fh, sync_export._venda_ts_expr('v', v_t, v_fdate, v_ftime, 'Etc/GMT+3'), v_ts);
                ELSE
                    v_fdate := NULL;  -- so para o NOTICE
                END IF;
                v_cust   := sync_export._pick(v_t, ARRAY['cliente','cod_cliente','id_cliente']);
                v_status  := sync_export._pick(v_t, ARRAY['status','situacao']);
                v_cancel  := sync_export._pick(v_t, ARRAY['data_cancelamento','cancelamento','data_cancelada','data_cancelado']);
                v_disc    := sync_export._pick(v_t, ARRAY['desconto','desconto_total','valor_desconto','vlr_desconto']);
                v_especie := sync_export._pick(v_t, ARRAY['especie','forma_pagamento','cod_especie']);
                v_vend    := sync_export._pick(v_t, ARRAY['vendedor','cod_vendedor','codvendedor','id_vendedor','vendedor_id','idvendedor']);
                vd_t      := sync_export._first_table(ARRAY['vendedores','vendedor','funcionarios','funcionario']);
                IF vd_t IS NOT NULL THEN
                    vd_code := sync_export._pick(vd_t, ARRAY['codigo','id','cod_vendedor','vendedor']);
                    vd_name := sync_export._pick(vd_t, ARRAY['nome','descricao','apelido']);
                    vd_doc  := sync_export._pick(vd_t, ARRAY['cpf_cnpj','cnpj_cpf','cpf','cnpj','documento']);
                END IF;
                v_cond    := sync_export._pick(v_t, ARRAY['condicao_pgto','condicao_pagamento','cond_pagamento','cod_condicao']);
                t_venc    := sync_export._first_table(ARRAY['vencimentos']);
                t_esp     := sync_export._first_table(ARRAY['especies']);

                cl_t := sync_export._first_table(ARRAY['clientes','cliente']);
                cli_join := ''; cli_nome_expr := 'NULL'; cli_doc_expr := 'NULL';
                IF cl_t IS NOT NULL AND v_cust IS NOT NULL THEN
                    cl_code := sync_export._pick(cl_t, ARRAY['codigo','id','cliente']);
                    cl_name := sync_export._pick(cl_t, ARRAY['nome','razao','razao_social','fantasia']);
                    cl_doc  := sync_export._pick(cl_t, ARRAY['cnpj_cpf','cpf_cnpj','cnpj','cpf','documento']);
                    IF cl_code IS NOT NULL THEN
                        cli_join := format(' LEFT JOIN public.%I cli ON CAST(cli.%I AS TEXT) = CAST(v.%I AS TEXT)', cl_t, cl_code, v_cust);
                        IF cl_name IS NOT NULL THEN cli_nome_expr := format('cli.%I', cl_name); END IF;
                        IF cl_doc  IS NOT NULL THEN cli_doc_expr  := format('cli.%I', cl_doc); END IF;
                    END IF;
                END IF;

                it_t := sync_export._first_table(ARRAY['itens_ordem_servico','itens_os','itens_venda','itens_pedido',
                    'item_ordem_servico','itens']);
                itens_expr := '''[]''::jsonb';
                IF it_t IS NOT NULL THEN
                    it_ord := sync_export._pick(it_t, ARRAY['ordem','pedido','venda','id_ordem','os']);
                    IF it_ord IS NOT NULL THEN
                        it_prod := sync_export._pick(it_t, ARRAY['produto','cod_produto','id_produto','codigo_produto']);
                        it_qty  := sync_export._pick(it_t, ARRAY['quantidade','qtd','qtde']);
                        it_unit := sync_export._pick(it_t, ARRAY['valor_unitario','preco_unitario','unitario','preco','valor_unit']);
                        it_disc := sync_export._pick(it_t, ARRAY['desconto','valor_desconto','vlr_desconto']);
                        itens_expr := format(
                            'COALESCE((SELECT jsonb_agg(jsonb_build_object(''codigo_produto_arpa'', %s, ''quantidade'', %s, ''valor_unitario'', %s, ''desconto'', %s)%s) FROM public.%I i WHERE %s), ''[]''::jsonb)',
                            CASE WHEN it_prod IS NOT NULL THEN format('i.%I', it_prod) ELSE 'NULL' END,
                            CASE WHEN it_qty  IS NOT NULL THEN format('i.%I', it_qty)  ELSE 'NULL' END,
                            CASE WHEN it_unit IS NOT NULL THEN format('i.%I', it_unit) ELSE 'NULL' END,
                            CASE WHEN it_disc IS NOT NULL THEN format('i.%I', it_disc) ELSE 'NULL' END,
                            -- ordem fixa: sem ela o payload (e o event_id) muda conforme o plano da consulta
                            COALESCE(format(' ORDER BY i.%I', sync_export._pick(it_t, ARRAY['codigo','id','item'])), ''),
                            it_t, sync_export._igual('i', it_t, it_ord, 'v', v_t, v_ord));
                    END IF;
                END IF;

                -- data com hora e offset (timestamptz no jsonb -> "2026-11-25T14:32:10-03:00");
                -- so a data fazia o ERP gravar a venda as 00:00.
                -- data = fechamento (abertura enquanto a venda esta aberta); data_abertura = abertura.
                -- No ERP: Venda.data_fechamento e Venda.data_abertura (ERP 1.0.0).
                pairs := format('''codigo_venda_arpa'', v.%I::text, ''data'', %s, ''data_abertura'', %s',
                    v_ord, v_ts, v_ts_abertura);
                IF v_status  IS NOT NULL THEN pairs := pairs || format(', ''status'', v.%I::text', v_status); END IF;
                IF v_vend    IS NOT NULL THEN pairs := pairs || format(', ''vendedor_codigo'', v.%I::text', v_vend); END IF;
                IF v_vend IS NOT NULL AND vd_code IS NOT NULL AND vd_name IS NOT NULL THEN
                    pairs := pairs || format(', ''vendedor_nome'', (SELECT vd.%I::text FROM public.%I vd WHERE CAST(vd.%I AS TEXT) = CAST(v.%I AS TEXT) LIMIT 1)', vd_name, vd_t, vd_code, v_vend);
                    IF vd_doc IS NOT NULL THEN
                        pairs := pairs || format(', ''vendedor_documento'', (SELECT vd.%I::text FROM public.%I vd WHERE CAST(vd.%I AS TEXT) = CAST(v.%I AS TEXT) LIMIT 1)', vd_doc, vd_t, vd_code, v_vend);
                    END IF;
                END IF;
                IF v_disc    IS NOT NULL THEN pairs := pairs || format(', ''desconto_total'', v.%I', v_disc); END IF;
                IF v_especie IS NOT NULL THEN pairs := pairs || format(', ''especie_pagamento'', v.%I::text', v_especie); END IF;
                IF v_especie IS NOT NULL AND t_esp IS NOT NULL THEN
                    pairs := pairs || format(', ''especie_descricao'', (SELECT es.descricao::text FROM public.%I es WHERE CAST(es.codigo AS TEXT) = CAST(v.%I AS TEXT))', t_esp, v_especie);
                END IF;
                IF v_cond IS NOT NULL THEN
                    pairs := pairs || format(', ''condicao_pagamento'', v.%I::text', v_cond);
                    IF t_venc IS NOT NULL THEN
                        pairs := pairs || format(', ''condicao_descricao'', (SELECT vc.descricao::text FROM public.%I vc WHERE CAST(vc.codigo AS TEXT) = CAST(v.%I AS TEXT))', t_venc, v_cond);
                    END IF;
                END IF;
                pairs := pairs || format(', ''cliente_documento'', %s, ''cliente_nome'', %s', cli_doc_expr, cli_nome_expr);
                pairs := pairs || format(', ''itens'', %s', itens_expr);

                -- Venda cancelada (views 2026.12.03.1, contrato 2.25.0): antes era
                -- excluida da view e nunca virava cancelada no ERP. Vai com
                -- data_cancelamento (data + hora) e o cancelamento entra no
                -- occurred_at, para o coletor ler o cancelamento feito depois da venda.
                -- Venda nao cancelada: data_cancelamento null e occurred_at igual ao de antes.
                v_cancel_ts := NULL;
                IF v_cancel IS NOT NULL THEN
                    v_cancel_h  := sync_export._pick(v_t, ARRAY['hora_cancelamento','hora_cancelada','hora_cancelado']);
                    v_cancel_ts := sync_export._venda_ts_expr('v', v_t, v_cancel, v_cancel_h, 'Etc/GMT+3');
                    pairs := pairs || format(', ''data_cancelamento'', %s', v_cancel_ts);
                END IF;

                -- Nota fiscal da venda (views 2026.12.28.3, contrato 2.27.0): o ERP usa o
                -- numero para reconhecer a venda do Mercado Livre faturada no Arpa e nao
                -- contar as duas. Mesmas tabelas/colunas do importador do Sync Direto, que
                -- trazia a nota em Anapolis e Brasilia: coluna no cabecalho da venda, senao
                -- a tabela de notas, uma por venda. Em Anapolis a mesma venda chega a ter 25 linhas
                -- (nota cancelada e emitida de novo): cancelada nao vale, nota de venda (tipo V)
                -- vem antes de devolucao/remessa, e entre elas a de emissao mais recente.
                -- Sem nenhuma das duas as chaves nao vao, e o ERP mantem o que ja tem.
                -- A emissao entra no occurred_at: nota emitida dias depois do fechamento
                -- precisa ser lida de novo pelo coletor.
                nt_join := ''; nt_ts := NULL; nota_expr := NULL; nt_serie := NULL;
                v_nota := sync_export._pick(v_t, ARRAY['numero_nota','nota','nf','numero_nf']);
                IF v_nota IS NOT NULL THEN
                    nota_expr := format('NULLIF(NULLIF(btrim(v.%I::text), ''''), ''0'')', v_nota);
                END IF;
                nt_t := sync_export._first_table(ARRAY['notas','nota','notas_fiscais','nota_fiscal','nfe','nfes']);
                IF nt_t IS NOT NULL THEN
                    nt_ord  := sync_export._pick(nt_t, ARRAY['ordem','cabecalho_ordem_servico','pedido','venda','codigo','id']);
                    nt_nota := sync_export._pick(nt_t, ARRAY['nota','numero_nota','nf','numero_nf']);
                    IF nt_ord IS NOT NULL AND nt_nota IS NOT NULL THEN
                        nt_serie := sync_export._pick(nt_t, ARRAY['serie','serie_nota','serie_nf']);
                        nt_emis  := sync_export._pick(nt_t, ARRAY['dataemissao','data_emissao','emissao','data_nota',
                            'data_nf','data_saida','controle_data','data']);
                        IF nt_emis IS NOT NULL AND sync_export._coltype(nt_t, nt_emis) <> 'date'
                           AND sync_export._coltype(nt_t, nt_emis) NOT LIKE 'timestamp%' THEN
                            nt_emis := NULL;  -- data em texto: nao arrisca derrubar a view
                        END IF;
                        nt_hora := sync_export._pick(nt_t, ARRAY['hora_emissao','horaemissao','hora_nota','controle_hora','hora','hora_saida']);
                        nt_canc := sync_export._pick(nt_t, ARRAY['cancelada','cancelado','nota_cancelada']);
                        nt_tipo := sync_export._pick(nt_t, ARRAY['tipo']);
                        nt_join := format(
                            ' LEFT JOIN (SELECT DISTINCT ON (CAST(x.%1$I AS TEXT)) CAST(x.%1$I AS TEXT) AS _sync_chave, x.* FROM public.%2$I x'
                            || ' WHERE NULLIF(NULLIF(btrim(x.%3$I::text), ''''), ''0'') IS NOT NULL%6$s'
                            || ' ORDER BY CAST(x.%1$I AS TEXT)%4$s, x.%3$I::text DESC) nt ON nt._sync_chave = CAST(v.%5$I AS TEXT)',
                            nt_ord, nt_t, nt_nota,
                            CASE WHEN nt_tipo IS NOT NULL THEN format(', (upper(btrim(x.%I::text)) = ''V'') DESC NULLS LAST', nt_tipo) ELSE '' END
                            || CASE WHEN nt_emis IS NOT NULL THEN format(', x.%I DESC NULLS LAST', nt_emis) ELSE '' END
                            || CASE WHEN nt_hora IS NOT NULL THEN format(', x.%I DESC NULLS LAST', nt_hora) ELSE '' END,
                            v_ord,
                            CASE WHEN nt_canc IS NOT NULL
                                THEN format(' AND upper(btrim(COALESCE(x.%I::text, ''''))) NOT IN (''S'', ''SIM'', ''T'', ''TRUE'', ''1'')', nt_canc)
                                ELSE '' END);
                        nota_expr := CASE WHEN nota_expr IS NULL THEN format('btrim(nt.%I::text)', nt_nota)
                                          ELSE format('COALESCE(%s, btrim(nt.%I::text))', nota_expr, nt_nota) END;
                        IF nt_emis IS NOT NULL THEN
                            nt_ts := sync_export._venda_ts_expr('nt', nt_t, nt_emis, nt_hora, 'Etc/GMT+3');
                        END IF;
                    END IF;
                END IF;
                IF nota_expr IS NOT NULL THEN
                    pairs := pairs || format(', ''numero_nota'', %s', nota_expr);
                    IF nt_serie IS NOT NULL THEN
                        -- a serie e a emissao sao da linha de notas: so valem se o numero for o dela
                        pairs := pairs || format(', ''serie_nota'', CASE WHEN %s = btrim(nt.%I::text) THEN NULLIF(btrim(nt.%I::text), '''') END',
                            nota_expr, nt_nota, nt_serie);
                    END IF;
                    IF nt_ts IS NOT NULL THEN
                        pairs := pairs || format(', ''data_emissao_nota'', CASE WHEN %s = btrim(nt.%I::text) THEN %s END',
                            nota_expr, nt_nota, nt_ts);
                    END IF;
                END IF;
                occ_extra := '';
                IF v_cancel_ts IS NOT NULL THEN occ_extra := occ_extra || format(', sync_export._nao_futuro(%s)', v_cancel_ts); END IF;
                IF nt_ts IS NOT NULL THEN occ_extra := occ_extra || format(', sync_export._nao_futuro(%s)', nt_ts); END IF;

                sql := 'CREATE OR REPLACE VIEW sync_export.vendas AS SELECT '
                    || format('v.%I::text', v_ord) || ' AS entity_key, '
                    || CASE WHEN occ_extra <> ''
                        THEN format('COALESCE(GREATEST(%s%s), %s)', v_ts, occ_extra, fixed)
                        ELSE format('COALESCE(%s, %s)', v_ts, fixed) END || ' AS occurred_at_utc, '
                    || 'jsonb_build_object(' || pairs || ')::text AS payload_json, '
                    || format('(''arpa-venda-'' || v.%I)::text', v_ord) || ' AS trace_id '
                    || format('FROM public.%I v', v_t) || cli_join || nt_join
                    || format(' WHERE v.%I IS NOT NULL', v_ord);
                EXECUTE sql;
                RAISE NOTICE 'sync_export.vendas criada (fallback dinamico, tabela %, data %, hora %, fechamento %).',
                    v_t, v_date, COALESCE(v_time, 'sem coluna de hora'),
                    CASE WHEN v_fdate IS NOT NULL THEN v_fdate || ' + ' || v_ftime ELSE 'nao usado' END;
                RAISE NOTICE 'sync_export.vendas: nota fiscal via cabecalho %, tabela % (ordem %, numero %, serie %, emissao %).',
                    COALESCE(v_nota, '-'), CASE WHEN nt_join <> '' THEN nt_t ELSE '-' END, COALESCE(nt_ord, '-'),
                    COALESCE(nt_nota, '-'), COALESCE(nt_serie, '-'), COALESCE(nt_emis, '-');
            END IF;
        END IF;
      END IF;
    EXCEPTION WHEN OTHERS THEN
        RAISE NOTICE 'sync_export.vendas (fallback dinamico) pulada (%).', SQLERRM;
    END;

    -- financeiro: contas_receber (natureza=receber) + contas_pagar
    -- (natureza=pagar, so se a tabela existir). O ERP grava TituloReceber /
    -- TituloPagar conforme `natureza`. entity_key do pagar leva prefixo 'pag-'
    -- para nao colidir com o codigo de um titulo a receber homonimo.
    fin_receber_sql := $f$
        SELECT r.codigo::text AS entity_key,
            COALESCE(sync_export._nao_futuro(r.updated_at_utc),
                GREATEST(sync_export._nao_futuro((SELECT pd.data FROM public.pedidos pd WHERE pd.codigo = r.codpedido LIMIT 1)::timestamptz),
                         sync_export._nao_futuro(r.datapagamento::timestamptz)),
                TIMESTAMPTZ '2000-01-01 00:00:00+00')::timestamptz AS occurred_at_utc,
            jsonb_build_object(
                'titulo_externo_id', r.codigo, 'natureza', 'receber',
                'codigo_venda_arpa', r.codpedido, 'cliente_documento', c.cnpj_cpf,
                'cliente_nome', c.nome, 'especie_pagamento', r.forma_pagamento,
                'valor_base', r.valor, 'valor_recebido', r.valorpago,
                'vencimento', r.vencimento, 'data_recebimento', r.datapagamento,
                'status', r.status, 'documento', r.documento
            )::text AS payload_json,
            concat('arpa-financeiro-', r.codigo)::text AS trace_id
        FROM public.contas_receber r
        LEFT JOIN public.clientes c ON c.codigo = r.codcliente
        WHERE r.codigo IS NOT NULL
    $f$;

    IF to_regclass('public.contas_pagar') IS NOT NULL THEN
        fin_pagar_sql := $fp$
            UNION ALL
            SELECT ('pag-' || p.codigo)::text AS entity_key,
                COALESCE(sync_export._nao_futuro(p.updated_at_utc),
                    GREATEST(sync_export._nao_futuro(p.dataemissao::timestamptz), sync_export._nao_futuro(p.datapagamento::timestamptz)),
                    TIMESTAMPTZ '2000-01-01 00:00:00+00')::timestamptz AS occurred_at_utc,
                jsonb_build_object(
                    'titulo_externo_id', p.codigo, 'natureza', 'pagar',
                    'compra_externa_id', p.codpedido, 'documento', p.documento,
                    'fornecedor_codigo', p.codfornecedor, 'fornecedor_nome', f.nome,
                    'especie_pagamento', p.forma_pagamento,
                    'valor_base', p.valor, 'valor_pago', p.valorpago,
                    'vencimento', p.vencimento, 'data_pagamento', p.datapagamento,
                    'emissao', p.dataemissao, 'status', p.status
                )::text AS payload_json,
                concat('arpa-financeiro-pag-', p.codigo)::text AS trace_id
            FROM public.contas_pagar p
            LEFT JOIN public.clientes f ON f.codigo = p.codfornecedor
            WHERE p.codigo IS NOT NULL
        $fp$;
    END IF;

    BEGIN
        EXECUTE 'CREATE OR REPLACE VIEW sync_export.financeiro AS ' || fin_receber_sql || fin_pagar_sql;
        RAISE NOTICE 'sync_export.financeiro criada% (schema padrao).',
            CASE WHEN fin_pagar_sql <> '' THEN ' (receber + pagar)' ELSE ' (receber)' END;
        fin_padrao_ok := true;
    EXCEPTION WHEN OTHERS THEN
        -- o ramo de contas_pagar bateu num schema diferente do template;
        -- recria so com contas_receber para nao regredir o que ja funcionava.
        BEGIN
            EXECUTE 'CREATE OR REPLACE VIEW sync_export.financeiro AS ' || fin_receber_sql;
            RAISE NOTICE 'sync_export.financeiro criada (receber; pagar pulado: %).', SQLERRM;
            fin_padrao_ok := true;
        EXCEPTION WHEN OTHERS THEN
            RAISE NOTICE 'sync_export.financeiro (schema padrao) pulada (%).', SQLERRM;
        END;
    END;

    -- ---- fallback dinamico de FINANCEIRO (receber + pagar) ----
    BEGIN
      IF NOT fin_padrao_ok THEN
        r_t := sync_export._first_table(ARRAY['parcelas','parcela','contas_receber','conta_receber',
            'titulos_receber','titulo_receber','receber']);
        IF r_t IS NULL THEN
            RAISE NOTICE 'sync_export.financeiro (receber, fallback) pulada (tabela nao encontrada).';
        ELSE
            r_code  := sync_export._pick(r_t, ARRAY['codigo','id','parcela']);
            r_venc  := sync_export._pick(r_t, ARRAY['vencimento','data_vencimento','vencto']);
            r_valor := sync_export._pick(r_t, ARRAY['valor','valor_parcela','vlr_parcela','valor_original']);
            IF r_code IS NULL OR r_venc IS NULL OR r_valor IS NULL THEN
                RAISE NOTICE 'sync_export.financeiro (receber, fallback) pulada (tabela % sem codigo/vencimento/valor).', r_t;
            ELSE
                r_cust   := sync_export._pick(r_t, ARRAY['cliente','cd_cliente','cod_cliente','id_cliente']);
                r_pago   := sync_export._pick(r_t, ARRAY['valor_pago','vlr_pago','pago','valor_recebido','valor_quitado']);
                r_datapg := sync_export._pick(r_t, ARRAY['data_pagamento','data_pgto','quitacao','data_recebimento','recebimento']);
                r_status := sync_export._pick(r_t, ARRAY['status','situacao']);
                r_doc    := sync_export._pick(r_t, ARRAY['documento','numero_documento','nr_documento']);
                r_forma  := sync_export._pick(r_t, ARRAY['forma_pagamento','especie','tipo_pagamento','meio_pagamento']);
                r_ordem  := sync_export._pick(r_t, ARRAY['ordem','pedido','id_ordem','venda','id_venda','pedido_id','venda_id']);

                -- cliente: direto na tabela, senao via cabecalho da venda (ordem) -
                -- caso do Anapolis, onde "parcelas" nao guarda cliente.
                cli_ref_expr := NULL; cos_join := '';
                IF r_cust IS NOT NULL THEN
                    cli_ref_expr := format('r.%I', r_cust);
                ELSIF r_ordem IS NOT NULL THEN
                    cos_t := sync_export._first_table(ARRAY['cabecalho_ordem_servico']);
                    IF cos_t IS NOT NULL THEN
                        cos_cli := sync_export._pick(cos_t, ARRAY['cliente','cd_cliente','cod_cliente']);
                        IF cos_cli IS NOT NULL THEN
                            cos_join := format(' LEFT JOIN public.%I cos ON CAST(cos.ordem AS TEXT) = CAST(r.%I AS TEXT)', cos_t, r_ordem);
                            cli_ref_expr := format('cos.%I', cos_cli);
                        END IF;
                    END IF;
                END IF;

                cl_t := sync_export._first_table(ARRAY['clientes','cliente']);
                cli_join := ''; cli_nome_expr := 'NULL'; cli_doc_expr := 'NULL';
                IF cl_t IS NOT NULL AND cli_ref_expr IS NOT NULL THEN
                    cl_code := sync_export._pick(cl_t, ARRAY['codigo','id','cliente']);
                    cl_name := sync_export._pick(cl_t, ARRAY['nome','razao','razao_social','fantasia']);
                    cl_doc  := sync_export._pick(cl_t, ARRAY['cnpj_cpf','cpf_cnpj','cnpj','cpf','documento']);
                    IF cl_code IS NOT NULL THEN
                        cli_join := format(' LEFT JOIN public.%I cli ON CAST(cli.%I AS TEXT) = CAST(%s AS TEXT)', cl_t, cl_code, cli_ref_expr);
                        IF cl_name IS NOT NULL THEN cli_nome_expr := format('cli.%I', cl_name); END IF;
                        IF cl_doc  IS NOT NULL THEN cli_doc_expr  := format('cli.%I', cl_doc); END IF;
                    END IF;
                END IF;

                -- quitadas: valor pago / data de pagamento / status derivado quando
                -- a tabela de titulos nao tem essas colunas direto (caso do
                -- Anapolis: "parcelas" nao tem status/valor_pago/data_pagamento -
                -- isso mora em "parcelas_quitadas", ligada por parcelas.codigo).
                q_t := sync_export._first_table(ARRAY['parcelas_quitadas','contas_receber_quitadas','conta_receber_quitada','titulos_receber_quitados']);
                q_join := ''; q_pago_expr := 'NULL'; q_datapg_expr := 'NULL'; q_status_synth := NULL;
                IF q_t IS NOT NULL THEN
                    q_parcela := sync_export._pick(q_t, ARRAY['parcela','codigo_parcela','id_parcela','codigo_id']);
                    IF q_parcela IS NOT NULL THEN
                        q_join := format(' LEFT JOIN public.%I pq ON CAST(pq.%I AS TEXT) = CAST(r.%I AS TEXT)', q_t, q_parcela, r_code);
                        q_valor := sync_export._pick(q_t, ARRAY['valor_pago','vlr_pago','valor','valor_pagamento']);
                        q_data  := sync_export._pick(q_t, ARRAY['data_pagamento','data_pgto','quitacao','data_quitacao','dt_pagamento','dt_quitacao']);
                        IF q_valor IS NOT NULL THEN q_pago_expr := format('pq.%I', q_valor); END IF;
                        IF q_data  IS NOT NULL THEN q_datapg_expr := format('pq.%I', q_data); END IF;
                        q_status_synth := format('CASE WHEN pq.%I IS NULL THEN ''ABERTO'' ELSE ''PAGO'' END', q_parcela);
                    END IF;
                END IF;

                -- Cancelamento da parcela (views 2026.12.03.1, contrato 2.25.0). No Arpa a
                -- parcela cancelada (ex.: venda cancelada) continua em "parcelas" e ganha
                -- uma linha em "parcelas_canceladas"; sem isto chegava ao ERP como ABERTO
                -- (1.542 em Brasilia). Uma linha por parcela: nunca multiplica a linha.
                pc_join := ''; pc_parc := NULL; pc_ts := NULL; pc_compl := NULL;
                pc_t := sync_export._first_table(ARRAY['parcelas_canceladas','contas_receber_canceladas','titulos_receber_cancelados']);
                IF pc_t IS NOT NULL THEN
                    pc_parc := sync_export._pick(pc_t, ARRAY['parcela','codigo_parcela','id_parcela']);
                    IF pc_parc IS NOT NULL THEN
                        pc_data  := sync_export._pick(pc_t, ARRAY['data','data_cancelamento']);
                        pc_hora  := sync_export._pick(pc_t, ARRAY['hora','hora_cancelamento']);
                        pc_compl := sync_export._pick(pc_t, ARRAY['complemento','observacao','motivo_descricao']);
                        pc_join := sync_export._join_uma_por_chave('pc', pc_t, pc_parc, format('r.%I', r_code), pc_data);
                        IF pc_data IS NOT NULL THEN
                            pc_ts := sync_export._venda_ts_expr('pc', pc_t, pc_data, pc_hora, 'Etc/GMT+3');
                        END IF;
                    END IF;
                END IF;

                -- Duplicata/boleto da parcela (parcelas_duplicata, a mesma tabela do
                -- importador do Sync Direto). Com a tabela presente as chaves vao sempre
                -- (null sem boleto), para o ERP limpar o boleto apagado no Arpa; sem a
                -- tabela nao vao, e o ERP mantem o que ja tem.
                dp_join := ''; dp_ts := NULL;
                dp_t := sync_export._first_table(ARRAY['parcelas_duplicata','parcela_duplicata']);
                IF dp_t IS NOT NULL THEN
                    dp_parc := sync_export._pick(dp_t, ARRAY['parcela','codigo_parcela','id_parcela']);
                    IF dp_parc IS NOT NULL THEN
                        dp_data := sync_export._pick(dp_t, ARRAY['data','data_geracao','data_emissao']);
                        dp_hora := sync_export._pick(dp_t, ARRAY['hora','hora_geracao']);
                        dp_join := sync_export._join_uma_por_chave('pdup', dp_t, dp_parc, format('r.%I', r_code), dp_data);
                        IF dp_data IS NOT NULL THEN
                            dp_ts := sync_export._venda_ts_expr('pdup', dp_t, dp_data, dp_hora, 'Etc/GMT+3');
                        END IF;
                    END IF;
                END IF;

                pairs := format('''titulo_externo_id'', r.%I::text, ''natureza'', ''receber''', r_code);
                IF r_ordem  IS NOT NULL THEN pairs := pairs || format(', ''codigo_venda_arpa'', r.%I::text', r_ordem); END IF;
                -- numero da parcela (1, 2, 3...), distinto do codigo do titulo e da duplicata
                r_parc_num := sync_export._pick(r_t, ARRAY['parcela','numero_parcela','nr_parcela','num_parcela']);
                IF r_parc_num IS NOT NULL AND r_parc_num IS DISTINCT FROM r_code THEN
                    pairs := pairs || format(', ''parcela_numero'', r.%I::text', r_parc_num);
                END IF;
                pairs := pairs || format(', ''cliente_documento'', %s, ''cliente_nome'', %s', cli_doc_expr, cli_nome_expr);
                IF r_forma  IS NOT NULL THEN pairs := pairs || format(', ''especie_pagamento'', r.%I::text', r_forma); END IF;
                pairs := pairs || format(', ''valor_base'', r.%I', r_valor);
                pairs := pairs || format(', ''valor_recebido'', COALESCE(%s, %s, 0)',
                    CASE WHEN r_pago IS NOT NULL THEN format('r.%I', r_pago) ELSE 'NULL' END, q_pago_expr);
                pairs := pairs || format(', ''vencimento'', r.%I', r_venc);
                pairs := pairs || format(', ''data_recebimento'', COALESCE(%s, %s)',
                    CASE WHEN r_datapg IS NOT NULL THEN format('r.%I', r_datapg) ELSE 'NULL' END, q_datapg_expr);
                st_expr := NULL;
                IF r_status IS NOT NULL THEN
                    st_expr := format('r.%I::text', r_status);
                ELSIF q_status_synth IS NOT NULL THEN
                    st_expr := q_status_synth;
                END IF;
                IF pc_join <> '' THEN
                    st_expr := format('CASE WHEN pc.%I IS NOT NULL THEN ''CANCELADO'' ELSE %s END', pc_parc, COALESCE(st_expr, 'NULL'));
                    IF pc_compl IS NOT NULL THEN
                        pairs := pairs || format(', ''motivo_cancelamento'', pc.%I::text', pc_compl);
                    END IF;
                END IF;
                IF st_expr IS NOT NULL THEN pairs := pairs || format(', ''status'', %s', st_expr); END IF;
                IF r_doc    IS NOT NULL THEN pairs := pairs || format(', ''documento'', r.%I::text', r_doc); END IF;
                IF dp_join <> '' THEN
                    pairs := pairs || format(', ''numero_duplicata'', %s', sync_export._primeira_col_or_null('pdup', dp_t, ARRAY['duplicata','numero_duplicata','duplicata_numero'], 'text'));
                    pairs := pairs || format(', ''linha_digitavel'', %s', sync_export._primeira_col_or_null('pdup', dp_t, ARRAY['linha_digitavel','linhadigitavel'], 'text'));
                    pairs := pairs || format(', ''codigo_barras'', %s', sync_export._primeira_col_or_null('pdup', dp_t, ARRAY['codigo_barras','codigobarras','cod_barras'], 'text'));
                    pairs := pairs || format(', ''enviado_banco'', %s', sync_export._primeira_col_or_null('pdup', dp_t, ARRAY['enviado_banco','enviado'], 'boolean'));
                    pairs := pairs || format(', ''codigo_boleto_externo'', %s', sync_export._primeira_col_or_null('pdup', dp_t, ARRAY['boleto_externo','codigo_boleto_externo'], 'text'));
                END IF;
                t_esp      := sync_export._first_table(ARRAY['especies']);
                t_esp_parc := sync_export._first_table(ARRAY['especie_parcela']);
                t_lct      := sync_export._first_table(ARRAY['lctbancarios']);
                t_cxa      := sync_export._first_table(ARRAY['caixa']);
                t_cta      := sync_export._first_table(ARRAY['ctabancarias']);
                -- especie da baixa (a de maior valor quando a baixa usou mais de uma)
                IF r_forma IS NULL AND t_esp_parc IS NOT NULL THEN
                    esp_expr := format('(SELECT ep.especie FROM public.%I ep WHERE %s ORDER BY ep.valor DESC NULLS LAST, ep.codigo LIMIT 1)', t_esp_parc,
                        sync_export._igual('ep', t_esp_parc, 'parcela', 'r', r_t, r_code));
                    pairs := pairs || format(', ''especie_pagamento'', %s::text', esp_expr);
                    IF t_esp IS NOT NULL THEN
                        pairs := pairs || format(', ''especie_descricao'', (SELECT es.descricao::text FROM public.%I es WHERE es.codigo = %s)', t_esp, esp_expr);
                    END IF;
                END IF;
                -- conta da baixa: lancamento bancario da parcela; sem ele, baixa no caixa do Arpa
                -- (lctbancarios e caixa nao tem indice por parcela: juncao, uma leitura so)
                conta_expr := NULL; conta_nome_expr := NULL; conta_join := '';
                IF t_lct IS NOT NULL THEN
                    conta_join := format(' LEFT JOIN (SELECT DISTINCT ON (CAST(l.parcela AS TEXT)) CAST(l.parcela AS TEXT) AS _chave, l.ctabancaria FROM public.%I l'
                        || ' WHERE l.parcela IS NOT NULL ORDER BY CAST(l.parcela AS TEXT), l.codigo DESC) lb ON lb._chave = CAST(r.%I AS TEXT)', t_lct, r_code);
                    conta_expr := 'lb.ctabancaria::text';
                    IF t_cta IS NOT NULL THEN
                        conta_nome_expr := format('(SELECT ct.nome::text FROM public.%I ct WHERE ct.conta::text = %s)', t_cta, conta_expr);
                    END IF;
                END IF;
                IF t_cxa IS NOT NULL AND sync_export._pick(t_cxa, ARRAY['parcela']) IS NOT NULL THEN
                    conta_join := conta_join || format(' LEFT JOIN (SELECT DISTINCT CAST(cx.parcela AS TEXT) AS _chave FROM public.%I cx'
                        || ' WHERE cx.parcela IS NOT NULL) cxp ON cxp._chave = CAST(r.%I AS TEXT)', t_cxa, r_code);
                    conta_expr := format('COALESCE(%s, CASE WHEN cxp._chave IS NOT NULL THEN ''CAIXA'' END)', COALESCE(conta_expr, 'NULL'));
                    conta_nome_expr := format('COALESCE(%s, CASE WHEN %s = ''CAIXA'' THEN ''Caixa do Arpa'' END)',
                        COALESCE(conta_nome_expr, 'NULL'), conta_expr);
                END IF;
                IF conta_expr IS NOT NULL THEN
                    pairs := pairs || format(', ''conta_bancaria'', %s', conta_expr);
                    IF conta_nome_expr IS NOT NULL THEN pairs := pairs || format(', ''conta_bancaria_nome'', %s', conta_nome_expr); END IF;
                END IF;

                -- data da venda pelo cabecalho (mesma tabela/chave da view de vendas)
                venda_dt_expr := 'NULL';
                IF r_ordem IS NOT NULL THEN
                    fv_t := sync_export._first_table(ARRAY['cabecalho_ordem_servico','cabecalho_os','cabecalho_venda',
                        'vendas','venda','pedidos','pedido']);
                    IF fv_t IS NOT NULL THEN
                        fv_ord  := sync_export._pick(fv_t, ARRAY['ordem','codigo','id','numero','pedido','os']);
                        fv_date := sync_export._pick(fv_t, ARRAY['dataordem','data_venda','data','emissao','data_emissao',
                            'data_abertura','abertura','data_cadastro','data_criacao','dt_cadastro','created_at','criado_em',
                            'data_fechamento','fechamento','data_finalizacao','data_finalizado','encerrado_em']);
                        IF fv_ord IS NOT NULL AND fv_date IS NOT NULL THEN
                            venda_dt_expr := format('(SELECT %s FROM public.%I fv WHERE %s LIMIT 1)',
                                sync_export._occurred_expr('fv', fv_t, fv_date, 'Etc/GMT+3'), fv_t,
                                sync_export._igual('fv', fv_t, fv_ord, 'r', r_t, r_ordem));
                        END IF;
                    END IF;
                END IF;
                r_emis := sync_export._pick(r_t, ARRAY['emissao','data_emissao','dataemissao','data_lancamento','lancamento','data_cadastro']);
                IF r_emis IS NOT NULL THEN
                    venda_dt_expr := format('COALESCE(%s, %s)', venda_dt_expr, sync_export._occurred_expr('r', r_t, r_emis, 'Etc/GMT+3'));
                END IF;
                pg_dt_expr := format('COALESCE(%s, %s)',
                    CASE WHEN r_datapg IS NOT NULL THEN sync_export._occurred_expr('r', r_t, r_datapg, 'Etc/GMT+3') ELSE 'NULL' END,
                    CASE WHEN q_datapg_expr <> 'NULL' THEN sync_export._occurred_expr('pq', q_t, q_data, 'Etc/GMT+3') ELSE 'NULL' END);
                -- Momento em que a parcela e a baixa foram gravadas no Arpa. A data
                -- de pagamento (e a da venda) pode ser retroativa: em Anapolis 1/3
                -- das baixas e gravada mais de 2 dias depois do pagamento, e sem
                -- isto ficava atras da posicao do coletor e nunca era lida.
                grav_expr := 'NULL';
                r_grav := sync_export._pick(r_t, ARRAY['data_lancamento','data_cadastro','datacadastro','data_criacao','data']);
                IF r_grav IS NOT NULL THEN
                    r_grav_h := sync_export._pick(r_t, ARRAY['hora_lancamento','hora_cadastro','hora']);
                    grav_expr := sync_export._venda_ts_expr('r', r_t, r_grav, r_grav_h, 'Etc/GMT+3');
                END IF;
                IF q_join <> '' THEN
                    q_grav := sync_export._pick(q_t, ARRAY['data_lancamento','data_cadastro','data']);
                    IF q_grav IS NOT NULL AND q_grav IS DISTINCT FROM q_data THEN
                        q_grav_h := sync_export._pick(q_t, ARRAY['hora_lancamento','hora_cadastro','hora']);
                        grav_expr := format('GREATEST(%s, %s)', grav_expr, sync_export._venda_ts_expr('pq', q_t, q_grav, q_grav_h, 'Etc/GMT+3'));
                    END IF;
                END IF;
                -- cancelamento e boleto gravados depois da parcela tambem precisam
                -- chegar: entram no momento de gravacao (sem eles o coletor nunca le).
                IF pc_ts IS NOT NULL THEN grav_expr := format('GREATEST(%s, %s)', grav_expr, pc_ts); END IF;
                IF dp_ts IS NOT NULL THEN grav_expr := format('GREATEST(%s, %s)', grav_expr, dp_ts); END IF;
                occ_expr := format('COALESCE(GREATEST(sync_export._nao_futuro(%s), sync_export._nao_futuro(%s), sync_export._nao_futuro(%s)), %s)',
                    venda_dt_expr, pg_dt_expr, grav_expr, fixed);

                fin_receber_sql := 'SELECT '
                    || format('r.%I::text', r_code) || ' AS entity_key, '
                    || occ_expr || ' AS occurred_at_utc, '
                    || 'jsonb_build_object(' || pairs || ')::text AS payload_json, '
                    || format('(''arpa-financeiro-'' || r.%I)::text', r_code) || ' AS trace_id '
                    || format('FROM public.%I r', r_t) || cos_join || cli_join || q_join || pc_join || dp_join || conta_join
                    || format(' WHERE r.%I IS NOT NULL', r_code);
                receber_ok := true;
            END IF;
        END IF;
      END IF;
    EXCEPTION WHEN OTHERS THEN
        RAISE NOTICE 'sync_export.financeiro (receber, fallback) pulada (%).', SQLERRM;
    END;

    BEGIN
      IF receber_ok THEN
        p_t2 := sync_export._first_table(ARRAY['contas_pagar','conta_pagar','parcelas_pagar','titulos_pagar',
            'pagar','apagar','contasapagar']);
        IF p_t2 IS NOT NULL THEN
            p_code2  := sync_export._pick(p_t2, ARRAY['codigo','id','titulo','parcela']);
            p_venc2  := sync_export._pick(p_t2, ARRAY['vencimento','data_vencimento','vencto']);
            p_valor2 := sync_export._pick(p_t2, ARRAY['valor','valor_parcela','vlr_parcela','valor_original']);
            IF p_code2 IS NOT NULL AND p_venc2 IS NOT NULL AND p_valor2 IS NOT NULL THEN
                p_forn     := sync_export._pick(p_t2, ARRAY['fornecedor','cd_fornecedor','cod_fornecedor','id_fornecedor']);
                p_pago2    := sync_export._pick(p_t2, ARRAY['valor_pago','vlr_pago','pago']);
                p_datapg2  := sync_export._pick(p_t2, ARRAY['data_pagamento','data_pgto','quitacao']);
                p_status2  := sync_export._pick(p_t2, ARRAY['status','situacao']);
                p_doc2     := sync_export._pick(p_t2, ARRAY['documento','numero_documento','nr_documento']);
                p_emissao2 := sync_export._pick(p_t2, ARRAY['emissao','data_emissao','dataemissao']);
                p_ordem2   := sync_export._pick(p_t2, ARRAY['ordem','pedido','id_ordem','compra','id_compra','pedido_id']);

                fo_t := sync_export._first_table(ARRAY['fornecedores','fornecedor']);
                cli_join := ''; cli_nome_expr := '''Nao informado''';
                IF fo_t IS NOT NULL AND p_forn IS NOT NULL THEN
                    fo_code := sync_export._pick(fo_t, ARRAY['codigo','id','fornecedor']);
                    fo_name := sync_export._pick(fo_t, ARRAY['nome','razao','razao_social','fantasia']);
                    IF fo_code IS NOT NULL AND fo_name IS NOT NULL THEN
                        cli_join := format(' LEFT JOIN public.%I forn ON CAST(forn.%I AS TEXT) = CAST(p.%I AS TEXT)', fo_t, fo_code, p_forn);
                        cli_nome_expr := format('COALESCE(forn.%I, ''Nao informado'')', fo_name);
                    END IF;
                END IF;

                -- vinculo com a compra: coluna direta (ordem/pedido/...), senao a
                -- cadeia apagar -> apagar_nota_compra -> cabecalho_nota_compra
                -- (caso do Anapolis: "apagar" nao tem coluna de ordem/pedido).
                compra_expr := NULL;
                IF p_ordem2 IS NOT NULL THEN
                    compra_expr := format('p.%I::text', p_ordem2);
                ELSE
                    anc_t := sync_export._first_table(ARRAY['apagar_nota_compra']);
                    IF anc_t IS NOT NULL THEN
                        anc_apagar := sync_export._pick(anc_t, ARRAY['apagar','cd_apagar','codigo_apagar']);
                        anc_nota   := sync_export._pick(anc_t, ARRAY['nota','cabecalho_nota_compra','nota_compra']);
                        IF anc_apagar IS NOT NULL AND anc_nota IS NOT NULL THEN
                            cnc_t := sync_export._first_table(ARRAY['cabecalho_nota_compra']);
                            IF cnc_t IS NOT NULL THEN
                                cnc_cod  := sync_export._pick(cnc_t, ARRAY['codigo','id']);
                                cnc_nota := sync_export._pick(cnc_t, ARRAY['nota','numero']);
                                IF cnc_cod IS NOT NULL AND cnc_nota IS NOT NULL THEN
                                    compra_expr := format(
                                        '(SELECT NULLIF(cnc.%I::text, '''') FROM public.%I anc LEFT JOIN public.%I cnc ON cnc.%I = anc.%I WHERE anc.%I = p.%I ORDER BY anc.%I DESC NULLS LAST LIMIT 1)',
                                        cnc_nota, anc_t, cnc_t, cnc_cod, anc_nota, anc_apagar, p_code2, anc_nota);
                                END IF;
                            END IF;
                        END IF;
                    END IF;
                    IF compra_expr IS NULL AND p_doc2 IS NOT NULL THEN
                        compra_expr := format('NULLIF(split_part(p.%I::text, ''/'', 1), '''')', p_doc2);
                    END IF;
                END IF;

                -- quitadas: valor pago / data de pagamento / status derivado quando
                -- "apagar" nao tem essas colunas direto (fica em "apagar_quitadas").
                q_t := sync_export._first_table(ARRAY['apagar_quitadas','parcelas_pagar_quitadas','contas_pagar_quitadas','titulos_pagar_quitados','pagar_quitadas']);
                q_join := ''; q_pago_expr := 'NULL'; q_datapg_expr := 'NULL'; q_status_synth := NULL;
                IF q_t IS NOT NULL THEN
                    q_parcela := sync_export._pick(q_t, ARRAY['parcela','codigo_parcela','id_parcela','codigo_id']);
                    IF q_parcela IS NOT NULL THEN
                        q_join := format(' LEFT JOIN public.%I pq ON CAST(pq.%I AS TEXT) = CAST(p.%I AS TEXT)', q_t, q_parcela, p_code2);
                        q_valor := sync_export._pick(q_t, ARRAY['valor_pago','vlr_pago','valor','valor_pagamento']);
                        q_data  := sync_export._pick(q_t, ARRAY['data_pagamento','data_pgto','quitacao','data_quitacao','dt_pagamento','dt_quitacao']);
                        IF q_valor IS NOT NULL THEN q_pago_expr := format('pq.%I', q_valor); END IF;
                        IF q_data  IS NOT NULL THEN q_datapg_expr := format('pq.%I', q_data); END IF;
                        q_status_synth := format('CASE WHEN pq.%I IS NULL THEN ''ABERTO'' ELSE ''PAGO'' END', q_parcela);
                    END IF;
                END IF;

                pairs := format('''titulo_externo_id'', (''pag-'' || p.%I)::text, ''natureza'', ''pagar''', p_code2);
                IF compra_expr IS NOT NULL THEN pairs := pairs || format(', ''compra_externa_id'', %s', compra_expr); END IF;
                IF p_doc2   IS NOT NULL THEN pairs := pairs || format(', ''documento'', p.%I::text', p_doc2); END IF;
                IF p_forn   IS NOT NULL THEN pairs := pairs || format(', ''fornecedor_codigo'', p.%I::text', p_forn); END IF;
                pairs := pairs || format(', ''fornecedor_nome'', %s', cli_nome_expr);
                pairs := pairs || format(', ''valor_base'', p.%I', p_valor2);
                pairs := pairs || format(', ''valor_pago'', COALESCE(%s, %s, 0)',
                    CASE WHEN p_pago2 IS NOT NULL THEN format('p.%I', p_pago2) ELSE 'NULL' END, q_pago_expr);
                pairs := pairs || format(', ''vencimento'', p.%I', p_venc2);
                pairs := pairs || format(', ''data_pagamento'', COALESCE(%s, %s)',
                    CASE WHEN p_datapg2 IS NOT NULL THEN format('p.%I', p_datapg2) ELSE 'NULL' END, q_datapg_expr);
                IF p_emissao2 IS NOT NULL THEN pairs := pairs || format(', ''emissao'', p.%I', p_emissao2); END IF;
                t_esp     := sync_export._first_table(ARRAY['especies']);
                t_esp_pag := sync_export._first_table(ARRAY['apagar_especie']);
                t_lct     := sync_export._first_table(ARRAY['lctbancarios']);
                t_cta     := sync_export._first_table(ARRAY['ctabancarias']);
                IF t_esp_pag IS NOT NULL THEN
                    esp_expr := format('(SELECT ae.especie FROM public.%I ae WHERE %s ORDER BY ae.valor DESC NULLS LAST, ae.codigo LIMIT 1)', t_esp_pag,
                        sync_export._igual('ae', t_esp_pag, 'parcela', 'p', p_t2, p_code2));
                    pairs := pairs || format(', ''especie_pagamento'', %s::text', esp_expr);
                    IF t_esp IS NOT NULL THEN
                        pairs := pairs || format(', ''especie_descricao'', (SELECT es.descricao::text FROM public.%I es WHERE es.codigo = %s)', t_esp, esp_expr);
                    END IF;
                END IF;
                -- conta da baixa a pagar: lancamento bancario origem=4 (item_origem = titulo)
                conta_join := '';
                IF t_lct IS NOT NULL AND sync_export._pick(t_lct, ARRAY['item_origem']) IS NOT NULL THEN
                    conta_join := format(' LEFT JOIN (SELECT DISTINCT ON (CAST(l.item_origem AS TEXT)) CAST(l.item_origem AS TEXT) AS _chave, l.ctabancaria FROM public.%I l'
                        || ' WHERE l.origem = 4 AND l.item_origem IS NOT NULL ORDER BY CAST(l.item_origem AS TEXT), l.codigo DESC) lb ON lb._chave = CAST(p.%I AS TEXT)', t_lct, p_code2);
                    conta_expr := 'lb.ctabancaria::text';
                    pairs := pairs || format(', ''conta_bancaria'', %s', conta_expr);
                    IF t_cta IS NOT NULL THEN
                        pairs := pairs || format(', ''conta_bancaria_nome'', (SELECT ct.nome::text FROM public.%I ct WHERE ct.conta::text = %s)', t_cta, conta_expr);
                    END IF;
                END IF;
                -- cancelamento do titulo a pagar (apagar_canceladas), como no receber
                pc_join := ''; pc_parc := NULL; pc_ts := NULL; pc_compl := NULL;
                pc_t := sync_export._first_table(ARRAY['apagar_canceladas','contas_pagar_canceladas','parcelas_pagar_canceladas','titulos_pagar_cancelados']);
                IF pc_t IS NOT NULL THEN
                    pc_parc := sync_export._pick(pc_t, ARRAY['parcela','apagar','codigo_parcela','id_parcela']);
                    IF pc_parc IS NOT NULL THEN
                        pc_data  := sync_export._pick(pc_t, ARRAY['data','data_cancelamento']);
                        pc_hora  := sync_export._pick(pc_t, ARRAY['hora','hora_cancelamento']);
                        pc_compl := sync_export._pick(pc_t, ARRAY['complemento','observacao','motivo_descricao']);
                        pc_join := sync_export._join_uma_por_chave('pc', pc_t, pc_parc, format('p.%I', p_code2), pc_data);
                        IF pc_data IS NOT NULL THEN
                            pc_ts := sync_export._venda_ts_expr('pc', pc_t, pc_data, pc_hora, 'Etc/GMT+3');
                        END IF;
                    END IF;
                END IF;
                st_expr := NULL;
                IF p_status2  IS NOT NULL THEN
                    st_expr := format('p.%I::text', p_status2);
                ELSIF q_status_synth IS NOT NULL THEN
                    st_expr := q_status_synth;
                END IF;
                IF pc_join <> '' THEN
                    st_expr := format('CASE WHEN pc.%I IS NOT NULL THEN ''CANCELADO'' ELSE %s END', pc_parc, COALESCE(st_expr, 'NULL'));
                    IF pc_compl IS NOT NULL THEN
                        pairs := pairs || format(', ''motivo_cancelamento'', pc.%I::text', pc_compl);
                    END IF;
                END IF;
                IF st_expr IS NOT NULL THEN pairs := pairs || format(', ''status'', %s', st_expr); END IF;

                pg_dt_expr := format('COALESCE(%s, %s)',
                    CASE WHEN p_datapg2 IS NOT NULL THEN sync_export._occurred_expr('p', p_t2, p_datapg2, 'Etc/GMT+3') ELSE 'NULL' END,
                    CASE WHEN q_datapg_expr <> 'NULL' THEN sync_export._occurred_expr('pq', q_t, q_data, 'Etc/GMT+3') ELSE 'NULL' END);
                -- Momento em que o titulo e a baixa foram gravados no Arpa (ver o
                -- receber acima). A emissao e a data de pagamento sao retroativas
                -- com frequencia: em Anapolis metade das contas a pagar e lancada
                -- mais de 2 dias depois da emissao (a nota de compra chega depois).
                grav_expr := 'NULL';
                p_lanc2 := sync_export._pick(p_t2, ARRAY['data_lancamento','data_cadastro','datacadastro','data_criacao']);
                IF p_lanc2 IS NOT NULL THEN
                    p_lanc_h2 := sync_export._pick(p_t2, ARRAY['hora_lancamento','hora_cadastro','hora']);
                    grav_expr := sync_export._venda_ts_expr('p', p_t2, p_lanc2, p_lanc_h2, 'Etc/GMT+3');
                END IF;
                IF q_join <> '' THEN
                    q_grav := sync_export._pick(q_t, ARRAY['data_lancamento','data_cadastro','data']);
                    IF q_grav IS NOT NULL AND q_grav IS DISTINCT FROM q_data THEN
                        q_grav_h := sync_export._pick(q_t, ARRAY['hora_lancamento','hora_cadastro','hora']);
                        grav_expr := format('GREATEST(%s, %s)', grav_expr, sync_export._venda_ts_expr('pq', q_t, q_grav, q_grav_h, 'Etc/GMT+3'));
                    END IF;
                END IF;
                IF pc_ts IS NOT NULL THEN grav_expr := format('GREATEST(%s, %s)', grav_expr, pc_ts); END IF;
                occ_expr := format('COALESCE(GREATEST(sync_export._nao_futuro(%s), sync_export._nao_futuro(%s), sync_export._nao_futuro(%s)), %s)',
                    CASE WHEN p_emissao2 IS NOT NULL THEN sync_export._occurred_expr('p', p_t2, p_emissao2, 'Etc/GMT+3') ELSE 'NULL' END,
                    pg_dt_expr, grav_expr, fixed);

                fin_pagar_sql := ' UNION ALL SELECT '
                    || format('(''pag-'' || p.%I)::text', p_code2) || ' AS entity_key, '
                    || occ_expr || ' AS occurred_at_utc, '
                    || 'jsonb_build_object(' || pairs || ')::text AS payload_json, '
                    || format('(''arpa-financeiro-pag-'' || p.%I)::text', p_code2) || ' AS trace_id '
                    || format('FROM public.%I p', p_t2) || cli_join || q_join || pc_join || conta_join
                    || format(' WHERE p.%I IS NOT NULL', p_code2);
                pagar_ok := true;
            END IF;
        END IF;
      END IF;
    EXCEPTION WHEN OTHERS THEN
        RAISE NOTICE 'sync_export.financeiro (pagar, fallback) pulado (%).', SQLERRM;
        fin_pagar_sql := '';
        pagar_ok := false;
    END;

    BEGIN
      IF receber_ok THEN
        EXECUTE 'CREATE OR REPLACE VIEW sync_export.financeiro AS ' || fin_receber_sql || fin_pagar_sql;
        RAISE NOTICE 'sync_export.financeiro criada% (fallback dinamico).',
            CASE WHEN pagar_ok THEN ' (receber + pagar)' ELSE ' (receber)' END;
      END IF;
    EXCEPTION WHEN OTHERS THEN
      IF receber_ok THEN
        BEGIN
            EXECUTE 'CREATE OR REPLACE VIEW sync_export.financeiro AS ' || fin_receber_sql;
            RAISE NOTICE 'sync_export.financeiro criada (fallback dinamico, receber; pagar pulado: %).', SQLERRM;
        EXCEPTION WHEN OTHERS THEN
            RAISE NOTICE 'sync_export.financeiro (fallback dinamico) pulada (%).', SQLERRM;
        END;
      END IF;
    END;
END;
$vf$;

-- =================== COBRANCA / PLANO HISTORICO (best-effort) ===================
-- entity_type=cobranca (contrato Sync 2.10.0) e plano_historico (2.11.0). Payload
-- em chaves cruas; o ERP normaliza (infere banco, limpa digitos, monta cedente /
-- recalcula codigo_erp). So criadas se as tabelas padrao existirem.
DO $cob$
DECLARE
    -- tabela unica criou a view nesta execucao? (ver vendas_padrao_ok mais acima)
    cob_simples_ok boolean := false;
    v_tz  text := 'Etc/GMT+3';
    fixed text := 'TIMESTAMPTZ ''2000-01-01 00:00:00+00''';
    t text; pairs text; sql text;
    c_ext text; c_nome text; c_bcod text; c_bnome text; c_ag text; c_agdv text;
    c_cta text; c_ctadv text; c_cart text; c_varc text; c_conv text; c_benef text;
    c_posto text; c_coop text; c_sigla text; c_instr text;
    c_cednome text; c_ceddoc text; c_cedmail text; c_cedtel text; c_cedcid text; c_ceduf text;
    c_ativo text; c_padr text; c_upd text;
    p_code text; p_ana text; p_desc text; p_ta text; p_es text; p_padr text;
    p_calc text; p_tipo text; p_oper text; p_ativo text;

    -- cobranca via join (fallback quando nao ha uma tabela unica denormalizada -
    -- schema em ctabancarias + bancos + convenio_bancos, mesmo modelo ja lido
    -- direto pelo ERP em cobranca/services/arpa.py::_consultar_contas_cobranca_arpa_join)
    j_cd_join text; j_cd_conv_expr text; j_cd_benef_expr text;
    j_cbd_join text; j_instr_expr text;
BEGIN
    BEGIN
        IF current_setting('TimeZone') IS NOT NULL
           AND position('/' in current_setting('TimeZone')) = 0
           AND upper(current_setting('TimeZone')) NOT IN ('GMT','UTC','UCT','ZULU','GREENWICH','LOCALTIME','FACTORY') THEN
            v_tz := current_setting('TimeZone');
        END IF;
    EXCEPTION WHEN OTHERS THEN v_tz := 'Etc/GMT+3';
    END;

  BEGIN
    t := sync_export._first_table(ARRAY['ctabancarias','contas_bancarias','conta_bancaria','contabancaria',
        'contas_cobranca','conta_cobranca','cadastro_bancos','bancos_conta','contasbancarias']);
    IF t IS NULL THEN
        RAISE NOTICE 'sync_export.cobranca pulada (tabela de contas bancarias nao encontrada).';
    ELSE
        c_ext    := sync_export._pick(t, ARRAY['id','codigo','cod_conta','conta_id','id_conta','registro_id']);
        c_nome   := sync_export._pick(t, ARRAY['nome_exibicao','descricao','nome','conta_nome','descricao_conta','apelido']);
        c_bcod   := sync_export._pick(t, ARRAY['banco_codigo','codigo_banco','cod_banco','banco_numero','banco']);
        c_bnome  := sync_export._pick(t, ARRAY['banco_nome','nome_banco','descricao_banco']);
        c_ag     := sync_export._pick(t, ARRAY['agencia','ag','codigo_agencia','agencia_numero']);
        c_agdv   := sync_export._pick(t, ARRAY['agencia_digito','digito_agencia','dv_agencia','agencia_dv']);
        c_cta    := sync_export._pick(t, ARRAY['conta','numero_conta','num_conta','conta_numero']);
        c_ctadv  := sync_export._pick(t, ARRAY['conta_digito','digito_conta','dv_conta','conta_dv']);
        c_cart   := sync_export._pick(t, ARRAY['carteira','codigo_carteira','cod_carteira']);
        c_varc   := sync_export._pick(t, ARRAY['variacao_carteira','variacao','carteira_variacao']);
        c_conv   := sync_export._pick(t, ARRAY['convenio','codigo_convenio','cod_convenio']);
        c_benef  := sync_export._pick(t, ARRAY['codigo_beneficiario','cod_beneficiario','codigo_transmissao','beneficiario_codigo']);
        c_posto  := sync_export._pick(t, ARRAY['posto','codigo_posto']);
        c_coop   := sync_export._pick(t, ARRAY['cooperativa','codigo_cooperativa']);
        c_sigla  := sync_export._pick(t, ARRAY['sigla','apelido_banco','nome_curto']);
        c_instr  := sync_export._pick(t, ARRAY['instrucao_padrao','instrucao_boleto','instrucoes','mensagem_boleto']);
        c_cednome:= sync_export._pick(t, ARRAY['cedente_nome','nome_cedente','cedente','beneficiario','razao_social']);
        c_ceddoc := sync_export._pick(t, ARRAY['cedente_documento','documento_cedente','cnpj','cnpj_cpf','cpf_cnpj','documento']);
        c_cedmail:= sync_export._pick(t, ARRAY['cedente_email','email_cedente','email']);
        c_cedtel := sync_export._pick(t, ARRAY['cedente_telefone','telefone_cedente','telefone','fone']);
        c_cedcid := sync_export._pick(t, ARRAY['cedente_cidade','cidade_cedente','cidade']);
        c_ceduf  := sync_export._pick(t, ARRAY['cedente_uf','uf_cedente','uf','estado']);
        c_ativo  := sync_export._pick(t, ARRAY['ativo','habilitado','status','enabled']);
        c_padr   := sync_export._pick(t, ARRAY['padrao','default','is_default','principal']);
        c_upd    := sync_export._pick(t, ARRAY['updated_at_utc','atualizado_em','updated_at','data_alteracao']);

        IF c_ext IS NULL OR c_ag IS NULL OR c_cta IS NULL OR (c_bcod IS NULL AND c_bnome IS NULL) THEN
            RAISE NOTICE 'sync_export.cobranca pulada (tabela % sem id/agencia/conta/banco).', t;
        ELSE
            pairs := format('''externo_id'', b.%I, ''agencia'', b.%I, ''conta'', b.%I', c_ext, c_ag, c_cta);
            IF c_nome    IS NOT NULL THEN pairs := pairs || format(', ''nome_exibicao'', b.%I', c_nome); END IF;
            IF c_bcod    IS NOT NULL THEN pairs := pairs || format(', ''banco_codigo'', b.%I', c_bcod); END IF;
            IF c_bnome   IS NOT NULL THEN pairs := pairs || format(', ''banco_nome'', b.%I', c_bnome); END IF;
            IF c_agdv    IS NOT NULL THEN pairs := pairs || format(', ''agencia_digito'', b.%I', c_agdv); END IF;
            IF c_ctadv   IS NOT NULL THEN pairs := pairs || format(', ''conta_digito'', b.%I', c_ctadv); END IF;
            IF c_cart    IS NOT NULL THEN pairs := pairs || format(', ''carteira'', b.%I', c_cart); END IF;
            IF c_varc    IS NOT NULL THEN pairs := pairs || format(', ''variacao_carteira'', b.%I', c_varc); END IF;
            IF c_conv    IS NOT NULL THEN pairs := pairs || format(', ''convenio'', b.%I', c_conv); END IF;
            IF c_benef   IS NOT NULL THEN pairs := pairs || format(', ''codigo_beneficiario'', b.%I', c_benef); END IF;
            IF c_posto   IS NOT NULL THEN pairs := pairs || format(', ''posto'', b.%I', c_posto); END IF;
            IF c_coop    IS NOT NULL THEN pairs := pairs || format(', ''cooperativa'', b.%I', c_coop); END IF;
            IF c_sigla   IS NOT NULL THEN pairs := pairs || format(', ''sigla'', b.%I', c_sigla); END IF;
            IF c_instr   IS NOT NULL THEN pairs := pairs || format(', ''instrucao_padrao'', b.%I', c_instr); END IF;
            IF c_cednome IS NOT NULL THEN pairs := pairs || format(', ''cedente_nome'', b.%I', c_cednome); END IF;
            IF c_ceddoc  IS NOT NULL THEN pairs := pairs || format(', ''cedente_documento'', b.%I', c_ceddoc); END IF;
            IF c_cedmail IS NOT NULL THEN pairs := pairs || format(', ''cedente_email'', b.%I', c_cedmail); END IF;
            IF c_cedtel  IS NOT NULL THEN pairs := pairs || format(', ''cedente_telefone'', b.%I', c_cedtel); END IF;
            IF c_cedcid  IS NOT NULL THEN pairs := pairs || format(', ''cedente_cidade'', b.%I', c_cedcid); END IF;
            IF c_ceduf   IS NOT NULL THEN pairs := pairs || format(', ''cedente_uf'', b.%I', c_ceduf); END IF;
            IF c_ativo   IS NOT NULL THEN pairs := pairs || format(', ''ativo_raw'', b.%I', c_ativo); END IF;
            IF c_padr    IS NOT NULL THEN pairs := pairs || format(', ''padrao_raw'', b.%I', c_padr); END IF;

            sql := 'CREATE OR REPLACE VIEW sync_export.cobranca AS SELECT '
                || format('b.%I::text', c_ext) || ' AS entity_key, '
                || COALESCE(CASE WHEN c_upd IS NOT NULL
                       THEN 'COALESCE(' || sync_export._occurred_expr('b', t, c_upd, v_tz) || ', ' || fixed || ')' END, fixed)
                || ' AS occurred_at_utc, jsonb_build_object(' || pairs || ')::text AS payload_json, '
                || format('(''arpa-cobranca-'' || b.%I)::text', c_ext) || ' AS trace_id '
                || format('FROM public.%I b WHERE b.%I IS NOT NULL', t, c_ext);
            EXECUTE sql;
            RAISE NOTICE 'sync_export.cobranca criada (tabela %).', t;
            cob_simples_ok := true;
        END IF;
    END IF;
  EXCEPTION WHEN OTHERS THEN
    RAISE NOTICE 'sync_export.cobranca pulada (%).', SQLERRM;
  END;

  -- Fallback: alguns Arpa guardam a conta bancaria de cobranca normalizada em
  -- 3 tabelas (ctabancarias = conta+banco(FK); bancos = agencia/num_banco/dv;
  -- convenio_bancos = carteira/convenio/cedente por conta) em vez de uma unica
  -- tabela com todos os campos - o bloco acima so tenta tabela unica e pula.
  -- So roda se o bloco de tabela unica nao criou a view nesta execucao.
  BEGIN
    IF NOT cob_simples_ok
       AND to_regclass('public.ctabancarias') IS NOT NULL
       AND to_regclass('public.bancos') IS NOT NULL
       AND to_regclass('public.convenio_bancos') IS NOT NULL THEN

        IF to_regclass('public.convenio_dados') IS NOT NULL THEN
            j_cd_join := ' LEFT JOIN public.convenio_dados cd ON CAST(cd.convenio AS TEXT) = CAST(cb.codigo AS TEXT)';
            j_cd_conv_expr := 'COALESCE(NULLIF(TRIM(CAST(cd.numero_convenio AS TEXT)), ''''), NULLIF(TRIM(CAST(cd.convenio AS TEXT)), ''''), NULLIF(TRIM(CAST(cb.convenio AS TEXT)), ''''))';
            j_cd_benef_expr := 'COALESCE(NULLIF(TRIM(CAST(cd.codigo_beneficiario AS TEXT)), ''''), NULLIF(TRIM(CAST(cb.cedente AS TEXT)), ''''))';
        ELSE
            j_cd_join := '';
            j_cd_conv_expr := 'NULLIF(TRIM(CAST(cb.convenio AS TEXT)), '''')';
            j_cd_benef_expr := 'NULLIF(TRIM(CAST(cb.cedente AS TEXT)), '''')';
        END IF;

        IF to_regclass('public.conf_boletos_dll') IS NOT NULL THEN
            j_cbd_join := ' LEFT JOIN public.conf_boletos_dll cbd ON CAST(cbd.convenio AS TEXT) = CAST(cb.codigo AS TEXT)';
            j_instr_expr := 'COALESCE(NULLIF(TRIM(CAST(cb.localpgto AS TEXT)), ''''), NULLIF(TRIM(CAST(ct.localpgto AS TEXT)), ''''), NULLIF(TRIM(CAST(cbd.observacao AS TEXT)), ''''))';
        ELSE
            j_cbd_join := '';
            j_instr_expr := 'COALESCE(NULLIF(TRIM(CAST(cb.localpgto AS TEXT)), ''''), NULLIF(TRIM(CAST(ct.localpgto AS TEXT)), ''''))';
        END IF;

        sql := 'CREATE OR REPLACE VIEW sync_export.cobranca AS SELECT '
            || 'CAST(cb.codigo AS TEXT) AS entity_key, '
            || fixed || ' AS occurred_at_utc, jsonb_build_object('
            || '''externo_id'', CAST(cb.codigo AS TEXT), '
            || '''nome_exibicao'', COALESCE(NULLIF(TRIM(CAST(ct.nome AS TEXT)), ''''), NULLIF(TRIM(CAST(b.nome AS TEXT)), ''''), ''Conta Arpa''), '
            || '''banco_nome'', CAST(b.nome AS TEXT), '
            || '''banco_codigo'', CAST(b.num_banco AS TEXT), '
            || '''agencia'', COALESCE(NULLIF(TRIM(CAST(cb.numero_agencia AS TEXT)), ''''), NULLIF(TRIM(CAST(b.agencia AS TEXT)), '''')), '
            || '''agencia_digito'', NULLIF(TRIM(CAST(b.dv_agencia AS TEXT)), ''''), '
            || '''conta'', CAST(ct.conta AS TEXT), '
            || '''conta_digito'', COALESCE(NULLIF(TRIM(CAST(cb.dvcedente AS TEXT)), ''''), NULLIF(TRIM(split_part(CAST(ct.conta AS TEXT), ''-'', 2)), '''')), '
            || '''carteira'', CAST(cb.carteira AS TEXT), '
            || '''variacao_carteira'', CAST(cb.variacao AS TEXT), '
            || '''convenio'', ' || j_cd_conv_expr || ', '
            || '''codigo_beneficiario'', ' || j_cd_benef_expr || ', '
            || '''posto'', CAST(b.posto AS TEXT), '
            || '''sigla'', CAST(cb.carteira_sigla AS TEXT), '
            || '''instrucao_padrao'', ' || j_instr_expr || ', '
            || '''cedente_nome'', COALESCE(NULLIF(TRIM(CAST(ct.nome AS TEXT)), ''''), NULLIF(TRIM(CAST(cb.cedente AS TEXT)), '''')), '
            || '''ativo_raw'', CAST(COALESCE(cb.ativo, ct.ativo, FALSE) AS TEXT)'
            || ')::text AS payload_json, '
            || '(''arpa-cobranca-'' || CAST(cb.codigo AS TEXT))::text AS trace_id '
            || 'FROM public.convenio_bancos cb '
            || 'LEFT JOIN public.ctabancarias ct ON CAST(ct.conta AS TEXT) = CAST(cb.conta AS TEXT) '
            || 'LEFT JOIN public.bancos b ON CAST(b.numero AS TEXT) = CAST(ct.banco AS TEXT)'
            || j_cd_join || j_cbd_join
            || ' WHERE ct.conta IS NOT NULL AND cb.codigo IS NOT NULL';
        EXECUTE sql;
        RAISE NOTICE 'sync_export.cobranca criada (join ctabancarias+bancos+convenio_bancos).';
    END IF;
  EXCEPTION WHEN OTHERS THEN
    RAISE NOTICE 'sync_export.cobranca (join) pulada (%).', SQLERRM;
  END;

  BEGIN
    t := sync_export._first_table(ARRAY['plano_historicos','plano_historico','planohistoricos','planohistorico',
        'historicos','historico','historicos_financeiro','historico_financeiro']);
    IF t IS NULL THEN
        RAISE NOTICE 'sync_export.plano_historico pulada (tabela de historicos nao encontrada).';
    ELSE
        p_code  := sync_export._pick(t, ARRAY['codigo','cod_historico','id','historico']);
        p_desc  := sync_export._pick(t, ARRAY['descricao','nome','historico_descricao','descricao_historico']);
        p_ana   := sync_export._pick(t, ARRAY['analitico','nivel','conta_analitica','contabil','mascara','plano']);
        p_ta    := sync_export._pick(t, ARRAY['tipo_ta','t_a','ta','tipo_analitico','tipoa','ta_tipo']);
        p_es    := sync_export._pick(t, ARRAY['es','e_s','entrada_saida','tipo_es']);
        p_padr  := sync_export._pick(t, ARRAY['padrao','default','is_default']);
        p_calc  := sync_export._pick(t, ARRAY['calc_c_oper','calc_coper','calculo_c_oper','calcoper','calcula']);
        p_tipo  := sync_export._pick(t, ARRAY['tipo_lancamento','tipo_operacao','tipooperacao']);
        p_oper  := sync_export._pick(t, ARRAY['ope','oper','operador','operacao_aux']);
        p_ativo := sync_export._pick(t, ARRAY['ativo','habilitado','status']);

        IF p_code IS NULL OR p_desc IS NULL THEN
            RAISE NOTICE 'sync_export.plano_historico pulada (tabela % sem codigo/descricao).', t;
        ELSE
            pairs := format('''codigo'', h.%I::text, ''descricao'', h.%I', p_code, p_desc);
            IF p_ana   IS NOT NULL THEN pairs := pairs || format(', ''analitico'', h.%I::text', p_ana); END IF;
            IF p_ta    IS NOT NULL THEN pairs := pairs || format(', ''tipo_ta'', h.%I::text', p_ta); END IF;
            IF p_es    IS NOT NULL THEN pairs := pairs || format(', ''natureza_es'', h.%I::text', p_es); END IF;
            IF p_padr  IS NOT NULL THEN pairs := pairs || format(', ''padrao'', h.%I::text', p_padr); END IF;
            IF p_calc  IS NOT NULL THEN pairs := pairs || format(', ''calc_c_oper'', h.%I::text', p_calc); END IF;
            IF p_tipo  IS NOT NULL THEN pairs := pairs || format(', ''tipo'', h.%I::text', p_tipo); END IF;
            IF p_oper  IS NOT NULL THEN pairs := pairs || format(', ''operacao'', h.%I::text', p_oper); END IF;
            IF p_ativo IS NOT NULL THEN pairs := pairs || format(', ''ativo'', h.%I::text', p_ativo); END IF;

            sql := 'CREATE OR REPLACE VIEW sync_export.plano_historico AS SELECT '
                || format('h.%I::text', p_code) || ' AS entity_key, '
                || fixed || ' AS occurred_at_utc, jsonb_build_object(' || pairs || ')::text AS payload_json, '
                || format('(''arpa-plano-hist-'' || h.%I)::text', p_code) || ' AS trace_id '
                || format('FROM public.%I h WHERE h.%I IS NOT NULL', t, p_code);
            EXECUTE sql;
            RAISE NOTICE 'sync_export.plano_historico criada (tabela %; occurred_at fixo).', t;
        END IF;
    END IF;
  EXCEPTION WHEN OTHERS THEN
    RAISE NOTICE 'sync_export.plano_historico pulada (%).', SQLERRM;
  END;
END;
$cob$;

-- =================== COMPRAS (best-effort, so fallback dinamico) ===================
-- entity_type=compra. Diferente de vendas/financeiro, nao ha schema padrao
-- fixo conhecido de antemao para compras - so o caminho introspectivo
-- (_first_table + _pick), com lista ampla de candidatos.
--
-- Schema real validado por introspeccao direta (read-only) contra o piloto
-- Anapolis em 2026-09-25, apos a primeira versao desta view ter sido usada em
-- producao e falhar em dois pontos (itens nunca vinculados; TituloPagar nunca
-- correlacionado com a Compra):
--   cabecalho_nota_compra: codigo (PK interna), nota (numero, UNICO - e o
--     mesmo identificador que o ramo pagar de sync_export.financeiro ja usa
--     em compra_externa_id via apagar_nota_compra -> cabecalho_nota_compra.
--     nota, ver acima), fornecedor (FK -> fornecedores.codigo), data,
--     chave_nfe, desconto, data_processamento. SEM frete/seguro/outras_
--     despesas/natureza_operacao nessa tabela (ficam vazios, sem erro).
--   itens_nota_compra: cd_nota (FK -> cabecalho_nota_compra.codigo - o nome
--     sugere "nota" mas referencia a PK interna, nao cabecalho.nota),
--     produto, quantidade, preco_custo (= valor unitario), desconto, ncm,
--     cfop. SEM ean/codigo_produto_fornecedor.
--   fornecedores: tabela dedicada (nao e a mesma de clientes nesse schema),
--     codigo, nome, cnpj.
-- Por isso: cc_pk (codigo, join interno de item/fornecedor) e cc_extkey
-- (nota, exposto como entity_key/codigo_compra_arpa - cai para cc_pk so se a
-- tabela nao tiver coluna de nota) sao propositalmente variaveis separadas
-- abaixo - nunca reunificar as duas, ou volta a quebrar a correlacao com
-- financeiro. Outras instalacoes Arpa podem divergir desse schema; sem itens
-- ou sem CNPJ do fornecedor identificaveis a compra ainda e criada com o que
-- houver - sync_api.domain_processor.apply_compra (ERP) aceita itens=[] e
-- cria um fornecedor com documento provisorio quando falta
-- fornecedor_documento, sem rejeitar o evento.
DO $compras$
DECLARE
    v_tz  text := 'Etc/GMT+3';
    fixed text := 'TIMESTAMPTZ ''2000-01-01 00:00:00+00''';
    t text; it_t text;
    cc_pk text; cc_extkey text; cc_nota text; cc_serie text; cc_emissao text; cc_entrada text;
    cc_forn text; cc_chave text; cc_frete text; cc_seguro text; cc_desc text;
    cc_outras text; cc_natureza text; cc_proc text; cc_proc_h text;
    cc_transportadora text; cc_transportadora_doc text; cc_transportadora_nome text; cc_frete_conta text;
    tr_t text; tr_code text; tr_doc text; tr_name text; tr_join text; tr_doc_expr text; tr_nome_expr text;
    fo_t text; fo_code text; fo_name text; fo_doc text;
    it_ord text; it_prod text; it_desc text; it_qty text; it_unit text; it_disc text;
    it_ean text; it_ncm text; it_cfop text; it_codforn text;
    itens_expr text; forn_join text; forn_doc_expr text; forn_nome_expr text;
    occ_expr text; pairs text; sql text;
BEGIN
    BEGIN
        IF current_setting('TimeZone') IS NOT NULL
           AND position('/' in current_setting('TimeZone')) = 0
           AND upper(current_setting('TimeZone')) NOT IN ('GMT','UTC','UCT','ZULU','GREENWICH','LOCALTIME','FACTORY') THEN
            v_tz := current_setting('TimeZone');
        END IF;
    EXCEPTION WHEN OTHERS THEN v_tz := 'Etc/GMT+3';
    END;

  BEGIN
    t := sync_export._first_table(ARRAY['cabecalho_nota_compra','nota_compra','notascompra',
        'compras','compra','pedidoscompra','pedido_compra']);
    IF t IS NULL THEN
        RAISE NOTICE 'sync_export.compras pulada (tabela de nota de compra nao encontrada).';
    ELSE
        cc_pk       := sync_export._pick(t, ARRAY['codigo','id']);
        -- Chave natural exposta ao ERP (entity_key/codigo_compra_arpa): prefere
        -- "nota" quando existir, para bater com o mesmo identificador que o
        -- ramo pagar de sync_export.financeiro ja usa em compra_externa_id
        -- (cadeia apagar_nota_compra -> cabecalho_nota_compra.nota, ver acima) -
        -- sem isso TituloPagar.compra nunca correlaciona com a Compra
        -- materializada por apply_compra. cc_pk (a PK interna real, usada nos
        -- JOINs de item/fornecedor abaixo) e o fallback quando a tabela nao
        -- tiver uma coluna de numero de nota reconhecivel.
        cc_nota     := sync_export._pick(t, ARRAY['nota','numero','numeronota','numero_nota']);
        cc_extkey   := COALESCE(cc_nota, cc_pk);
        cc_serie    := sync_export._pick(t, ARRAY['serie','serienota']);
        cc_emissao  := sync_export._pick(t, ARRAY['dataemissao','data_emissao','emissao','data']);
        cc_entrada  := sync_export._pick(t, ARRAY['dataentrada','data_entrada','datafechamento','entrada','data_processamento']);
        cc_forn     := sync_export._pick(t, ARRAY['fornecedor','codfornecedor','cod_fornecedor','id_fornecedor']);
        cc_chave    := sync_export._pick(t, ARRAY['chaveacesso','chave_acesso','chavenfe','chave_nfe','chave']);
        cc_frete    := sync_export._pick(t, ARRAY['frete','valorfrete','vlr_frete']);
        cc_seguro   := sync_export._pick(t, ARRAY['seguro','valorseguro','vlr_seguro']);
        cc_desc     := sync_export._pick(t, ARRAY['desconto','valordesconto','desconto_total','vlr_desconto']);
        cc_outras   := sync_export._pick(t, ARRAY['outrasdespesas','outras_despesas','despesasacessorias']);
        cc_natureza := sync_export._pick(t, ARRAY['naturezaoperacao','natureza_operacao','natureza']);
        cc_transportadora := sync_export._pick(t, ARRAY['transportadora','cod_transportadora','codigo_transportadora','id_transportadora']);
        cc_transportadora_doc := sync_export._pick(t, ARRAY['transportadora_documento','transportadora_cnpj','cnpj_transportadora']);
        cc_transportadora_nome := sync_export._pick(t, ARRAY['transportadora_nome','nome_transportadora']);
        cc_frete_conta := sync_export._pick(t, ARRAY['frete_por_conta','freteporconta','tipo_frete','tipofrete']);

        IF cc_pk IS NULL THEN
            RAISE NOTICE 'sync_export.compras pulada (tabela % sem coluna de codigo).', t;
        ELSE
            -- fornecedor: mesma tabela de clientes na maioria dos schemas Arpa
            -- (fornecedor = Cliente com flag) - mesmo join usado no ramo pagar
            -- de sync_export.financeiro acima, aqui tambem tentando o CNPJ
            -- (nunca lido pelo caminho legado de financeiro, mas necessario
            -- para apply_compra resolver o fornecedor com seguranca).
            fo_t := sync_export._first_table(ARRAY['fornecedores','fornecedor','clientes','cliente']);
            forn_join := ''; forn_nome_expr := 'NULL'; forn_doc_expr := 'NULL';
            IF fo_t IS NOT NULL AND cc_forn IS NOT NULL THEN
                fo_code := sync_export._pick(fo_t, ARRAY['codigo','id','fornecedor']);
                fo_name := sync_export._pick(fo_t, ARRAY['nome','razao','razao_social','fantasia']);
                fo_doc  := sync_export._pick(fo_t, ARRAY['cnpj_cpf','cpf_cnpj','cnpj','cpf','documento']);
                IF fo_code IS NOT NULL THEN
                    forn_join := format(' LEFT JOIN public.%I forn ON CAST(forn.%I AS TEXT) = CAST(cc.%I AS TEXT)', fo_t, fo_code, cc_forn);
                    IF fo_name IS NOT NULL THEN forn_nome_expr := format('forn.%I', fo_name); END IF;
                    IF fo_doc  IS NOT NULL THEN forn_doc_expr  := format('forn.%I', fo_doc); END IF;
                END IF;
            END IF;

            tr_join := '';
            tr_doc_expr := CASE WHEN cc_transportadora_doc IS NOT NULL THEN format('cc.%I::text', cc_transportadora_doc) ELSE 'NULL' END;
            tr_nome_expr := CASE WHEN cc_transportadora_nome IS NOT NULL THEN format('cc.%I::text', cc_transportadora_nome) ELSE 'NULL' END;
            tr_t := sync_export._first_table(ARRAY['transportadoras','transportadora']);
            IF tr_t IS NOT NULL AND cc_transportadora IS NOT NULL THEN
                tr_code := sync_export._pick(tr_t, ARRAY['codigo','id']);
                tr_doc := sync_export._pick(tr_t, ARRAY['cnpj_cpf','cpf_cnpj','cnpj','cpf','documento']);
                tr_name := sync_export._pick(tr_t, ARRAY['nome','razao','razao_social','fantasia']);
                IF tr_code IS NOT NULL THEN
                    tr_join := format(' LEFT JOIN public.%I transp ON CAST(transp.%I AS TEXT) = CAST(cc.%I AS TEXT)', tr_t, tr_code, cc_transportadora);
                    IF tr_doc IS NOT NULL AND cc_transportadora_doc IS NULL THEN tr_doc_expr := format('transp.%I::text', tr_doc); END IF;
                    IF tr_name IS NOT NULL AND cc_transportadora_nome IS NULL THEN tr_nome_expr := format('transp.%I::text', tr_name); END IF;
                END IF;
            END IF;

            -- itens: candidatos amplos, ligados por FK a PK interna do
            -- cabecalho (cc_pk). Sem tabela de itens identificavel a compra ainda e
            -- criada com itens=[] (ver comentario do bloco acima).
            it_t := sync_export._first_table(ARRAY['itens_nota_compra','itenspedidocompra','itens_compra',
                'itenscompra','itens_nf_entrada','itensnotacompra']);
            itens_expr := '''[]''::jsonb';
            IF it_t IS NOT NULL THEN
                -- it_ord liga o item de volta ao cabecalho pela PK interna
                -- (cc_pk, NUNCA cc_extkey/nota - "cd_nota" nomeia mas referencia
                -- o codigo interno, confirmado por introspeccao real contra o
                -- piloto Anapolis: itens_nota_compra.cd_nota = cabecalho_nota_
                -- compra.codigo).
                it_ord := sync_export._pick(it_t, ARRAY['nota','codigo_nota','cd_nota','pedido','compra','id_nota']);
                IF it_ord IS NOT NULL THEN
                    it_prod    := sync_export._pick(it_t, ARRAY['produto','cod_produto','id_produto','codigo_produto']);
                    it_desc    := sync_export._pick(it_t, ARRAY['descricao','produto_descricao','descricao_produto']);
                    it_qty     := sync_export._pick(it_t, ARRAY['quantidade','qtd','qtde']);
                    it_unit    := sync_export._pick(it_t, ARRAY['valorunitario','valor_unitario','preco_unitario','unitario','preco','preco_custo']);
                    it_disc    := sync_export._pick(it_t, ARRAY['desconto','valor_desconto','vlr_desconto']);
                    it_ean     := sync_export._pick(it_t, ARRAY['ean','codigobarras','codigo_barras','gtin']);
                    it_ncm     := sync_export._pick(it_t, ARRAY['ncm','codigo_ncm','cod_ncm']);
                    it_cfop    := sync_export._pick(it_t, ARRAY['cfop','codigo_cfop']);
                    it_codforn := sync_export._pick(it_t, ARRAY['codigoprodutofornecedor','codigo_produto_fornecedor','referenciafornecedor']);

                    itens_expr := format(
                        'COALESCE((SELECT jsonb_agg(jsonb_build_object(' ||
                        '''codigo_produto_arpa'', %s, ''produto_descricao'', %s, ''quantidade'', %s, ' ||
                        '''valor_unitario'', %s, ''desconto'', %s, ''ean'', %s, ''ncm'', %s, ''cfop'', %s, ' ||
                        '''codigo_produto_fornecedor'', %s)) FROM public.%I i WHERE CAST(i.%I AS TEXT) = CAST(cc.%I AS TEXT)), ''[]''::jsonb)',
                        CASE WHEN it_prod    IS NOT NULL THEN format('i.%I', it_prod)    ELSE 'NULL' END,
                        CASE WHEN it_desc    IS NOT NULL THEN format('i.%I', it_desc)    ELSE 'NULL' END,
                        CASE WHEN it_qty     IS NOT NULL THEN format('i.%I', it_qty)     ELSE 'NULL' END,
                        CASE WHEN it_unit    IS NOT NULL THEN format('i.%I', it_unit)    ELSE 'NULL' END,
                        CASE WHEN it_disc    IS NOT NULL THEN format('i.%I', it_disc)    ELSE 'NULL' END,
                        CASE WHEN it_ean     IS NOT NULL THEN format('i.%I', it_ean)     ELSE 'NULL' END,
                        CASE WHEN it_ncm     IS NOT NULL THEN format('i.%I', it_ncm)     ELSE 'NULL' END,
                        CASE WHEN it_cfop    IS NOT NULL THEN format('i.%I', it_cfop)    ELSE 'NULL' END,
                        CASE WHEN it_codforn IS NOT NULL THEN format('i.%I', it_codforn) ELSE 'NULL' END,
                        it_t, it_ord, cc_pk);
                END IF;
            END IF;

            pairs := format('''codigo_compra_arpa'', cc.%I::text', cc_extkey);
            IF cc_nota     IS NOT NULL THEN pairs := pairs || format(', ''numero_nf'', cc.%I::text', cc_nota); END IF;
            IF cc_serie    IS NOT NULL THEN pairs := pairs || format(', ''serie_nf'', cc.%I::text', cc_serie); END IF;
            IF cc_emissao  IS NOT NULL THEN pairs := pairs || format(', ''data_emissao'', cc.%I', cc_emissao); END IF;
            IF cc_entrada  IS NOT NULL THEN pairs := pairs || format(', ''data_entrada'', cc.%I', cc_entrada); END IF;
            IF cc_chave    IS NOT NULL THEN pairs := pairs || format(', ''chave_acesso'', cc.%I::text', cc_chave); END IF;
            IF cc_frete    IS NOT NULL THEN pairs := pairs || format(', ''frete'', cc.%I', cc_frete); END IF;
            IF cc_seguro   IS NOT NULL THEN pairs := pairs || format(', ''seguro'', cc.%I', cc_seguro); END IF;
            IF cc_desc     IS NOT NULL THEN pairs := pairs || format(', ''desconto_total'', cc.%I', cc_desc); END IF;
            IF cc_outras   IS NOT NULL THEN pairs := pairs || format(', ''outras_despesas'', cc.%I', cc_outras); END IF;
            IF cc_natureza IS NOT NULL THEN pairs := pairs || format(', ''natureza_operacao'', cc.%I::text', cc_natureza); END IF;
            IF cc_forn     IS NOT NULL THEN pairs := pairs || format(', ''fornecedor_codigo'', cc.%I::text', cc_forn); END IF;
            pairs := pairs || format(', ''transportadora_documento'', %s, ''transportadora_nome'', %s', tr_doc_expr, tr_nome_expr);
            IF cc_frete_conta IS NOT NULL THEN
                pairs := pairs || format(', ''frete_por_conta'', CASE lower(trim(cc.%I::text)) WHEN ''cif'' THEN ''cif'' WHEN ''remetente'' THEN ''cif'' WHEN ''fob'' THEN ''fob'' WHEN ''destinatario'' THEN ''fob'' ELSE NULL END', cc_frete_conta);
            END IF;
            pairs := pairs || format(', ''fornecedor_nome'', %s, ''fornecedor_documento'', %s', forn_nome_expr, forn_doc_expr);
            pairs := pairs || format(', ''itens'', %s', itens_expr);

            -- Emissao da nota ou, se for depois, quando a nota foi lancada no Arpa
            -- (data_processamento + hora). A nota chega dias depois da emissao (em
            -- Anapolis 17 de 20 em 90 dias, mais de 2 dias): so pela emissao a
            -- compra ficava atras da posicao do coletor e nunca era lida.
            cc_proc   := sync_export._pick(t, ARRAY['data_processamento','data_lancamento','data_cadastro','datacadastro']);
            cc_proc_h := sync_export._pick(t, ARRAY['hora_processamento','hora_lancamento','hora_cadastro']);
            occ_expr := format('COALESCE(GREATEST(sync_export._nao_futuro(%s), sync_export._nao_futuro(%s)), %s)',
                CASE WHEN cc_emissao IS NOT NULL THEN sync_export._occurred_expr('cc', t, cc_emissao, v_tz) ELSE 'NULL' END,
                CASE WHEN cc_proc IS NOT NULL THEN sync_export._venda_ts_expr('cc', t, cc_proc, cc_proc_h, v_tz) ELSE 'NULL' END,
                fixed);

            sql := 'CREATE OR REPLACE VIEW sync_export.compras AS SELECT '
                || format('cc.%I::text', cc_extkey) || ' AS entity_key, '
                || occ_expr || ' AS occurred_at_utc, '
                || 'jsonb_build_object(' || pairs || ')::text AS payload_json, '
                || format('(''arpa-compra-'' || cc.%I)::text', cc_extkey) || ' AS trace_id '
                || format('FROM public.%I cc', t) || forn_join || tr_join
                || format(' WHERE cc.%I IS NOT NULL', cc_extkey);
            EXECUTE sql;
            RAISE NOTICE 'sync_export.compras criada (tabela %; chave=%; itens: %).',
                t, cc_extkey, CASE WHEN it_t IS NOT NULL THEN it_t ELSE 'nao encontrado' END;
        END IF;
    END IF;
  EXCEPTION WHEN OTHERS THEN
    RAISE NOTICE 'sync_export.compras pulada (%).', SQLERRM;
  END;
END;
$compras$;

-- ---------------------------------------------------------------------------
-- catalogos (contrato Sync 2.19.0, entity_type=catalogo): cadastro de especies,
-- condicoes de pagamento (vencimentos) e contas bancarias do Arpa. O ERP usa como
-- lista de escolha dos vinculos da Conexao Arpa (Especie/Conta/Condicao).
-- entity_key = '<tipo>:<codigo>'; payload {tipo, codigo, descricao, ativo}.
-- occurred_at_utc = inicio do dia: o cadastro inteiro e reenviado 1x por dia (item
-- novo ou renomeado no Arpa chega em ate 1 dia) sem reenviar a cada ciclo.
-- A conta 'CAIXA' (pseudo) representa a baixa feita no caixa do Arpa (tabela
-- caixa), mesmo valor que sync_export.financeiro manda em conta_bancaria.
-- Estrutura levantada no Arpa de Anapolis (somente leitura, 2026-11-20).
-- ---------------------------------------------------------------------------
DO $catalogos$
DECLARE
    occ    text := 'date_trunc(''day'', now())';
    partes text[] := ARRAY[]::text[];
    t text; c_cod text; c_desc text; c_ativo text; c_doc text;
BEGIN
  BEGIN
    t := sync_export._first_table(ARRAY['especies']);
    IF t IS NOT NULL THEN
        c_cod  := sync_export._pick(t, ARRAY['codigo','id']);
        c_desc := sync_export._pick(t, ARRAY['descricao','nome']);
        IF c_cod IS NOT NULL THEN
            partes := partes || format(
                'SELECT (''especie:'' || x.%1$I)::text AS entity_key, %2$s AS occurred_at_utc, '
                || 'jsonb_build_object(''tipo'', ''especie'', ''codigo'', x.%1$I::text, ''descricao'', %3$s, ''ativo'', true)::text AS payload_json, '
                || '(''arpa-catalogo-especie-'' || x.%1$I)::text AS trace_id FROM public.%4$I x WHERE x.%1$I IS NOT NULL',
                c_cod, occ, CASE WHEN c_desc IS NOT NULL THEN format('x.%I::text', c_desc) ELSE 'NULL' END, t);
        END IF;
    END IF;

    t := sync_export._first_table(ARRAY['vencimentos']);
    IF t IS NOT NULL THEN
        c_cod   := sync_export._pick(t, ARRAY['codigo','id']);
        c_desc  := sync_export._pick(t, ARRAY['descricao','nome']);
        c_ativo := sync_export._pick(t, ARRAY['ativo']);
        IF c_cod IS NOT NULL THEN
            partes := partes || format(
                'SELECT (''condicao:'' || x.%1$I)::text, %2$s, '
                || 'jsonb_build_object(''tipo'', ''condicao'', ''codigo'', x.%1$I::text, ''descricao'', %3$s, ''ativo'', %4$s)::text, '
                || '(''arpa-catalogo-condicao-'' || x.%1$I)::text FROM public.%5$I x WHERE x.%1$I IS NOT NULL',
                c_cod, occ, CASE WHEN c_desc IS NOT NULL THEN format('x.%I::text', c_desc) ELSE 'NULL' END,
                CASE WHEN c_ativo IS NOT NULL THEN format('COALESCE(x.%I, true)', c_ativo) ELSE 'true' END, t);
        END IF;
    END IF;

    t := sync_export._first_table(ARRAY['ctabancarias']);
    IF t IS NOT NULL THEN
        c_cod   := sync_export._pick(t, ARRAY['conta']);
        c_desc  := sync_export._pick(t, ARRAY['nome','descricao']);
        c_ativo := sync_export._pick(t, ARRAY['ativo']);
        IF c_cod IS NOT NULL THEN
            partes := partes || format(
                'SELECT (''conta:'' || x.%1$I)::text, %2$s, '
                || 'jsonb_build_object(''tipo'', ''conta'', ''codigo'', x.%1$I::text, ''descricao'', %3$s, ''ativo'', %4$s)::text, '
                || '(''arpa-catalogo-conta-'' || x.%1$I)::text FROM public.%5$I x WHERE x.%1$I IS NOT NULL',
                c_cod, occ, CASE WHEN c_desc IS NOT NULL THEN format('x.%I::text', c_desc) ELSE 'NULL' END,
                CASE WHEN c_ativo IS NOT NULL THEN format('COALESCE(x.%I, true)', c_ativo) ELSE 'true' END, t);
        END IF;
    END IF;

    -- vendedores: aparecem no quadro "Vinculo de vendedores" da Conexao Arpa no ERP
    -- antes da primeira venda (ERP >= 0.0.169; ERP antigo recusa tipo=vendedor).
    t := sync_export._first_table(ARRAY['vendedores','vendedor','funcionarios','funcionario']);
    IF t IS NOT NULL THEN
        c_cod   := sync_export._pick(t, ARRAY['codigo','id','cod_vendedor','vendedor']);
        c_desc  := sync_export._pick(t, ARRAY['nome','descricao','apelido']);
        -- status/situacao (Anapolis: vendedores.status boolean, true = ativo). A coluna
        -- "ativo" nao e usada: no Arpa legado ela vem invertida (0 = ativo), ver produtos.
        c_ativo := sync_export._pick(t, ARRAY['status','situacao']);
        c_doc   := sync_export._pick(t, ARRAY['cpf_cnpj','cnpj_cpf','cpf','cnpj','documento']);
        IF c_cod IS NOT NULL AND c_desc IS NOT NULL THEN
            partes := partes || format(
                'SELECT (''vendedor:'' || x.%1$I)::text, %2$s, '
                || 'jsonb_build_object(''tipo'', ''vendedor'', ''codigo'', x.%1$I::text, ''descricao'', x.%3$I::text, ''documento'', %4$s, ''ativo'', %5$s)::text, '
                || '(''arpa-catalogo-vendedor-'' || x.%1$I)::text FROM public.%6$I x WHERE x.%1$I IS NOT NULL',
                c_cod, occ, c_desc,
                CASE WHEN c_doc IS NOT NULL THEN format('x.%I::text', c_doc) ELSE 'NULL' END,
                CASE WHEN c_ativo IS NOT NULL THEN format(
                    $x$CASE WHEN upper(cast(x.%1$I AS text)) IN ('I','INATIVO','0','FALSE','F','NAO','N') THEN false ELSE true END$x$,
                    c_ativo) ELSE 'true' END, t);
        END IF;
    END IF;

    IF sync_export._first_table(ARRAY['caixa']) IS NOT NULL
       AND sync_export._pick('caixa', ARRAY['parcela']) IS NOT NULL THEN
        partes := partes || format(
            'SELECT ''conta:CAIXA''::text, %s, '
            || 'jsonb_build_object(''tipo'', ''conta'', ''codigo'', ''CAIXA'', ''descricao'', ''Caixa do Arpa'', ''ativo'', true)::text, '
            || '''arpa-catalogo-conta-CAIXA''::text', occ);
    END IF;

    IF array_length(partes, 1) IS NULL THEN
        RAISE NOTICE 'sync_export.catalogos pulada (nenhuma tabela de especies/vencimentos/ctabancarias/vendedores).';
    ELSE
        EXECUTE 'CREATE OR REPLACE VIEW sync_export.catalogos AS ' || array_to_string(partes, ' UNION ALL ');
        RAISE NOTICE 'sync_export.catalogos criada (% fonte(s)).', array_length(partes, 1);
    END IF;
  EXCEPTION WHEN OTHERS THEN
    RAISE NOTICE 'sync_export.catalogos pulada (%).', SQLERRM;
  END;
END;
$catalogos$;

-- =================== ORDENS DE SERVICO (contrato Sync 2.23.0) ===================
-- entity_type=ordem_servico. OS de assistencia tecnica do Arpa - NAO e o
-- cabecalho_ordem_servico (esse e o pedido/venda, ja vai em sync_export.vendas).
-- Estrutura levantada no Arpa de Anapolis (somente leitura, 2026-11-26):
--   servicos            cabecalho: codigo (n. da OS), cliente, abertura(date) +
--                       hora_abertura, entrega(date) + hora_entrega, status
--                       (A aberta / F faturada / C cancelada), operador
--                       (-> vendedores), responsavel (quem trouxe o equipamento)
--   objetos_servicos    equipamento: codigo, cod_servicos (-> servicos), objeto,
--                       marca, modelo, serie, cor, patrimonio, problema,
--                       constatado, acessorios, tecnico (-> vendedores), situacao
--                       (ORCAMENTO, EM ANDAMENTO, AGUARDANDO PECAS, CONCLUIDO,
--                       FINALIZADO, SEM CONSERTO), hora_recebida, data_entrega +
--                       hora_entrega, data_hora_finalizacao
--   os_servicos         item: codigo, cd_objeto (-> objetos_servicos), cd_produto,
--                       descricao, quantidade, unitario, precocusto, cd_vendedor,
--                       data_hora_lancamento
--   os_servicos_pecas   desconto (tipo_desconto P = %, V = valor), acrescimo,
--                       garantia (texto) por item (cd_item)
--   pos_venda_os        garantia em dias por item (cod_item, ndias)
--   os_transformada     OS -> pedidos de venda (cod_ordem, cod_pedido); a OS
--                       faturada pode ter 2 pedidos (pecas e servicos)
--   os_autorizada       aprovacao do orcamento (os, data)
-- occurred_at_utc = o mais recente entre abertura, entrega, finalizacao dos
-- equipamentos, lancamento de item e aprovacao (datas futuras anuladas). A
-- situacao do equipamento muda sem data no Arpa, entao OS aberta (status A) usa
-- tambem o inicio do dia: e reenviada 1x por dia (como catalogos) e a mudanca de
-- situacao chega em ate 1 dia.
-- Colunas opcionais ausentes viram NULL; sem as tabelas/colunas obrigatorias a
-- view e pulada.
CREATE OR REPLACE FUNCTION sync_export._col_or_null(p_alias text, p_table text, p_col text, p_cast text DEFAULT NULL)
RETURNS text LANGUAGE plpgsql STABLE AS $fn$
BEGIN
    IF p_table IS NULL OR sync_export._coltype(p_table, p_col) IS NULL THEN
        RETURN 'NULL';
    END IF;
    IF p_cast IS NULL THEN
        RETURN format('%s.%I', p_alias, p_col);
    END IF;
    RETURN format('%s.%I::%s', p_alias, p_col, p_cast);
END;
$fn$;

DO $ordens_servico$
DECLARE
    v_tz  text := 'Etc/GMT+3';
    fixed text := 'TIMESTAMPTZ ''2000-01-01 00:00:00+00''';
    t_s text; t_o text; t_i text; t_p text; t_pv text; t_tr text; t_au text; t_cl text; t_vd text;
    cl_code text; cl_name text; cl_doc text; vd_code text; vd_name text;
    falta text;
    abertura_ts text; entrega_ts text; receb_ts text; ent_obj_ts text; aprov_ts text;
    vend_nome text; desc_expr text; acres_expr text; garantia_expr text;
    itens_expr text; equip_expr text; pedidos_expr text; final_expr text; lanc_expr text;
    situacao_expr text; occ_expr text; cli_join text; pairs text; sql text;
BEGIN
    BEGIN
        IF current_setting('TimeZone') IS NOT NULL
           AND position('/' in current_setting('TimeZone')) = 0
           AND upper(current_setting('TimeZone')) NOT IN ('GMT','UTC','UCT','ZULU','GREENWICH','LOCALTIME','FACTORY') THEN
            v_tz := current_setting('TimeZone');
        END IF;
    EXCEPTION WHEN OTHERS THEN v_tz := 'Etc/GMT+3';
    END;

  BEGIN
    t_s := sync_export._first_table(ARRAY['servicos']);
    t_o := sync_export._first_table(ARRAY['objetos_servicos']);
    t_i := sync_export._first_table(ARRAY['os_servicos']);
    IF t_s IS NULL OR t_o IS NULL OR t_i IS NULL THEN
        RAISE NOTICE 'sync_export.ordens_servico pulada (tabelas servicos/objetos_servicos/os_servicos nao encontradas).';
    ELSE
        SELECT string_agg(x.tab || '.' || x.col, ', ') INTO falta
        FROM (VALUES (t_s, 'codigo'), (t_s, 'cliente'), (t_s, 'abertura'), (t_s, 'status'),
                     (t_o, 'codigo'), (t_o, 'cod_servicos'),
                     (t_i, 'codigo'), (t_i, 'cd_objeto'), (t_i, 'cd_produto')) AS x(tab, col)
        WHERE sync_export._coltype(x.tab, x.col) IS NULL;

        IF falta IS NOT NULL THEN
            RAISE NOTICE 'sync_export.ordens_servico pulada (colunas ausentes: %).', falta;
        ELSE
            t_p  := sync_export._first_table(ARRAY['os_servicos_pecas']);
            t_pv := sync_export._first_table(ARRAY['pos_venda_os']);
            t_tr := sync_export._first_table(ARRAY['os_transformada']);
            t_au := sync_export._first_table(ARRAY['os_autorizada']);
            t_cl := sync_export._first_table(ARRAY['clientes','cliente']);
            t_vd := sync_export._first_table(ARRAY['vendedores','vendedor','funcionarios','funcionario']);
            IF t_tr IS NOT NULL AND (sync_export._coltype(t_tr, 'cod_ordem') IS NULL OR sync_export._coltype(t_tr, 'cod_pedido') IS NULL) THEN t_tr := NULL; END IF;
            IF t_au IS NOT NULL AND (sync_export._coltype(t_au, 'os') IS NULL OR sync_export._coltype(t_au, 'data') IS NULL) THEN t_au := NULL; END IF;
            IF t_p  IS NOT NULL AND sync_export._coltype(t_p, 'cd_item') IS NULL THEN t_p := NULL; END IF;
            IF t_pv IS NOT NULL AND (sync_export._coltype(t_pv, 'cod_item') IS NULL OR sync_export._coltype(t_pv, 'ndias') IS NULL) THEN t_pv := NULL; END IF;

            -- nome do vendedor/tecnico pelo codigo (subselect; NULL sem tabela de vendedores)
            vend_nome := 'NULL';
            IF t_vd IS NOT NULL THEN
                vd_code := sync_export._pick(t_vd, ARRAY['codigo','id','cod_vendedor','vendedor']);
                vd_name := sync_export._pick(t_vd, ARRAY['nome','descricao','apelido']);
                IF vd_code IS NOT NULL AND vd_name IS NOT NULL THEN
                    vend_nome := format('(SELECT vd.%I::text FROM public.%I vd WHERE CAST(vd.%I AS TEXT) = CAST(%%s AS TEXT) LIMIT 1)',
                        vd_name, t_vd, vd_code);
                END IF;
            END IF;

            abertura_ts := sync_export._venda_ts_expr('s', t_s, 'abertura',
                CASE WHEN sync_export._coltype(t_s, 'hora_abertura') IS NOT NULL THEN 'hora_abertura' END, v_tz);
            entrega_ts := CASE WHEN sync_export._coltype(t_s, 'entrega') IS NOT NULL THEN
                sync_export._venda_ts_expr('s', t_s, 'entrega',
                    CASE WHEN sync_export._coltype(t_s, 'hora_entrega') IS NOT NULL THEN 'hora_entrega' END, v_tz)
                ELSE 'NULL' END;
            aprov_ts := CASE WHEN t_au IS NOT NULL THEN
                format('(SELECT max(au.data)::timestamp AT TIME ZONE %L FROM public.%I au WHERE au.os = s.codigo)', v_tz, t_au)
                ELSE 'NULL' END;
            final_expr := CASE WHEN sync_export._coltype(t_o, 'data_hora_finalizacao') IS NOT NULL THEN
                format('(SELECT max(ofn.data_hora_finalizacao) AT TIME ZONE %L FROM public.%I ofn WHERE ofn.cod_servicos = s.codigo)', v_tz, t_o)
                ELSE 'NULL' END;
            lanc_expr := CASE WHEN sync_export._coltype(t_i, 'data_hora_lancamento') IS NOT NULL THEN
                format('(SELECT max(il.data_hora_lancamento) AT TIME ZONE %L FROM public.%I il JOIN public.%I ol ON ol.codigo = il.cd_objeto WHERE ol.cod_servicos = s.codigo)', v_tz, t_i, t_o)
                ELSE 'NULL' END;

            -- recebimento do equipamento = data de abertura da OS + hora_recebida
            receb_ts := CASE WHEN sync_export._coltype(t_o, 'hora_recebida') IS NOT NULL THEN
                format('((s.abertura::date + o.hora_recebida::time) AT TIME ZONE %L)', v_tz) ELSE 'NULL' END;
            ent_obj_ts := CASE WHEN sync_export._coltype(t_o, 'data_entrega') IS NOT NULL THEN
                CASE WHEN sync_export._coltype(t_o, 'hora_entrega') IS NOT NULL THEN
                    format('((o.data_entrega::date + COALESCE(NULLIF(o.hora_entrega::time, TIME ''00:00''), TIME ''00:00'')) AT TIME ZONE %L)', v_tz)
                ELSE format('(o.data_entrega::timestamp AT TIME ZONE %L)', v_tz) END
                ELSE 'NULL' END;

            -- desconto em valor (P = percentual do total do item), acrescimo e garantia
            desc_expr := '0'; acres_expr := '0'; garantia_expr := 'NULL';
            IF t_p IS NOT NULL THEN
                IF sync_export._coltype(t_p, 'desconto') IS NOT NULL THEN
                    desc_expr := format(
                        '(SELECT round(COALESCE(CASE WHEN upper(COALESCE(%s, ''V'')) = ''P'' THEN COALESCE(i.unitario, 0) * COALESCE(i.quantidade, 0) * pc.desconto / 100 ELSE pc.desconto END, 0), 2) FROM public.%I pc WHERE pc.cd_item = i.codigo LIMIT 1)',
                        sync_export._col_or_null('pc', t_p, 'tipo_desconto', 'text'), t_p);
                END IF;
                IF sync_export._coltype(t_p, 'acrescimo') IS NOT NULL THEN
                    acres_expr := format('(SELECT pc.acrescimo FROM public.%I pc WHERE pc.cd_item = i.codigo LIMIT 1)', t_p);
                END IF;
                IF sync_export._coltype(t_p, 'garantia') IS NOT NULL THEN
                    garantia_expr := format(
                        $g$(SELECT CASE WHEN upper(pc.garantia) ~ '^\s*[0-9]+\s*MES' THEN substring(pc.garantia from '[0-9]+')::int * 30
                                        WHEN upper(pc.garantia) ~ '^\s*[0-9]+\s*ANO' THEN substring(pc.garantia from '[0-9]+')::int * 365
                                        WHEN upper(pc.garantia) ~ '^\s*[0-9]+\s*DIA' THEN substring(pc.garantia from '[0-9]+')::int END
                            FROM public.%I pc WHERE pc.cd_item = i.codigo LIMIT 1)$g$, t_p);
                END IF;
            END IF;
            IF t_pv IS NOT NULL THEN
                garantia_expr := format('COALESCE((SELECT max(pv.ndias) FROM public.%I pv WHERE pv.cod_item = i.codigo), %s)', t_pv, garantia_expr);
            END IF;

            itens_expr := format(
                'COALESCE((SELECT jsonb_agg(jsonb_build_object('
                || '''codigo'', i.codigo::text, ''codigo_produto_arpa'', i.cd_produto::text, ''descricao'', %s, '
                || '''quantidade'', %s, ''unitario'', %s, ''desconto_valor'', %s, ''acrescimo'', %s, ''custo'', %s, '
                || '''tecnico_codigo'', %s, ''garantia_dias'', %s) ORDER BY i.codigo) '
                || 'FROM public.%I i WHERE i.cd_objeto = o.codigo), ''[]''::jsonb)',
                sync_export._col_or_null('i', t_i, 'descricao', 'text'),
                sync_export._col_or_null('i', t_i, 'quantidade'),
                sync_export._col_or_null('i', t_i, 'unitario'),
                desc_expr, acres_expr,
                sync_export._col_or_null('i', t_i, 'precocusto'),
                sync_export._col_or_null('i', t_i, 'cd_vendedor', 'text'),
                garantia_expr, t_i);

            equip_expr := format(
                'COALESCE((SELECT jsonb_agg(jsonb_build_object('
                || '''codigo'', o.codigo::text, ''objeto'', %s, ''marca'', %s, ''modelo'', %s, ''serie'', %s, ''cor'', %s, '
                || '''patrimonio'', %s, ''problema'', %s, ''constatado'', %s, ''acessorios'', %s, ''situacao'', %s, '
                || '''tecnico_codigo'', %s, ''tecnico_nome'', %s, ''data_recebimento'', %s, ''data_entrega'', %s, '
                || '''itens'', %s) ORDER BY o.codigo) FROM public.%I o WHERE o.cod_servicos = s.codigo), ''[]''::jsonb)',
                sync_export._col_or_null('o', t_o, 'objeto', 'text'),
                sync_export._col_or_null('o', t_o, 'marca', 'text'),
                sync_export._col_or_null('o', t_o, 'modelo', 'text'),
                sync_export._col_or_null('o', t_o, 'serie', 'text'),
                sync_export._col_or_null('o', t_o, 'cor', 'text'),
                sync_export._col_or_null('o', t_o, 'patrimonio', 'text'),
                sync_export._col_or_null('o', t_o, 'problema', 'text'),
                sync_export._col_or_null('o', t_o, 'constatado', 'text'),
                sync_export._col_or_null('o', t_o, 'acessorios', 'text'),
                sync_export._col_or_null('o', t_o, 'situacao', 'text'),
                sync_export._col_or_null('o', t_o, 'tecnico', 'text'),
                CASE WHEN vend_nome <> 'NULL' AND sync_export._coltype(t_o, 'tecnico') IS NOT NULL
                     THEN format(vend_nome, 'o.tecnico') ELSE 'NULL' END,
                receb_ts, ent_obj_ts, itens_expr, t_o);

            situacao_expr := CASE WHEN sync_export._coltype(t_o, 'situacao') IS NOT NULL THEN
                format('(SELECT o1.situacao::text FROM public.%I o1 WHERE o1.cod_servicos = s.codigo ORDER BY o1.codigo LIMIT 1)', t_o)
                ELSE 'NULL' END;
            pedidos_expr := CASE WHEN t_tr IS NOT NULL THEN
                format('COALESCE((SELECT jsonb_agg(tr.cod_pedido::text ORDER BY tr.cod_pedido) FROM public.%I tr WHERE tr.cod_ordem = s.codigo), ''[]''::jsonb)', t_tr)
                ELSE '''[]''::jsonb' END;

            cli_join := ''; cl_name := NULL; cl_doc := NULL;
            IF t_cl IS NOT NULL THEN
                cl_code := sync_export._pick(t_cl, ARRAY['codigo','id','cliente']);
                cl_name := sync_export._pick(t_cl, ARRAY['nome','razao','razao_social','fantasia']);
                cl_doc  := sync_export._pick(t_cl, ARRAY['cnpj_cpf','cpf_cnpj','cnpj','cpf','documento']);
                IF cl_code IS NOT NULL THEN
                    cli_join := format(' LEFT JOIN public.%I cli ON CAST(cli.%I AS TEXT) = CAST(s.cliente AS TEXT)', t_cl, cl_code);
                ELSE
                    cl_name := NULL; cl_doc := NULL;
                END IF;
            END IF;

            pairs := format('''codigo_os_arpa'', s.codigo::text, ''status'', s.status::text, ''situacao'', %s, '
                || '''cliente_documento'', %s, ''cliente_nome'', %s, '
                || '''data_abertura'', %s, ''data_conclusao'', COALESCE(%s, %s), ''data_aprovacao'', %s, '
                || '''operador_codigo'', %s, ''operador_nome'', %s, ''entregue_por'', %s, '
                || '''pedidos'', %s, ''equipamentos'', %s',
                situacao_expr,
                CASE WHEN cl_doc  IS NOT NULL THEN format('cli.%I::text', cl_doc)  ELSE 'NULL' END,
                CASE WHEN cl_name IS NOT NULL THEN format('cli.%I::text', cl_name) ELSE 'NULL' END,
                abertura_ts, final_expr, entrega_ts, aprov_ts,
                sync_export._col_or_null('s', t_s, 'operador', 'text'),
                CASE WHEN vend_nome <> 'NULL' AND sync_export._coltype(t_s, 'operador') IS NOT NULL
                     THEN format(vend_nome, 's.operador') ELSE 'NULL' END,
                sync_export._col_or_null('s', t_s, 'responsavel', 'text'),
                pedidos_expr, equip_expr);

            occ_expr := format(
                'COALESCE(GREATEST(sync_export._nao_futuro(%s), sync_export._nao_futuro(%s), sync_export._nao_futuro(%s), '
                || 'sync_export._nao_futuro(%s), sync_export._nao_futuro(%s), '
                || 'CASE WHEN upper(s.status::text) = ''A'' THEN date_trunc(''day'', now()) END), %s)',
                abertura_ts, entrega_ts, final_expr, lanc_expr, aprov_ts, fixed);

            sql := 'CREATE OR REPLACE VIEW sync_export.ordens_servico AS SELECT '
                || 's.codigo::text AS entity_key, '
                || occ_expr || ' AS occurred_at_utc, '
                || 'jsonb_build_object(' || pairs || ')::text AS payload_json, '
                || '(''arpa-os-'' || s.codigo)::text AS trace_id '
                || format('FROM public.%I s', t_s) || cli_join
                || ' WHERE s.codigo IS NOT NULL';
            EXECUTE sql;
            RAISE NOTICE 'sync_export.ordens_servico criada (vendas: %, aprovacao: %, garantia: %).',
                COALESCE(t_tr, 'sem os_transformada'), COALESCE(t_au, 'sem os_autorizada'),
                COALESCE(t_pv, COALESCE(t_p, 'sem garantia'));
        END IF;
    END IF;
  EXCEPTION WHEN OTHERS THEN
    RAISE NOTICE 'sync_export.ordens_servico pulada (%).', SQLERRM;
  END;
END;
$ordens_servico$;

-- ---------------------------------------------------------------------------
-- Versao deste script (lida pelo SyncAgent: ArpaDdlRunner.EmbeddedViewsVersion).
-- O agente compara com a versao gravada no banco do Arpa e, se a gravada for
-- menor ou nao existir, avisa "Preparar views" e pausa a coleta da conexao (quando
-- o ERP ja e compativel). Subir este numero sempre que uma mudanca no script exigir
-- preparar as views de novo. Precisa ser a ultima instrucao do arquivo.
-- ---------------------------------------------------------------------------
-- Reenvio necessario por versao (lido pelo SyncAgent: ArpaDdlRunner.TiposParaReenviar).
-- Quando uma versao muda o conteudo de linhas ja enviadas, o coletor (que so le adiante)
-- nao as reenvia: marque aqui os tipos que precisam de "Sincronizar tudo" ao passar por
-- ela. O agente agenda esse reenvio sozinho depois de recriar as views.
-- ararasuite:sync_export_reenvio=2026.11.28.1:venda,compra,financeiro
-- ararasuite:sync_export_reenvio=2026.12.03.1:venda,financeiro
-- ararasuite:sync_export_reenvio=2026.12.28.3:venda
--
-- 2026.12.28.3: vendas levam numero_nota, serie_nota e data_emissao_nota (contrato 2.27.0).
--
-- 2026.12.03.1: vendas canceladas deixam de ser excluidas (vao com data_cancelamento);
-- financeiro marca CANCELADO por parcelas_canceladas/apagar_canceladas e traz
-- parcela_numero, duplicata e boleto de parcelas_duplicata (contrato Sync 2.25.0).
COMMENT ON SCHEMA sync_export IS 'ararasuite:sync_export_versao=2026.12.28.3';
