using System.Diagnostics;
using System.Text.Json;
using MongoDB.Bson;

namespace Bench;

/// MEDICOES DE CONTROLE: isolam UMA escolha do experimento por vez, para trocar hipotese
/// por medida. Nao entram na matriz principal nem sao comparadas com ela em valor absoluto.
///
/// Desenho: variantes intercaladas na MESMA base e na MESMA conexao, com a ordem invertida
/// a cada rodada. Assim a diferenca entre variantes nao depende de hora, ordem, carga da
/// maquina ou container -- foi o que a primeira passagem, mais lenta, mostrou ser preciso.
public static class Controls
{
    private sealed record Obs(string Controle, string Variante, int Rodada, string Carga, int N,
        double ServidorMs, double ClienteMs, Dictionary<string, double>? Extra = null);

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static void Run(CellSpec spec, string tipo, string variante)
    {
        using var db = Runner.Open(spec.Engine);
        var gen = new DocGen(spec.Level);
        var cspec = ComplexitySpec.For(spec.Level);
        db.CreateSchema();
        foreach (string k in (string[])["id", "status_created", "city", "tags", "skus"]) db.CreateIndex(k);

        object saida = tipo == "escrita" ? Escrita(db, gen, cspec, spec, variante)
            : tipo == "q3" ? Pagina(db, gen, spec)
            : Misto(db, gen, spec);

        string dir = Path.Combine(Environment.GetEnvironmentVariable("BENCH_RESULTS") ?? "results", "controles");
        Directory.CreateDirectory(dir);
        string arq = Path.Combine(dir, $"{tipo}-{spec.Engine}-{spec.Level}-{spec.Scale}-{variante}-r{spec.Pass}.json");
        File.WriteAllText(arq, JsonSerializer.Serialize(saida, Json));
        Console.WriteLine("gravado " + Path.GetFileName(arq));
    }

    // ---- Q3 (indice de ordenacao) e pg_stat_statements.track_planning ----------------------

    private static object Pagina(IEngineAdapter db, DocGen gen, CellSpec spec)
    {
        db.PrepareInsert(Settings.SetupBatchDocs);
        Runner.LoadDocs(db, gen, 0, spec.Scale, Settings.SetupBatchDocs, null);
        var pg = db as PostgresAdapter;
        var mg = db as MongoAdapter;
        pg?.Analyze();
        db.Flush();

        var tuplas = QueryParams.Sample(spec.Level, spec.Scale, Settings.QueryTimedReps);
        var obs = new List<Obs>();
        var planos = new Dictionary<string, string>();
        var conversao = new List<string>();

        void Medir(string controle, string variante, int rodada, string id)
        {
            var q = Queries.ById(id);
            for (int w = 0; w < 6; w++) db.RunQuery(q, tuplas[w]);
            db.ResetCounters();
            var c0 = db.TakeCounters(CounterScope.Query);
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < 30; i++) db.RunQuery(q, tuplas[i]);
            double cli = sw.Elapsed.TotalMilliseconds / 30;
            var d = db.TakeCounters(CounterScope.Query).Since(c0);
            obs.Add(new(controle, variante, rodada, id, (int)d.Ops, (d.TotalMicros + d.PlanMicros) / d.Ops / 1000, cli,
                new() { ["plano_ms"] = d.PlanMicros / d.Ops / 1000, ["blocos"] = (d.BlocksHit + d.BlocksRead) / 30.0 }));
        }

        // indice da matriz -> indice que entrega a ordem completa -> indice da matriz de novo (deriva)
        foreach (var (fase, rodada, comId) in new[] { ("original", 0, false), ("com_id", 1, true), ("original", 2, false) })
        {
            if (rodada > 0)
            {
                pg?.Sql("DROP INDEX docs_status_created");
                pg?.Sql("CREATE INDEX docs_status_created ON docs ((doc->>'status'), (doc->>'created_at')" +
                        (comId ? ", (doc->>'_id')" : "") + ")");
                pg?.Sql("ANALYZE docs");
                pg?.Sql("DISCARD PLANS");
                mg?.IndiceQ3(comId);
            }
            Medir("indice_q3", fase, rodada, "Q3");
            planos[$"{fase}-{rodada}"] = db.CapturePlans(() => db.RunQuery(Queries.ById("Q3"), tuplas[0])).FirstOrDefault() ?? "";
        }

        if (pg is not null)
        {
            var q3 = Queries.ById("Q3");
            for (int w = 0; w < 5; w++) pg.ExplainSerialize(q3, tuplas[w]);
            conversao = tuplas.Select(t => pg.ExplainSerialize(q3, t)).ToList();

            for (int r = 0; r < 4; r++)
                foreach (bool on in r % 2 == 0 ? new[] { true, false } : [false, true])
                {
                    pg.Sql("SET pg_stat_statements.track_planning = " + (on ? "on" : "off"));
                    pg.Sql("DISCARD PLANS");
                    foreach (string id in (string[])["Q1", "Q3", "Q5"]) Medir("track_planning", on ? "on" : "off", r, id);
                }
            pg.Sql("RESET pg_stat_statements.track_planning");
        }

        return new { spec.Engine, spec.Level, spec.Scale, db.ServerVersion, obs, planos, conversao };
    }

    // ---- durabilidade, paralelismo, JIT, conversao e instrumentacao -------------------------

    private static object Misto(IEngineAdapter db, DocGen gen, CellSpec spec)
    {
        db.PrepareInsert(Settings.SetupBatchDocs);
        Runner.LoadDocs(db, gen, 0, spec.Scale, Settings.SetupBatchDocs, null);
        var pg = db as PostgresAdapter;
        pg?.Analyze();
        db.Flush();

        var obs = new List<Obs>();
        var planos = new Dictionary<string, string>();
        var conversao = new Dictionary<string, List<string>>();
        var tuplas = QueryParams.Sample(spec.Level, spec.Scale, Settings.QueryTimedReps);

        if (pg is not null)
        {
            // a) converter o documento para o formato de saida, dentro do servidor
            foreach (string id in (string[])["Q1", "Q3", "Q9"])
            {
                var q = Queries.ById(id);
                for (int w = 0; w < 5; w++) pg.ExplainSerialize(q, tuplas[w]);
                conversao[id] = tuplas.Select(t => pg.ExplainSerialize(q, t)).ToList();
            }

            // b) paralelismo intraconsulta e JIT
            (string nome, string[] set)[] vs =
            [
                ("base", ["max_parallel_workers_per_gather = 0", "jit = on"]),
                ("paralelo2", ["max_parallel_workers_per_gather = 2", "jit = on"]),
                ("sem_jit", ["max_parallel_workers_per_gather = 0", "jit = off"])
            ];
            for (int r = 0; r < 3; r++)
                foreach (var (nome, set) in r % 2 == 0 ? vs : vs.Reverse())
                {
                    foreach (string s in set) pg.Sql("SET " + s);
                    pg.Sql("DISCARD PLANS");     // plano em cache nao e refeito por um SET
                    foreach (string id in (string[])["Q2", "Q4", "Q5", "Q6", "Q7", "Q8", "Q9", "Q10"])
                    {
                        var q = Queries.ById(id);
                        for (int w = 0; w < 6; w++)        // passa do limite de 5 planos especificos
                        {
                            if (w == 2 && spec.Scale >= 500_000 && q.Id is "Q6" or "Q7" or "Q8" or "Q10") break;
                            db.RunQuery(q, tuplas[w]);
                        }
                        db.ResetCounters();
                        var c0 = db.TakeCounters(CounterScope.Query);
                        var sw = Stopwatch.StartNew();
                        for (int i = 0; i < 3; i++) db.RunQuery(q, tuplas[i]);
                        double cli = sw.Elapsed.TotalMilliseconds / 3;
                        var d = db.TakeCounters(CounterScope.Query).Since(c0);
                        obs.Add(new("paralelo_jit", nome, r, id, (int)d.Ops, d.TotalPerOp / 1000, cli));
                        if (r == 0) planos[$"{nome}-{id}"] = db.CapturePlans(() => db.RunQuery(q, tuplas[0])).FirstOrDefault() ?? "";
                    }
                }
            pg.Sql("RESET max_parallel_workers_per_gather");
            pg.Sql("RESET jit");
            pg.Sql("DISCARD PLANS");
        }

        long prox = spec.Scale;

        // c) custo da propria instrumentacao, visto pelo relogio do cliente
        if (pg is not null && spec.Scale <= 100_000)
            for (int r = 0; r < 6; r++)
                foreach (bool ligada in r % 2 == 0 ? new[] { true, false } : [false, true])
                {
                    foreach (string p in (string[])["pg_stat_statements.track", "pg_stat_statements.track_planning",
                                 "track_io_timing", "track_wal_io_timing"])
                        pg.Sql(ligada ? "RESET " + p : $"SET {p} = " + (p.EndsWith(".track") ? "'none'" : "off"));
                    foreach (var (id, n) in new[] { ("Q1", 2000), ("Q2", 150), ("Q10", 5) })
                    {
                        var q = Queries.ById(id);
                        for (int w = 0; w < 6; w++) db.RunQuery(q, tuplas[w]);
                        var sw = Stopwatch.StartNew();
                        for (int i = 0; i < n; i++) db.RunQuery(q, tuplas[i % tuplas.Length]);
                        obs.Add(new("instrumentacao", ligada ? "ligada" : "desligada", r, id, n, 0, sw.Elapsed.TotalMilliseconds / n));
                    }
                    var docs = Enumerable.Range(0, 1500).Select(_ => gen.Generate(prox++)).ToArray();
                    var si = Stopwatch.StartNew();
                    foreach (string doc in docs) db.InsertOne(doc);
                    obs.Add(new("instrumentacao", ligada ? "ligada" : "desligada", r, "W1", docs.Length, 0, si.Elapsed.TotalMilliseconds / docs.Length));
                }

        // d) insercao individual com e sem a espera pelo disco em cada confirmacao
        for (int r = 0; r < 4; r++)
            foreach (bool duravel in r % 2 == 0 ? new[] { true, false } : [false, true])
            {
                db.SetDurable(duravel);
                var docs = Enumerable.Range(0, 3000).Select(_ => gen.Generate(prox++)).ToArray();
                for (int i = 0; i < 200; i++) db.InsertOne(gen.Generate(prox++));
                db.ResetCounters();
                var c0 = db.TakeCounters(CounterScope.Insert);
                var sw = Stopwatch.StartNew();
                foreach (string doc in docs) db.InsertOne(doc);
                double cli = sw.Elapsed.TotalMilliseconds / docs.Length;
                var d = db.TakeCounters(CounterScope.Insert).Since(c0);
                double total = spec.Engine == Engine.Mongo ? d.Extra["lat_writes_us"] : d.TotalMicros;
                obs.Add(new("durabilidade", duravel ? "com_espera" : "sem_espera", r, "W1", (int)d.Ops,
                    total / d.Ops / 1000, cli, d.Extra.Where(x => x.Value != 0).ToDictionary()));
            }
        db.SetDurable(true);

        return new { spec.Engine, spec.Level, spec.Scale, db.ServerVersion, obs, planos, conversao };
    }

    // ---- de onde vem os bytes gravados na insercao em lote ----------------------------------

    private static object Escrita(IEngineAdapter db, DocGen gen, ComplexitySpec cspec, CellSpec spec, string variante)
    {
        var pg = db as PostgresAdapter;
        var mg = db as MongoAdapter;
        if (pg is not null)
        {
            pg.Sql("CREATE EXTENSION IF NOT EXISTS pg_walinspect");
            pg.Sql("ALTER SYSTEM SET wal_keep_size = '8GB'");    // o WAL da carga tem de sobreviver ate a leitura
            pg.Sql("ALTER SYSTEM SET full_page_writes = " + (variante == "sem_fpw" ? "off" : "on"));
            pg.Sql("SELECT pg_reload_conf()");
            Thread.Sleep(1500);
        }
        db.Flush();
        db.PrepareInsert(cspec.BatchDocs);
        db.ResetCounters();
        string lsn0 = pg?.Texto("SELECT pg_current_wal_lsn()::text") ?? "";
        var m0 = mg?.WiredTiger();
        var g0 = Cgroups.Take();
        var sw = Stopwatch.StartNew();
        Runner.LoadDocs(db, gen, 0, spec.Scale, cspec.BatchDocs, null);
        double seg = sw.Elapsed.TotalSeconds;
        var g1 = Cgroups.Take().Since(g0);
        object? interno = pg is not null ? Fim(pg, lsn0) : null;
        var m1 = mg?.WiredTiger();
        db.Flush();
        Thread.Sleep(4000);
        var g2 = Cgroups.Take().Since(g0);
        var m2 = mg?.WiredTiger();
        return new
        {
            spec.Engine, spec.Level, spec.Scale, variante, segundos = seg,
            cgroup_carga = g1, cgroup_apos_descarga = g2, pg_carga = interno,
            pg_apos_descarga = pg is not null ? Fim(pg, lsn0) : null,
            mongo_carga = Dif(m0, m1), mongo_apos_descarga = Dif(m0, m2), tamanhos = db.Sizes()
        };
    }

    private static object Fim(PostgresAdapter pg, string lsn0) => new
    {
        fpw = pg.Texto("SHOW full_page_writes"),
        wal = JsonDocument.Parse(pg.Texto("SELECT row_to_json(w)::text FROM pg_stat_wal w")).RootElement,
        wal_stats = JsonDocument.Parse(pg.Texto($"""
            SELECT json_build_object('registros_bytes', sum(record_size), 'paginas_inteiras_bytes', sum(fpi_size),
                                     'total_bytes', sum(combined_size))::text
              FROM pg_get_wal_stats('{lsn0}', pg_current_wal_flush_lsn())
            """)).RootElement,
        io = JsonDocument.Parse(pg.Texto("""
            SELECT json_agg(i)::text FROM (
              SELECT backend_type, object, context, writes, write_bytes, extends, extend_bytes, fsyncs
                FROM pg_stat_io WHERE COALESCE(writes,0) + COALESCE(extends,0) > 0) i
            """)).RootElement
    };

    private static Dictionary<string, double> Dif(BsonDocument? a, BsonDocument? b)
    {
        var d = new Dictionary<string, double>();
        if (a is null || b is null) return d;
        foreach (string sec in (string[])["block-manager", "log", "cache", "checkpoint", "transaction"])
        {
            if (!b.TryGetValue(sec, out var sb) || !a.TryGetValue(sec, out var sa)) continue;
            foreach (var e in sb.AsBsonDocument)
                if (e.Value.IsNumeric && e.Name.Contains("written", StringComparison.Ordinal) | e.Name.Contains("checkpoints", StringComparison.Ordinal))
                {
                    double v = e.Value.ToDouble() - (sa.AsBsonDocument.TryGetValue(e.Name, out var x) ? x.ToDouble() : 0);
                    if (v != 0) d[$"{sec}: {e.Name}"] = v;
                }
        }
        return d;
    }
}
