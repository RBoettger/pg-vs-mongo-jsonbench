using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Bench;

public sealed record CellSpec
{
    public required Engine Engine { get; init; }
    public required Complexity Level { get; init; }
    public required int Scale { get; init; }
    public required WorkloadGroup Group { get; init; }
    public int Pass { get; init; } = 1;

    /// Variante de cache frio: o orquestrador reiniciou o container antes desta
    /// celula, entao roda UMA repeticao por consulta em vez de 30.
    public bool ColdCache { get; init; }

    /// Passagem do Nivel B. SEPARADA, nunca intercalada com a cronometragem:
    /// instrumentacao de plano distorce tempo.
    public bool ExplainOnly { get; init; }

    /// Clientes simultaneos. So o grupo G5 usa; 0 = nao se aplica (cliente unico).
    public int Clients { get; init; }

    public string Key =>
        $"p{Pass}-{Engine}-{Level}-{Scale}-{Group}" +
        (Clients > 0 ? $"-c{Clients}" : "") +
        (ColdCache ? "-cold" : "") + (ExplainOnly ? "-explain" : "");
}

public sealed record CellResult
{
    public required string Key { get; init; }
    public required string Engine { get; init; }
    public required string Level { get; init; }
    public required int Scale { get; init; }
    public required string Group { get; init; }
    public int Pass { get; init; }
    public bool ColdCache { get; init; }

    /// Clientes simultaneos (G5). 0 = cliente unico.
    public int Clients { get; init; }

    /// Uma janela de carga concorrente por workload: vazao, falhas, divergencias.
    public Dictionary<string, ConcurrencyWindow> Concurrency { get; init; } = [];

    /// Nivel C por janela: a CPU e o estrangulamento de cada workload, e nao a media
    /// da celula inteira.
    public Dictionary<string, CgroupSnapshot> WindowCgroups { get; init; } = [];

    public string StartedUtc { get; init; } = "";
    public double WallSeconds { get; init; }
    public string ServerVersion { get; init; } = "";
    public long DocsLoaded { get; init; }

    /// Nivel A: tempo interno de execucao, a metrica primaria.
    public CounterSnapshot? Counters { get; init; }

    /// Nivel C: consumo de recursos do container do SGBD.
    public CgroupSnapshot? Cgroup { get; init; }

    /// Nivel D: wall-clock do cliente. SECUNDARIO, e o relatorio diz isso.
    public Dictionary<string, Stats> Timings { get; init; } = [];
    public Dictionary<string, GcSnapshot> Gc { get; init; } = [];

    /// Espaco em disco, lido SEMPRE depois de descarregar o pendente.
    public SizeSnapshot? Sizes { get; init; }
    public ToastRegime? Toast { get; init; }
    public Dictionary<string, long> IndexEntries { get; init; } = [];
    public Dictionary<string, double> IndexBuildSeconds { get; init; } = [];

    /// Portao de correcao: contagem e checksum por consulta, para a comparacao
    /// entre engines.
    public Dictionary<string, OutcomeRecord> QueryOutcomes { get; init; } = [];

    /// Nivel A por consulta.
    public Dictionary<string, CounterSnapshot> QueryCounters { get; init; } = [];

    /// Serie temporal de duracao por lote, que expoe as paradas de checkpoint e
    /// de eviction. Nao e so o pico: e se a vazao se sustenta.
    public double[]? BatchMicros { get; init; }

    public RunMetadata? Metadata { get; init; }
    public string? EffectiveConfigFile { get; init; }

    /// Tudo que o leitor precisa saber para NAO confiar num numero desta celula.
    public List<string> Warnings { get; init; } = [];

    /// Vazia = paridade provada deste lado. Nao vazia = a celula nao deveria ter
    /// rodado.
    public List<string> ParityProblems { get; init; } = [];
}

public readonly record struct OutcomeRecord(long Count, string? Checksum, int Reps);

public static partial class Runner
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static string ResultsDir =>
        Environment.GetEnvironmentVariable("BENCH_RESULTS") is { Length: > 0 } d ? d : "results";

    private static string DatasetsDir =>
        Environment.GetEnvironmentVariable("BENCH_DATASETS") is { Length: > 0 } d ? d : "datasets";

    public static IEngineAdapter Open(Engine e)
    {
        IEngineAdapter a = e == Engine.Postgres ? new PostgresAdapter() : new MongoAdapter();
        a.Connect();
        return a;
    }

    // =========================================================================
    //  Execucao de uma celula
    // =========================================================================

    public static CellResult RunCell(CellSpec spec)
    {
        var sw = Stopwatch.StartNew();
        string started = DateTime.UtcNow.ToString("O");
        var warnings = new List<string>();
        var timings = new Dictionary<string, Stats>(StringComparer.Ordinal);
        var gcs = new Dictionary<string, GcSnapshot>(StringComparer.Ordinal);
        var buildSeconds = new Dictionary<string, double>(StringComparer.Ordinal);
        var outcomes = new Dictionary<string, OutcomeRecord>(StringComparer.Ordinal);
        var queryCounters = new Dictionary<string, CounterSnapshot>(StringComparer.Ordinal);

        using var db = Open(spec.Engine);
        var gen = new DocGen(spec.Level);
        var cspec = ComplexitySpec.For(spec.Level);

        // ---- PROVA DE PARIDADE, antes de qualquer medicao --------------------
        string config = db.CaptureEffectiveConfig();
        string configPath = Path.Combine(ResultsDir, "config", $"{spec.Key}.json");
        Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
        File.WriteAllText(configPath, config);

        var parity = spec.Engine == Engine.Postgres
            ? Capture.CheckPostgres(config)
            : Capture.CheckMongo(config);

        var parityText = parity.Select(p => p.Describe()).ToList();

        CellResult Fail(string why) => new()
        {
            Key = spec.Key, Engine = spec.Engine.ToString(), Level = spec.Level.ToString(),
            Scale = spec.Scale, Group = spec.Group.ToString(), Pass = spec.Pass,
            ColdCache = spec.ColdCache, StartedUtc = started,
            WallSeconds = sw.Elapsed.TotalSeconds, ServerVersion = db.ServerVersion,
            Metadata = RunMetadata.Collect(), EffectiveConfigFile = configPath,
            ParityProblems = parityText, Warnings = [why]
        };

        if (parity.Count > 0)
        {
            // Nao e aviso: e aborto. Uma celula medida sob configuracao fora da
            // matriz produz um numero que parece valido e nao e.
            Console.Error.WriteLine($"[{spec.Key}] PARIDADE QUEBRADA, celula abortada:");
            foreach (string t in parityText) Console.Error.WriteLine("  - " + t);
            var failed = Fail("configuracao fora da matriz de paridade: a celula nao foi medida");
            Write(failed);
            return failed;
        }

        // ---- esquema ---------------------------------------------------------
        db.CreateSchema();

        bool indexesAfter = spec.Group == WorkloadGroup.G2b_BatchIndexesAfter;
        string[] indexKeys = ["id", "status_created", "city", "tags", "skus"];

        foreach (string k in indexesAfter ? ["id"] : indexKeys)
            buildSeconds[k] = db.CreateIndex(k);

        db.PrepareInsert(Settings.SetupBatchDocs);

        // ---- carga de setup, SEM instrumentacao ------------------------------
        // Por decisao de desenho: o que se mede e a carga da celula, nao a
        // preparacao da base. Os contadores sao zerados depois disto.
        bool needsPreload = spec.Group is WorkloadGroup.G1_InsertSingle or WorkloadGroup.G4_Reads
            or WorkloadGroup.G5_ConcurrentReads or WorkloadGroup.G5_ConcurrentWrites;
        bool isConcurrent = spec.Group is WorkloadGroup.G5_ConcurrentReads
            or WorkloadGroup.G5_ConcurrentWrites;
        if (isConcurrent && spec.Clients < 1)
            throw new ArgumentException("os grupos G5 exigem --clients N (N >= 1)");
        var windows = new Dictionary<string, ConcurrencyWindow>(StringComparer.Ordinal);
        var windowCgroups = new Dictionary<string, CgroupSnapshot>(StringComparer.Ordinal);
        if (needsPreload)
        {
            LoadDocs(db, gen, 0, spec.Scale, Settings.SetupBatchDocs, null);
            if (spec.Engine == Engine.Postgres) Analyze(db);
        }

        // ---- fase medida -----------------------------------------------------
        db.ResetCounters();
        var scope = spec.Group is WorkloadGroup.G4_Reads or WorkloadGroup.G5_ConcurrentReads
            ? CounterScope.Query : CounterScope.Insert;
        var a0 = db.TakeCounters(scope);
        var c0 = Cgroups.Take();

        long emittedOps = 0;
        double[]? batchMicros = null;
        long docsLoaded = needsPreload ? spec.Scale : 0;

        switch (spec.Group)
        {
            case WorkloadGroup.G1_InsertSingle:
            {
                // W1 e literalmente um teste de latencia: um documento por round
                // trip, com durabilidade por documento. Nao da para inserir N
                // documentos um a um -- cada um custa um fsync -- entao e uma
                // amostra fixa contra a base ja carregada, com teto de tempo.
                var s = new Sampler(Settings.SingleInsertSamples) { Label = "insert_single" };
                var cap = Stopwatch.StartNew();
                s.BeginPhase();

                for (int i = 0; i < Settings.SingleInsertSamples; i++)
                {
                    string doc = gen.Generate(spec.Scale + i);   // indices novos: sem colisao de _id
                    long t = s.Start();
                    db.InsertOne(doc);
                    s.Stop(t);

                    if (cap.Elapsed.TotalSeconds > Settings.SingleInsertTimeCapSeconds)
                    {
                        warnings.Add(
                            $"W1 parou em {s.Count} de {Settings.SingleInsertSamples} amostras " +
                            $"pelo teto de {Settings.SingleInsertTimeCapSeconds}s: o fsync por " +
                            "documento esta mais lento que o previsto");
                        break;
                    }
                }

                emittedOps = s.Count;
                docsLoaded += s.Count;
                timings["insert_single"] = s.Compute();
                gcs["insert_single"] = s.Gc();
                break;
            }

            case WorkloadGroup.G2a_BatchIndexesFirst:
            case WorkloadGroup.G2b_BatchIndexesAfter:
            {
                db.PrepareInsert(cspec.BatchDocs);  // lote medido (50); o setup usa outro
                var s = new Sampler(spec.Scale / cspec.BatchDocs + 2) { Label = "insert_batch" };
                s.BeginPhase();
                int batches = LoadDocs(db, gen, 0, spec.Scale, cspec.BatchDocs, s);

                emittedOps = batches;
                docsLoaded = spec.Scale;
                timings["insert_batch"] = s.Compute();
                gcs["insert_batch"] = s.Gc();
                batchMicros = [.. s.Raw];

                if (indexesAfter)
                    foreach (string k in indexKeys.Where(k => k != "id"))
                        buildSeconds[k] = db.CreateIndex(k);
                break;
            }

            case WorkloadGroup.G3_BulkNative:
            {
                // O W3 e o unico que precisa de arquivo real, porque o mongoimport
                // le de disco. Gerado por celula e apagado em seguida: 500k de
                // documentos em L3 sao ~33 GiB.
                Directory.CreateDirectory(DatasetsDir);
                string jsonl = Path.Combine(DatasetsDir, $"{spec.Level}-{spec.Scale}.jsonl");

                var sGen = Stopwatch.StartNew();
                WriteJsonl(gen, spec.Scale, jsonl);
                sGen.Stop();
                warnings.Add($"W3: geracao do JSONL levou {sGen.Elapsed.TotalSeconds:N1}s, " +
                             "fora da janela medida");

                try
                {
                    var s = new Sampler(1) { Label = "bulk" };
                    s.BeginPhase();
                    long t = s.Start();
                    db.BulkLoad(jsonl);
                    s.Stop(t);

                    emittedOps = spec.Scale;   // o COPY e o mongoimport contam por documento
                    docsLoaded = spec.Scale;
                    timings["bulk"] = s.Compute();
                    gcs["bulk"] = s.Gc();
                }
                finally
                {
                    File.Delete(jsonl);
                }
                break;
            }

            case WorkloadGroup.G5_ConcurrentReads:
            {
                emittedOps = ConcurrentReads(spec, db, windows, windowCgroups,
                    queryCounters, timings, warnings);
                break;
            }

            case WorkloadGroup.G5_ConcurrentWrites:
            {
                var (ops, docs) = ConcurrentWrites(spec, db, gen, cspec, windows, windowCgroups,
                    queryCounters, timings, warnings);
                emittedOps = ops;
                docsLoaded += docs;
                break;
            }

            case WorkloadGroup.G4_Reads:
            {
                int reps = spec.ColdCache ? 1 : Settings.QueryTimedReps;
                var args = QueryParams.Sample(spec.Level, spec.Scale,
                    Math.Max(reps, Settings.QueryWarmupReps));

                foreach (var q in Queries.All)
                {
                    // aquecimento descartado, que serve tambem de aquecimento de JIT
                    if (!spec.ColdCache)
                        for (int w = 0; w < Settings.QueryWarmupReps; w++)
                            db.RunQuery(q, args[w % args.Length]);

                    db.ResetCounters();
                    var qa0 = db.TakeCounters(CounterScope.Query);
                    long janelaIni = System.Diagnostics.Stopwatch.GetTimestamp();

                    var s = new Sampler(reps) { Label = q.Id };
                    s.BeginPhase();

                    // Checksum sobre a SEQUENCIA das repeticoes. Cada repeticao usa
                    // parametros diferentes de proposito -- repetir o mesmo lookup
                    // 30 vezes mediria uma linha completamente aquecida -- e as
                    // duas engines recebem a mesma sequencia. Um hash da sequencia
                    // inteira e portanto comparavel entre engines e estritamente
                    // mais forte que comparar uma repeticao so.
                    using var seq = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    long totalRows = 0;

                    for (int rep = 0; rep < reps; rep++)
                    {
                        var a = args[rep % args.Length];
                        long t = s.Start();
                        var outcome = db.RunQuery(q, a);
                        s.Stop(t);

                        totalRows += outcome.Count;
                        seq.AppendData(Encoding.UTF8.GetBytes(
                            $"{outcome.Count}|{outcome.Checksum}\n"));
                    }

                    var qa1 = db.TakeCounters(CounterScope.Query);
                    var qd = qa1.Since(qa0).WithDurabilityCapped();
                    double janela = System.Diagnostics.Stopwatch.GetElapsedTime(janelaIni).TotalSeconds;

                    // A instrumentacao (serverStatus) cai no bucket `commands`, entao so
                    // sobram as leituras que o proprio MongoDB faz (~0,4/s): a folga e
                    // proporcional a duracao da janela, e e zero para o PostgreSQL.
                    long folga = CounterSnapshot.BackgroundOpsAllowance(spec.Engine, janela);
                    string? w2 = qd.ConsistencyWarning(reps, opsAllowance: folga);
                    if (w2 is not null) warnings.Add($"{q.Id}: {w2}");

                    // Contagem confere: o denominador passa a ser o que EMITIMOS, para
                    // que as operacoes alheias nao diluam a media. Se nao conferiu,
                    // fica o numero bruto -- que e o que o aviso acima descreve.
                    if (w2 is null) qd = qd.WithEmittedOps(reps);

                    queryCounters[q.Id] = qd;
                    timings[q.Id] = s.Compute();

                    // Nivel A contra Nivel D: numa consulta de resultado minusculo o
                    // tempo do servidor nao pode ser uma fracao ridicula do tempo do
                    // cliente. E o que teria pego, na primeira rodada, o Mongo
                    // registrando 194 us onde o cliente media ~30 ms.
                    if (LevelCrossCheck.Warning(q.Shape, qd.TotalPerOp, timings[q.Id].Mean) is string w5)
                        warnings.Add($"{q.Id}: {w5}");
                    gcs[q.Id] = s.Gc();
                    outcomes[q.Id] = new OutcomeRecord(totalRows,
                        Convert.ToHexString(seq.GetHashAndReset()).ToLowerInvariant(), reps);

                    emittedOps += reps;
                }
                break;
            }
        }

        var a1 = db.TakeCounters(scope);
        var c1 = Cgroups.Take();
        // ---- fim da fase medida ----------------------------------------------

        var cgroup = c1.Since(c0);

        // No G4 o ResetCounters() dentro do laco por consulta zera o acumulador do
        // servidor a cada consulta, entao a1.Since(a0) so enxerga a ULTIMA (Q10):
        // visto na primeira rodada real como "o servidor contou 30 operacoes, o
        // harness emitiu 300", com o Nivel A da celula valendo o tempo da Q10. O
        // total da celula e a soma dos deltas por consulta, validos porque cada um
        // e tomado entre um reset e o seguinte. O cgroup nao tem esse problema: e
        // cumulativo no kernel e nao e zerado por ninguem.
        var counters = (spec.Group == WorkloadGroup.G4_Reads || isConcurrent) && queryCounters.Count > 0
            ? CounterSnapshot.Sum(queryCounters.Values)
            : a1.Since(a0).WithDurabilityCapped();
        if (counters.ConsistencyWarning(emittedOps, opsAllowance: 0) is string w1)
            warnings.Add(w1);

        // Nas celulas concorrentes o estrangulamento e o fenomeno medido, por janela
        // (ver RunnerConcurrent.Measure), e nao um aviso de celula.
        if (!isConcurrent && cgroup.ThrottleWarning() is string w3) warnings.Add(w3);

        // O Nivel C e a metrica mais robusta (imune a throttling termico). Se nao
        // foi lido, a celula sai SEM CPU-segundos, bytes escritos e amplificacao, e
        // o relatorio so diria "nao medido". Foi assim na primeira rodada real,
        // sem nenhum aviso -- e essa mudez e o defeito.
        if (!cgroup.Available)
            warnings.Add("Nivel C indisponivel: " + (cgroup.Unavailable ?? "motivo desconhecido"));

        // ---- espaco em disco, depois de descarregar o pendente ---------------
        db.Flush();
        var sizes = db.Sizes();
        var toast = db.Toast();

        if (toast?.RegimeWarning(spec.Level) is string w4) warnings.Add(w4);

        var entries = db.IndexEntryCounts();

        long actual = db.CountDocs();
        if (actual != docsLoaded)
            warnings.Add($"a base tem {actual:N0} documentos, o harness carregou " +
                         $"{docsLoaded:N0}: a contagem nao fecha");

        // W3 com wal_level=minimal: um COPY para tabela criada NA MESMA transacao
        // pularia o WAL inteiro. Nosso DDL roda em sessao separada, entao o WAL e
        // escrito -- mas isso precisa ser verificado, nao presumido.
        if (spec.Group == WorkloadGroup.G3_BulkNative &&
            spec.Engine == Engine.Postgres && counters.LogBytes <= 0)
            warnings.Add("W3: wal_bytes = 0 no COPY. Com wal_level=minimal o WAL foi " +
                         "pulado, e a carga nao e comparavel ao mongoimport durável");

        sw.Stop();

        var result = new CellResult
        {
            Key = spec.Key,
            Engine = spec.Engine.ToString(),
            Level = spec.Level.ToString(),
            Scale = spec.Scale,
            Group = spec.Group.ToString(),
            Pass = spec.Pass,
            ColdCache = spec.ColdCache,
            Clients = spec.Clients,
            Concurrency = windows,
            WindowCgroups = windowCgroups,
            StartedUtc = started,
            WallSeconds = sw.Elapsed.TotalSeconds,
            ServerVersion = db.ServerVersion,
            DocsLoaded = docsLoaded,
            Counters = counters,
            Cgroup = cgroup,
            Timings = timings,
            Gc = gcs,
            Sizes = sizes,
            Toast = toast,
            IndexEntries = new Dictionary<string, long>(entries, StringComparer.Ordinal),
            IndexBuildSeconds = buildSeconds,
            QueryOutcomes = outcomes,
            QueryCounters = queryCounters,
            BatchMicros = batchMicros,
            Metadata = RunMetadata.Collect(),
            EffectiveConfigFile = configPath,
            Warnings = warnings,
            ParityProblems = []
        };

        Write(result);
        Summarize(result);
        return result;
    }

    // =========================================================================
    //  Nivel B: planos, em passagem separada
    // =========================================================================

    public static void RunExplain(CellSpec spec)
    {
        using var db = Open(spec.Engine);
        var gen = new DocGen(spec.Level);
        var cspec = ComplexitySpec.For(spec.Level);

        db.CreateSchema();
        foreach (string k in (string[])["id", "status_created", "city", "tags", "skus"])
            db.CreateIndex(k);

        db.PrepareInsert(Settings.SetupBatchDocs);
        LoadDocs(db, gen, 0, spec.Scale, Settings.SetupBatchDocs, null);
        if (spec.Engine == Engine.Postgres) Analyze(db);
        db.Flush();

        // Mesmos parametros, mesma ordem e mesmo aquecimento do grupo G4: a passagem de
        // planos tem de passar pelas mesmas execucoes que foram cronometradas.
        int reps = Settings.QueryTimedReps;
        var tuplas = QueryParams.Sample(spec.Level, spec.Scale, Math.Max(reps, Settings.QueryWarmupReps));
        var args = tuplas[0];
        string dir = Path.Combine(ResultsDir, "plans", $"{spec.Engine}-{spec.Level}-{spec.Scale}");
        Directory.CreateDirectory(dir);

        var problems = new List<string>();
        foreach (var q in Queries.All)
        {
            for (int w = 0; w < Settings.QueryWarmupReps; w++)
                db.RunQuery(q, tuplas[w % tuplas.Length]);

            long linhas = 0;
            var reais = db.CapturePlans(() =>
            {
                for (int r = 0; r < reps; r++) linhas += db.RunQuery(q, tuplas[r % tuplas.Length]).Count;
            });
            if (reais.Count != reps)
                Console.Error.WriteLine($"  ! {q.Id}: {reais.Count} planos capturados para {reps} execucoes");
            File.WriteAllText(Path.Combine(dir, $"{q.Id}-execucoes.json"),
                $"{{\"query\":\"{q.Id}\",\"rows\":{linhas},\"plans\":[{string.Join(",\n", reais)}]}}");

            string plan = db.Explain(q, args);
            File.WriteAllText(Path.Combine(dir, $"{q.Id}.json"), plan);

            // Seq scan ou COLLSCAN inesperado e bug de configuracao, nao
            // resultado -- e o relatorio nao pode apresentar como desempenho o
            // que e erro de esquema.
            if (Verify.CheckPlan(q, spec.Engine, plan) is string p)
            {
                problems.Add(p);
                Console.Error.WriteLine("  ! " + p);
            }
        }

        foreach (var (nome, plano) in db.ControlPlans())
            File.WriteAllText(Path.Combine(dir, $"controle-{nome}.json"), plano);

        File.WriteAllText(Path.Combine(dir, "_plan-check.json"),
            JsonSerializer.Serialize(new { spec.Key, problems }, Json));

        Console.WriteLine(problems.Count == 0
            ? $"[{spec.Key}] planos: as 10 consultas usam o acesso esperado"
            : $"[{spec.Key}] planos: {problems.Count} de 10 consultas com acesso inesperado");
    }

    // =========================================================================
    //  Portao de correcao entre as duas engines
    //
    //  As duas engines de pe ao mesmo tempo, de proposito: aqui nao se mede
    //  tempo, so correcao, entao disputa de CPU e irrelevante. E tem de rodar
    //  ANTES de qualquer medicao -- um indice de expressao do PG nao usado por
    //  incompatibilidade de tipo faria a consulta devolver menos linhas e rodar
    //  mais rapido, e isso apareceria como vitoria.
    // =========================================================================

    public static bool VerifyBoth(Complexity level, int scale)
    {
        Console.WriteLine($"Portao de correcao: {level} com {scale:N0} documentos, " +
                          "as duas engines");

        var adapters = new Dictionary<Engine, IEngineAdapter>();
        try
        {
            foreach (var e in Settings.Engines)
            {
                var db = Open(e);
                adapters[e] = db;

                db.CreateSchema();
                foreach (string k in (string[])["id", "status_created", "city", "tags", "skus"])
                    db.CreateIndex(k);

                var gen = new DocGen(level);
                db.PrepareInsert(Settings.SetupBatchDocs);
                LoadDocs(db, gen, 0, scale, Settings.SetupBatchDocs, null);
                if (e == Engine.Postgres) Analyze(db);
                db.Flush();

                long n = db.CountDocs();
                if (n != scale)
                {
                    Console.Error.WriteLine($"  {e}: carregou {n:N0} de {scale:N0}");
                    return false;
                }
                Console.WriteLine($"  {e}: {n:N0} documentos, 5 indices");
            }

            // equivalencia de indice: se o GIN de SKUs e o {"items.sku":1}
            // divergirem, indexei coisas diferentes dos dois lados
            var pgEntries = adapters[Engine.Postgres].IndexEntryCounts();
            var moEntries = adapters[Engine.Mongo].IndexEntryCounts();

            bool ok = true;
            if (Verify.CompareIndexEntries(pgEntries, moEntries) is string ie)
            {
                Console.Error.WriteLine("  ! indices: " + ie);
                ok = false;
            }
            else
            {
                Console.WriteLine($"  indices equivalentes: tags {pgEntries["tags"]:N0}, " +
                                  $"skus {pgEntries["skus"]:N0} nos dois lados");
            }

            var args = QueryParams.Sample(level, scale, 3);

            foreach (var q in Queries.All)
            {
                bool qOk = true;
                for (int i = 0; i < args.Length; i++)
                {
                    var pg = adapters[Engine.Postgres].RunQuery(q, args[i]);
                    var mo = adapters[Engine.Mongo].RunQuery(q, args[i]);

                    if (Verify.Compare(q.Id, pg, mo) is Verify.Divergence d)
                    {
                        Console.Error.WriteLine($"  ! {d.Describe()}");
                        qOk = false;
                        ok = false;
                        break;
                    }
                }

                if (qOk)
                {
                    var pg = adapters[Engine.Postgres].RunQuery(q, args[0]);
                    Console.WriteLine($"  {q.Id}: {pg.Count:N0} linhas, identico nas duas " +
                                      $"({args.Length} conjuntos de parametros)");
                }
            }

            Console.WriteLine(ok
                ? "Portao de correcao: APROVADO. Pode medir."
                : "Portao de correcao: REPROVADO. Nenhuma medicao vale enquanto isto nao fechar.");
            return ok;
        }
        finally
        {
            foreach (var a in adapters.Values) a.Dispose();
        }
    }

    // =========================================================================
    //  utilitarios
    // =========================================================================

    /// Carrega documentos em lotes. A GERACAO fica fora da janela cronometrada:
    /// cada lote e materializado em memoria ANTES de o cronometro partir, nos dois
    /// lados.
    internal static int LoadDocs(IEngineAdapter db, DocGen gen, long from, long to,
                                int batchDocs, Sampler? sampler)
    {
        var batch = new List<string>(batchDocs);
        int batches = 0;

        for (long i = from; i < to; i += batchDocs)
        {
            batch.Clear();
            long end = Math.Min(i + batchDocs, to);
            for (long k = i; k < end; k++) batch.Add(gen.Generate(k));

            if (sampler is null)
            {
                db.InsertBatch(batch);
            }
            else
            {
                long t = sampler.Start();
                db.InsertBatch(batch);
                sampler.Stop(t);
            }
            batches++;
        }
        return batches;
    }

    private static void WriteJsonl(DocGen gen, int scale, string path)
    {
        using var w = new StreamWriter(path, false, new UTF8Encoding(false), 1 << 20);
        for (long i = 0; i < scale; i++) w.WriteLine(gen.Generate(i));
    }

    /// O autovacuum faria de todo modo; nao analisar handicaparia o PostgreSQL por
    /// motivo nao estrutural. Sem equivalente no MongoDB, que nao e planner por
    /// custo -- e a assimetria vai declarada na matriz de paridade.
    private static void Analyze(IEngineAdapter db)
    {
        if (db is PostgresAdapter pg) pg.Analyze();
    }

    private static void Write(CellResult r)
    {
        string dir = Path.Combine(ResultsDir, "raw");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, $"{r.Key}.json"), JsonSerializer.Serialize(r, Json));
    }

    /// Resumo legivel no stdout, para o orquestrador deixar rastro no log.
    private static void Summarize(CellResult r)
    {
        Console.WriteLine($"[{r.Key}] {r.WallSeconds:N1}s de parede");

        if (r.Counters is { Ops: > 0 } c)
        {
            Console.WriteLine(
                $"  Nivel A: {c.TotalPerOp:N1} us/op = {c.WorkPerOp:N1} de trabalho + " +
                $"{c.DurabilityPerOp:N1} de durabilidade  ({c.Ops:N0} ops)");
            if (c.LogBytes > 0 && r.DocsLoaded > 0)
                Console.WriteLine($"  log de escrita: {c.LogBytes / (double)r.DocsLoaded:N0} bytes/doc");
        }

        if (r.Cgroup is { Available: true } g && r.DocsLoaded > 0)
            Console.WriteLine(
                $"  Nivel C: {g.CpuSecondsPerThousand(r.DocsLoaded):N3} s de CPU por mil docs, " +
                $"{g.WriteBytesPerDoc(r.DocsLoaded):N0} bytes escritos/doc, " +
                $"pico de {g.MemoryPeak / 1024.0 / 1024:N0} MiB");

        if (r.Sizes is { } s && r.DocsLoaded > 0)
            Console.WriteLine(
                $"  disco: {s.TotalBytes / 1024.0 / 1024:N0} MiB " +
                $"({s.BytesPerDoc(r.DocsLoaded):N0} B/doc), indices " +
                $"{s.IndexBytes / 1024.0 / 1024:N0} MiB" +
                (s.CompressionRatio > 0 ? $", compressao {s.CompressionRatio:N2}x" : ""));

        if (r.Toast is { } t)
            Console.WriteLine($"  TOAST: {t.ChunksPerDoc:N2} chunks/doc, " +
                              $"{t.StoredAvgBytes:N0} B armazenados de {t.LogicalAvgBytes:N0} B logicos");

        foreach (var (name, win) in r.Concurrency)
        {
            r.QueryCounters.TryGetValue(name, out var qa);
            Console.WriteLine(
                $"  {name} com {win.Clients} cliente(s): {win.OpsPerSecond:N1} ops/s" +
                (win.DocsPerOp > 1 ? $" ({win.DocsPerSecond:N0} docs/s)" : "") +
                $", {win.Completed:N0} ops em {win.Seconds:N1}s" +
                (qa is { Ops: > 0 } ? $", servidor {qa.TotalPerOp:N0} us/op" : "") +
                $", cliente a {win.HarnessCpuFraction:P0} da CPU");
        }

        foreach (string w in r.Warnings) Console.WriteLine("  ! " + w);
    }
}
