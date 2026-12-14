using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Npgsql;
using NpgsqlTypes;

namespace Bench;

public sealed class PostgresAdapter : IEngineAdapter
{
    public Engine Engine => Engine.Postgres;
    public string ServerVersion { get; private set; } = "";

    private NpgsqlConnection _conn = null!;

    // Statements preparados e reusados. Alocados UMA vez: zero alocacao por lote
    // mantem o GC fora da medicao do Nivel D.
    private NpgsqlCommand? _insertOne;
    private NpgsqlParameter? _insertOneParam;
    private NpgsqlCommand? _insertBatch;
    private NpgsqlParameter[] _batchParams = [];
    private int _batchSize;

    private readonly Dictionary<string, NpgsqlCommand> _queryCmds = new(StringComparer.Ordinal);

    /// Pooling desligado: mantemos UMA conexao fisica aberta pela celula inteira,
    /// entao o pool so adicionaria uma camada de indirecao. E os statements
    /// preparados do Npgsql vivem na conexao -- trocar de conexao fisica no meio
    /// da medicao perderia o Prepare() e o PostgreSQL voltaria a pagar parse +
    /// plan por operacao, exatamente a injustica que o Prepare() existe para
    /// evitar.
    private static string ConnString()
    {
        var b = new NpgsqlConnectionStringBuilder
        {
            Host = Env("PGHOST", "postgres"),
            Port = int.Parse(Env("PGPORT", "5432")),
            Username = Env("BENCH_USER", "bench"),
            Password = Env("BENCH_PASSWORD", "bench"),
            Database = Env("BENCH_DB", "bench"),
            Pooling = false,
            Timeout = 30,
            CommandTimeout = 0,            // sem teto: uma Q10 em L3@500k leva minutos
            MaxAutoPrepare = 0,            // so preparo explicito, que e deterministico
            NoResetOnClose = true,
            ApplicationName = "jsonbench"
        };
        return b.ConnectionString;
    }

    private static string Env(string k, string fallback) =>
        Environment.GetEnvironmentVariable(k) is { Length: > 0 } v ? v : fallback;

    public void Connect()
    {
        _conn = new NpgsqlConnection(ConnString());
        _conn.Open();
        ServerVersion = Scalar<string>("SELECT version()") ?? "";
    }

    // ---- esquema -------------------------------------------------------------

    public void CreateSchema() => Exec("SELECT bench_create_table()");

    public double CreateIndex(string key)
    {
        // WALL-CLOCK, de proposito, e nao o tempo medido no servidor.
        //
        // O bench_create_index() devolve o tempo medido dentro do PostgreSQL, que
        // e mais preciso -- mas o MongoDB nao tem contador equivalente de tempo
        // de construcao de indice, so existe wall-clock. Reportar tempo de
        // servidor num lado e wall-clock no outro seria comparar coisas
        // diferentes. Como um build leva de segundos a minutos, o overhead de
        // cliente e desprezivel e o wall-clock e simetrico.
        var sw = Stopwatch.StartNew();
        double serverSeconds = Scalar<double>("SELECT bench_create_index($1)", key);
        sw.Stop();

        // O tempo do servidor fica como CONFERENCIA: divergencia grande significa
        // que rede ou cliente entrou na conta do build.
        double wall = sw.Elapsed.TotalSeconds;
        if (serverSeconds > 0 && wall > 0 && Math.Abs(wall - serverSeconds) / wall > 0.05)
            Console.Error.WriteLine(
                $"[pg] indice {key}: wall {wall:N2}s vs servidor {serverSeconds:N2}s " +
                "-- a diferenca nao e tempo de engine");

        return wall;
    }

    public IReadOnlyDictionary<string, long> IndexEntryCounts()
    {
        var d = new Dictionary<string, long>(StringComparer.Ordinal);
        using var cmd = new NpgsqlCommand("SELECT index_name, entries FROM bench_index_entries()", _conn);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            // normaliza para as chaves do contrato: docs_tags_gin -> tags
            string name = r.GetString(0);
            d[NormalizeIndexKey(name)] = r.GetInt64(1);
        }
        return d;
    }

    private static string NormalizeIndexKey(string pgName) => pgName switch
    {
        "docs_id_uk" => "id",
        "docs_status_created" => "status_created",
        "docs_city" => "city",
        "docs_tags_gin" => "tags",
        "docs_skus_gin" => "skus",
        _ => pgName
    };

    // ---- cargas --------------------------------------------------------------

    public void PrepareInsert(int batchDocs)
    {
        if (_insertOne is null)
        {
            _insertOne = new NpgsqlCommand("INSERT INTO docs (doc) VALUES ($1)", _conn);
            _insertOneParam = new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Jsonb };
            _insertOne.Parameters.Add(_insertOneParam);
            _insertOne.Prepare();
        }

        if (_batchSize == batchDocs && _insertBatch is not null) return;

        _insertBatch?.Dispose();

        // UM statement carregando o lote inteiro: INSERT ... VALUES ($1),($2),...
        // Esse e o par justo do InsertMany -- e NAO o NpgsqlBatch, que envia um
        // comando por documento em pipeline.
        var sb = new StringBuilder("INSERT INTO docs (doc) VALUES ");
        for (int i = 1; i <= batchDocs; i++)
        {
            if (i > 1) sb.Append(',');
            sb.Append("($").Append(i).Append(')');
        }

        _insertBatch = new NpgsqlCommand(sb.ToString(), _conn);
        _batchParams = new NpgsqlParameter[batchDocs];
        for (int i = 0; i < batchDocs; i++)
        {
            _batchParams[i] = new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Jsonb };
            _insertBatch.Parameters.Add(_batchParams[i]);
        }
        _insertBatch.Prepare();
        _batchSize = batchDocs;
    }

    /// A linha vai como STRING CRUA com NpgsqlDbType.Jsonb: o Npgsql escreve os
    /// bytes como estao e NAO chama o System.Text.Json. Passar um POCO ou um
    /// JsonDocument faria o driver serializar, contaminando a medicao -- e um
    /// erro facil de cometer aqui.
    public void InsertOne(string json)
    {
        _insertOneParam!.Value = json;
        _insertOne!.ExecuteNonQuery();
    }

    /// Em AUTOCOMMIT, de proposito, e isto e uma melhoria sobre o plano.
    ///
    /// O plano previa BEGIN/COMMIT explicitos em volta do lote. Mas um statement
    /// solto em autocommit JA e sua propria transacao, com exatamente UM fsync de
    /// WAL no fim -- mesma durabilidade. O BEGIN e o COMMIT explicitos so
    /// acrescentariam dois round trips por lote, custo de cliente que o
    /// InsertMany do Mongo nao paga. Entao autocommit e ao mesmo tempo mais
    /// simples e mais justo.
    ///
    /// O caminho de medicao nao muda: com ou sem transacao explicita, o
    /// XLogFlush() roda em finish_xact_command(), depois que o hook do
    /// pg_stat_statements parou o cronometro -- e por isso a espera de fsync vem
    /// do pg_stat_io, nao do pg_stat_statements.
    public void InsertBatch(IReadOnlyList<string> batch)
    {
        if (batch.Count != _batchSize) PrepareInsert(batch.Count);

        for (int i = 0; i < batch.Count; i++) _batchParams[i].Value = batch[i];
        _insertBatch!.ExecuteNonQuery();
    }

    /// COPY binario: o caminho real de bulk load do PostgreSQL.
    public void BulkLoad(string jsonlPath)
    {
        using var w = _conn.BeginBinaryImport("COPY docs (doc) FROM STDIN (FORMAT BINARY)");
        foreach (string line in File.ReadLines(jsonlPath))
        {
            if (line.Length == 0) continue;
            w.StartRow();
            w.Write(line, NpgsqlDbType.Jsonb);
        }
        w.Complete();
    }

    public long CountDocs() => Scalar<long>("SELECT count(*) FROM docs");

    /// Estatisticas do planner depois da carga. Sem equivalente no MongoDB, que
    /// nao e planner por custo -- mas o autovacuum faria isto de todo modo, e NAO
    /// analisar handicaparia o PostgreSQL por motivo nao estrutural. A assimetria
    /// esta declarada na matriz de paridade em vez de disfarcada.
    public void Analyze() => Exec("ANALYZE docs");

    // ---- medicao -------------------------------------------------------------

    public void ResetCounters()
    {
        Exec("SELECT pg_stat_statements_reset()");
        Exec("SELECT pg_stat_reset_shared('io')");
        TryExec("SELECT pg_stat_reset_shared('checkpointer')");
        TryExec("SELECT pg_stat_reset_shared('wal')");
    }

    private const string ScopeInsert =
        "(query LIKE 'INSERT INTO docs%' OR query LIKE 'COPY docs%')";

    /// Exclui a propria instrumentacao. O pg_stat_statements registra TODO
    /// statement, inclusive o `pg_stat_statements_reset()` que precede a fase
    /// medida e as funcoes bench_* -- sem filtrar, o tempo de engine da celula
    /// incluiria o custo de medir.
    private const string ScopeQuery = """
        query NOT LIKE '%pg_stat%'
        AND query NOT LIKE '%bench_%'
        AND query NOT LIKE '%pg_settings%'
        AND query NOT LIKE '%pg_database%'
        AND query NOT LIKE 'CHECKPOINT%'
        AND query NOT LIKE 'EXPLAIN%'
        AND query NOT LIKE 'SET %'
        AND query NOT LIKE 'BEGIN%'
        AND query NOT LIKE 'COMMIT%'
        AND query NOT LIKE 'SELECT version()%'
        """;

    public CounterSnapshot TakeCounters(CounterScope scope)
    {
        string filter = scope switch
        {
            CounterScope.Insert => " AND " + ScopeInsert,
            CounterScope.Query => " AND (" + ScopeQuery + ")",
            _ => ""
        };

        double execMs = 0, planMs = 0;
        long calls = 0, blksRead = 0, blksHit = 0, walBytes = 0, walRecords = 0;

        using (var cmd = new NpgsqlCommand($"""
            SELECT COALESCE(sum(total_exec_time), 0)::double precision,
                   COALESCE(sum(total_plan_time), 0)::double precision,
                   COALESCE(sum(calls), 0)::bigint,
                   COALESCE(sum(shared_blks_read), 0)::bigint,
                   COALESCE(sum(shared_blks_hit), 0)::bigint,
                   COALESCE(sum(wal_bytes), 0)::bigint,
                   COALESCE(sum(wal_records), 0)::bigint
              FROM pg_stat_statements
             WHERE dbid = (SELECT oid FROM pg_database WHERE datname = current_database())
             {filter}
            """, _conn))
        using (var r = cmd.ExecuteReader())
        {
            if (r.Read())
            {
                execMs = r.GetDouble(0); planMs = r.GetDouble(1); calls = r.GetInt64(2);
                blksRead = r.GetInt64(3); blksHit = r.GetInt64(4);
                walBytes = r.GetInt64(5); walRecords = r.GetInt64(6);
            }
        }

        var extra = new Dictionary<string, double>(StringComparer.Ordinal);

// ESPERA DE DURABILIDADE. No PG 18 a cronometragem de I/O de WAL vive no
// pg_stat_io (object='wal'): as colunas wal_write_time/wal_sync_time sairam do
// pg_stat_wal. Quem liga o cronometro e track_wal_io_timing -- NAO track_io_timing,
// que cuida so dos arquivos de dados. Sem ele fsyncs e writes sao contados mas os
// tempos ficam em zero (visto na primeira celula real: 13 fsyncs, 0.0 ms).
        //
        // Agrupo por backend_type para separar o fsync dos NOSSOS commits do
        // trabalho do checkpointer e do walwriter, que entram em linhas proprias
        // e vao para Extra, reportados a parte.
        double durabilityMs = 0;
        long fsyncs = 0;

        using (var cmd = new NpgsqlCommand("""
            SELECT backend_type,
                   COALESCE(sum(fsyncs), 0)::bigint,
                   COALESCE(sum(fsync_time), 0)::double precision,
                   COALESCE(sum(writes), 0)::bigint,
                   COALESCE(sum(write_time), 0)::double precision
              FROM pg_stat_io
             WHERE object = 'wal' AND context = 'normal'
             GROUP BY 1
            """, _conn))
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
            {
                string backend = r.GetString(0);
                long bFsyncs = r.GetInt64(1);
                double bFsyncMs = r.GetDouble(2);
                long bWrites = r.GetInt64(3);
                double bWriteMs = r.GetDouble(4);

                extra[$"wal_fsyncs.{backend}"] = bFsyncs;
                extra[$"wal_fsync_ms.{backend}"] = bFsyncMs;
                extra[$"wal_writes.{backend}"] = bWrites;
                extra[$"wal_write_ms.{backend}"] = bWriteMs;

                if (backend == "client backend")
                {
                    durabilityMs = bFsyncMs + bWriteMs;
                    fsyncs = bFsyncs;
                }
            }
        }

        // Comportamento de flush, para a quebra declarada de paridade de
        // checkpoint em L2/L3. Diagnostico: se o nome de coluna mudar entre
        // versoes, isto degrada em silencio em vez de abortar a celula -- ao
        // contrario do pg_stat_io acima, que e a metrica primaria e falha alto.
        try
        {
            using var cmd = new NpgsqlCommand("""
                SELECT num_timed, num_requested, write_time, sync_time, buffers_written
                  FROM pg_stat_checkpointer
                """, _conn);
            using var r = cmd.ExecuteReader();
            if (r.Read())
            {
                extra["ckpt_timed"] = r.GetInt64(0);
                extra["ckpt_requested"] = r.GetInt64(1);
                extra["ckpt_write_ms"] = r.GetDouble(2);
                extra["ckpt_sync_ms"] = r.GetDouble(3);
                extra["ckpt_buffers"] = r.GetInt64(4);
            }
        }
        catch (PostgresException ex)
        {
            extra["ckpt_unavailable"] = 1;
            Console.Error.WriteLine($"[pg] pg_stat_checkpointer indisponivel: {ex.SqlState}");
        }

        return new CounterSnapshot
        {
            Engine = Engine.Postgres,
            // pg_stat_statements reporta em MILISSEGUNDOS como double precision,
            // logo com resolucao de sub-microssegundo: a conversao nao perde nada.
            WorkMicros = execMs * 1000.0,
            PlanMicros = planMs * 1000.0,
            DurabilityMicros = durabilityMs * 1000.0,
            Ops = calls,
            DurabilityOps = fsyncs,
            LogBytes = walBytes,
            LogRecords = walRecords,
            BlocksRead = blksRead,
            BlocksHit = blksHit,
            Extra = extra
        };
    }

    public void Flush() => Exec("CHECKPOINT");

    public SizeSnapshot Sizes()
    {
        var all = new Dictionary<string, long>(StringComparer.Ordinal);
        var perIndex = new Dictionary<string, long>(StringComparer.Ordinal);

        using (var cmd = new NpgsqlCommand("SELECT object, bytes FROM bench_sizes()", _conn))
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
            {
                string obj = r.GetString(0);
                long bytes = r.GetInt64(1);

                if (obj.StartsWith("index:", StringComparison.Ordinal))
                    perIndex[NormalizeIndexKey(obj[6..])] = bytes;
                else
                    all[obj] = bytes;
            }
        }

        // Tamanho logico vem da amostra do bench_toast_stats: um
        // octet_length(doc::text) sobre 500k documentos forcaria detoast completo
        // de todos eles, o que custaria mais que a celula inteira.
        var toast = Toast();

        return new SizeSnapshot
        {
            Engine = Engine.Postgres,
            DataBytes = all.GetValueOrDefault("table_total"),
            LogicalBytes = toast is null ? 0 : (long)(toast.LogicalAvgBytes * toast.Docs),
            IndexBytes = all.GetValueOrDefault("indexes_total"),
            TotalBytes = all.GetValueOrDefault("relation_total"),
            PerIndex = perIndex,
            PerObject = all
        };
    }

    public ToastRegime? Toast()
    {
        using var cmd = new NpgsqlCommand(
            "SELECT docs, stored_avg, logical_avg, compression_ratio, toast_chunks, " +
            "chunks_per_doc FROM bench_toast_stats()", _conn);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;

        return new ToastRegime
        {
            Docs = r.GetInt64(0),
            StoredAvgBytes = r.IsDBNull(1) ? 0 : r.GetDouble(1),
            LogicalAvgBytes = r.IsDBNull(2) ? 0 : r.GetDouble(2),
            CompressionRatio = r.IsDBNull(3) ? 0 : r.GetDouble(3),
            ToastChunks = r.IsDBNull(4) ? 0 : r.GetInt64(4),
            ChunksPerDoc = r.IsDBNull(5) ? 0 : r.GetDouble(5)
        };
    }

    // ---- consultas -----------------------------------------------------------

    private NpgsqlCommand QueryCmd(QuerySpec q, int paramCount)
    {
        if (_queryCmds.TryGetValue(q.Id, out var cached)) return cached;

        var cmd = new NpgsqlCommand(q.Sql, _conn);
        for (int i = 0; i < paramCount; i++)
            cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text });

        // Prepare() e OBRIGATORIO para a justica do teste: sem statement
        // preparado o PostgreSQL paga parse + plan a cada execucao, e o MongoDB
        // nao tem nada equivalente.
        cmd.Prepare();
        _queryCmds[q.Id] = cmd;
        return cmd;
    }

    public QueryOutcome RunQuery(QuerySpec q, QueryArgs args)
    {
        object[] vals = q.SqlArgs(args);
        var cmd = QueryCmd(q, vals.Length);
        for (int i = 0; i < vals.Length; i++) cmd.Parameters[i].Value = vals[i];

        if (q.Shape == QueryShape.Count)
            return new QueryOutcome(Convert.ToInt64(cmd.ExecuteScalar()), null);

        using var r = cmd.ExecuteReader();
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long rows = 0;
        var buf = new StringBuilder(128);

        while (r.Read())
        {
            rows++;
            buf.Clear();

            if (q.Shape == QueryShape.Documents && r.FieldCount == 1)
            {
                // CONTRATO DE CONSUMO: o Npgsql devolve jsonb como string e o
                // MongoDB.Driver devolve BsonDocument ja desserializado. Para o
                // Nivel D ser simetrico, os dois lados fazem o PARSE COMPLETO e
                // extraem o mesmo campo escalar.
                using var json = System.Text.Json.JsonDocument.Parse(r.GetString(0));
                buf.Append(json.RootElement.GetProperty("_id").GetString());
            }
            else
            {
                for (int c = 0; c < r.FieldCount; c++)
                {
                    if (c > 0) buf.Append('|');
                    buf.Append(r.IsDBNull(c) ? "" : r.GetValue(c)?.ToString());
                }
            }

            buf.Append('\n');
            sha.AppendData(Encoding.UTF8.GetBytes(buf.ToString()));
        }

        return new QueryOutcome(rows, Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant());
    }

    public string Explain(QuerySpec q, QueryArgs args)
    {
        object[] vals = q.SqlArgs(args);
        using var cmd = new NpgsqlCommand(
            $"EXPLAIN (ANALYZE, BUFFERS, VERBOSE, FORMAT JSON) {q.Sql}", _conn);
        for (int i = 0; i < vals.Length; i++)
            cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = vals[i] });

        return cmd.ExecuteScalar()?.ToString() ?? "";
    }

    // ---- medicoes de controle (Controls.cs) ----------------------------------

    public void Sql(string sql) => Exec(sql);
    public string Texto(string sql) => Scalar<string>(sql) ?? "{}";
    public void SetDurable(bool duravel) => Exec("SET synchronous_commit = " + (duravel ? "on" : "off"));

    /// SERIALIZE BINARY: o Npgsql pede o resultado em binario, e para jsonb isso e o
    /// texto JSON precedido de um byte de versao -- a conversao roda no servidor.
    public string ExplainSerialize(QuerySpec q, QueryArgs args)
    {
        object[] vals = q.SqlArgs(args);
        using var cmd = new NpgsqlCommand(
            $"EXPLAIN (ANALYZE, BUFFERS, TIMING, SERIALIZE BINARY, FORMAT JSON) {q.Sql}", _conn);
        foreach (object v in vals)
            cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = v });
        return cmd.ExecuteScalar()?.ToString() ?? "";
    }

    private bool _autoExplain;

    public IReadOnlyList<string> CapturePlans(Action run)
    {
        if (!_autoExplain)
        {
            Exec("LOAD 'auto_explain'");
            foreach (string s in (string[])["log_analyze = on", "log_buffers = on", "log_timing = on",
                         "log_verbose = on", "log_format = json", "log_level = notice"])
                Exec("SET auto_explain." + s);
            _autoExplain = true;
        }

        var planos = new List<string>();
        void Ouvir(object? _, NpgsqlNoticeEventArgs e)
        {
            string m = e.Notice.MessageText;
            int i = m.IndexOf("plan:", StringComparison.Ordinal);
            if (i >= 0) planos.Add(m[(i + 5)..].Trim());
        }

        Exec("SET auto_explain.log_min_duration = 0");
        _conn.Notice += Ouvir;
        try { run(); }
        finally
        {
            _conn.Notice -= Ouvir;
            Exec("SET auto_explain.log_min_duration = -1");
        }
        return planos;
    }

    /// A mesma varredura sequencial sem ler campo nenhum do documento, e o mesmo
    /// percurso por indice da Q9 sem projetar: a diferenca para Q10/Q9 e o custo de
    /// abrir o jsonb.
    public IReadOnlyDictionary<string, string> ControlPlans()
    {
        string Uma(string sql)
        {
            using var cmd = new NpgsqlCommand("EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) " + sql, _conn);
            string r = "";
            for (int i = 0; i < 3; i++) r = cmd.ExecuteScalar()?.ToString() ?? "";  // a ultima, ja aquecida
            return r;
        }
        Exec("SET enable_indexonlyscan = off");
        Exec("SET enable_indexscan = off");
        Exec("SET enable_bitmapscan = off");
        string seq = Uma("SELECT count(*) FROM docs");
        Exec("RESET enable_indexonlyscan");
        Exec("RESET enable_indexscan");
        Exec("RESET enable_bitmapscan");
        return new Dictionary<string, string>
        {
            ["varredura_sem_abrir_documento"] = seq,
            ["relacoes"] = Relacoes()
        };
    }

    private string Relacoes()
    {
        using var cmd = new NpgsqlCommand("""
            SELECT json_build_object(
              'heap_pages', pg_relation_size('docs') / 8192,
              'toast_pages', pg_relation_size(c.reltoastrelid) / 8192,
              'toast_index_pages', pg_indexes_size(c.reltoastrelid) / 8192,
              'all_visible_pages', c.relallvisible,
              'last_autovacuum', s.last_autovacuum)::text
              FROM pg_class c JOIN pg_stat_user_tables s ON s.relid = c.oid
             WHERE c.oid = 'docs'::regclass
            """, _conn);
        return cmd.ExecuteScalar()?.ToString() ?? "{}";
    }

    // ---- auditoria -----------------------------------------------------------

    /// E ESTE artefato que sustenta a afirmacao de paridade. `source` diz se o
    /// valor veio do arquivo de configuracao ou do default: uma linha da matriz
    /// com source='default' significa que a configuracao nao esta em vigor, e aí
    /// a paridade e afirmacao, nao prova.
    public string CaptureEffectiveConfig()
    {
        using var cmd = new NpgsqlCommand("""
            SELECT json_agg(t ORDER BY t.name)::text FROM (
                SELECT name, setting, unit, source, boot_val, reset_val,
                       pending_restart, context, vartype
                  FROM pg_settings
            ) t
            """, _conn);
        return cmd.ExecuteScalar()?.ToString() ?? "[]";
    }

    // ---- utilitarios ---------------------------------------------------------

    private void Exec(string sql, params object[] args)
    {
        using var cmd = new NpgsqlCommand(sql, _conn);
        foreach (var a in args) cmd.Parameters.Add(new NpgsqlParameter { Value = a });
        cmd.ExecuteNonQuery();
    }

    private void TryExec(string sql)
    {
        try { Exec(sql); }
        catch (PostgresException ex)
        {
            Console.Error.WriteLine($"[pg] ignorado ({ex.SqlState}): {sql}");
        }
    }

    private T Scalar<T>(string sql, params object[] args)
    {
        using var cmd = new NpgsqlCommand(sql, _conn);
        foreach (var a in args) cmd.Parameters.Add(new NpgsqlParameter { Value = a });
        object? v = cmd.ExecuteScalar();
        return v is null or DBNull ? default! : (T)Convert.ChangeType(v, typeof(T))!;
    }

    public void Dispose()
    {
        foreach (var c in _queryCmds.Values) c.Dispose();
        _queryCmds.Clear();
        _insertOne?.Dispose();
        _insertBatch?.Dispose();
        _conn?.Dispose();
    }
}
