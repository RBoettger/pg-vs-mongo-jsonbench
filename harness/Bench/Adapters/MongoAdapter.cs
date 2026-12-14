using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Bench;

public sealed class MongoAdapter : IEngineAdapter
{
    public Engine Engine => Engine.Mongo;
    public string ServerVersion { get; private set; } = "";

    private MongoClient _client = null!;
    private IMongoDatabase _db = null!;
    private IMongoCollection<BsonDocument> _coll = null!;

    private const string CollName = "docs";

    private readonly InsertManyOptions _batchOpts = new()
    {
        // Um insert_many nao e atomico entre documentos em nenhum modo, enquanto
        // o INSERT multi-linha do PG e uma transacao atomica: o PostgreSQL faz
        // estritamente MAIS trabalho. Com IsOrdered=false o Mongo fica no seu
        // caminho mais rapido, e a diferenca vai declarada em
        // docs/ameacas-a-validade.md em vez de disfarcada.
        IsOrdered = false,
        BypassDocumentValidation = true
    };

    private static string Env(string k, string fallback) =>
        Environment.GetEnvironmentVariable(k) is { Length: > 0 } v ? v : fallback;

    private static string Host => Env("MONGO_HOST", "mongo");
    private static string Port => Env("MONGO_PORT_INTERNAL", "27017");
    private static string DbName => Env("BENCH_DB", "bench");

    public void Connect()
    {
        var settings = MongoClientSettings.FromConnectionString(
            $"mongodb://{Host}:{Port}/?directConnection=true");

        // PARIDADE DE DURABILIDADE: {w:1, j:true} e o par do synchronous_commit=on
        // + fsync=on do PostgreSQL. O commit so confirma depois do fsync do
        // journal, exatamente como o PG so confirma depois do fsync do WAL.
        settings.WriteConcern = Settings.Durability == DurabilityProfile.Durable
            ? new WriteConcern(w: 1, journal: true)
            : new WriteConcern(w: 1, journal: false);

        settings.ReadConcern = ReadConcern.Local;
        settings.ReadPreference = ReadPreference.Primary;
        settings.MaxConnectionPoolSize = 100;     // paridade com max_connections = 100
        settings.MinConnectionPoolSize = 1;
        settings.RetryWrites = false;             // um retry silencioso falsearia a latencia
        settings.RetryReads = false;
        settings.ServerSelectionTimeout = TimeSpan.FromSeconds(30);
        settings.SocketTimeout = TimeSpan.Zero;   // sem teto: Q10 em L3@500k leva minutos
        settings.ApplicationName = "jsonbench";

        _client = new MongoClient(settings);
        _db = _client.GetDatabase(DbName);
        _coll = _db.GetCollection<BsonDocument>(CollName);

        var build = _db.RunCommand<BsonDocument>(new BsonDocument("buildInfo", 1));
        ServerVersion = build.GetValue("version", "").AsString;

        CheckBatchLimits();
    }

    /// CONFERENCIA OBRIGATORIA. Um lote de 1000 documentos de 64 KB sao 64 MB,
    /// acima do limite de 48 MB de mensagem: o driver DIVIDIRIA o lote em
    /// silencio e a paridade de "um comando de rede por lote" morreria sem aviso
    /// nenhum. Os tamanhos de lote por nivel existem exatamente para isso, mas o
    /// limite e do servidor e tem de ser lido dele, nao presumido.
    private void CheckBatchLimits()
    {
        var hello = _db.RunCommand<BsonDocument>(new BsonDocument("hello", 1));
        int maxWrite = hello.GetValue("maxWriteBatchSize", 100_000).ToInt32();
        int maxMsg = hello.GetValue("maxMessageSizeBytes", 48_000_000).ToInt32();

        foreach (var spec in ComplexitySpec.All)
        {
            long worst = (long)spec.BatchDocs * spec.MaxBytes;
            if (spec.BatchDocs > maxWrite)
                throw new InvalidOperationException(
                    $"{spec.Level}: lote de {spec.BatchDocs} documentos excede " +
                    $"maxWriteBatchSize={maxWrite}");

            // margem de 20% para o envelope do comando e o overhead do BSON
            if (worst * 1.2 > maxMsg)
                throw new InvalidOperationException(
                    $"{spec.Level}: pior caso de lote sao {worst / 1024.0 / 1024.0:N1} MiB " +
                    $"contra maxMessageSizeBytes={maxMsg / 1024 / 1024} MiB. O driver " +
                    "dividiria o lote em silencio e a paridade de um comando por " +
                    "lote morreria sem aviso. Reduzir BatchDocs deste nivel.");
        }
    }

    // ---- esquema -------------------------------------------------------------

    public void CreateSchema()
    {
        _db.DropCollection(CollName);
        _db.CreateCollection(CollName);
        _coll = _db.GetCollection<BsonDocument>(CollName);
    }

    public double CreateIndex(string key)
    {
        // O indice _id e automatico e unico no MongoDB: nao ha o que construir, e
        // o tempo e zero por construcao. O par no PostgreSQL (docs_id_uk) PRECISA
        // ser construido, e esse custo aparece na comparacao -- e um fato
        // estrutural, nao um artefato do harness.
        if (key == "id") return 0.0;

        var keys = key switch
        {
            "status_created" => new BsonDocument { { "status", 1 }, { "created_at", 1 } },
            "city" => new BsonDocument("customer.address.city", 1),
            "tags" => new BsonDocument("tags", 1),
            "skus" => new BsonDocument("items.sku", 1),
            _ => throw new ArgumentException($"indice desconhecido: {key}", nameof(key))
        };

        var sw = Stopwatch.StartNew();
        _coll.Indexes.CreateOne(new CreateIndexModel<BsonDocument>(keys));
        sw.Stop();
        return sw.Elapsed.TotalSeconds;
    }

    /// Contagem DERIVADA DOS DADOS, igual ao bench_index_entries() do PostgreSQL.
    ///
    /// E de proposito: ler o numero de chaves de dentro do B-tree do WiredTiger e
    /// do GIN daria duas definicoes diferentes de "entrada". Calculando dos dados
    /// com a mesma expressao nos dois lados, a pergunta respondida e a certa --
    /// "os dois indices indexam a mesma coisa?" -- em vez de comparar
    /// contabilidade interna de estruturas diferentes.
    public IReadOnlyDictionary<string, long> IndexEntryCounts()
    {
        var pipeline = new[]
        {
            new BsonDocument("$group", new BsonDocument
            {
                { "_id", BsonNull.Value },
                { "docs", new BsonDocument("$sum", 1) },
                { "tags", new BsonDocument("$sum",
                    new BsonDocument("$size", new BsonDocument("$ifNull",
                        new BsonArray { "$tags", new BsonArray() }))) },
                { "skus", new BsonDocument("$sum",
                    new BsonDocument("$size", new BsonDocument("$ifNull",
                        new BsonArray { "$items", new BsonArray() }))) }
            })
        };

        var row = _coll.Aggregate<BsonDocument>(pipeline).FirstOrDefault();
        if (row is null) return new Dictionary<string, long>(StringComparer.Ordinal);

        long docs = row.GetValue("docs", 0).ToInt64();
        return new Dictionary<string, long>(StringComparer.Ordinal)
        {
            ["id"] = docs,
            ["status_created"] = docs,
            ["city"] = docs,
            ["tags"] = row.GetValue("tags", 0).ToInt64(),
            ["skus"] = row.GetValue("skus", 0).ToInt64()
        };
    }

    // ---- cargas --------------------------------------------------------------

    private List<BsonDocument> _batchBuf = [];

    public void PrepareInsert(int batchDocs)
    {
        // Lista alocada UMA vez com a capacidade final: zero realocacao por lote.
        if (_batchBuf.Capacity < batchDocs) _batchBuf = new List<BsonDocument>(batchDocs);
    }

    public void InsertOne(string json) => _coll.InsertOne(BsonDocument.Parse(json));

    public void InsertBatch(IReadOnlyList<string> batch)
    {
        _batchBuf.Clear();
        // O parse acontece ANTES de qualquer cronometragem, do lado de fora da
        // janela medida -- como no PG, onde a string crua tambem e preparada
        // antes. O que se mede e o comando, nao a construcao do payload.
        for (int i = 0; i < batch.Count; i++) _batchBuf.Add(BsonDocument.Parse(batch[i]));
        _coll.InsertMany(_batchBuf, _batchOpts);
    }

    /// mongoimport: o caminho real de bulk load do MongoDB. Binario externo,
    /// instalado na imagem do harness.
    public void BulkLoad(string jsonlPath)
    {
        string wc = Settings.Durability == DurabilityProfile.Durable
            ? "{w:1,j:true}" : "{w:1,j:false}";

        var psi = new ProcessStartInfo("mongoimport")
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false
        };
        psi.ArgumentList.Add($"--uri=mongodb://{Host}:{Port}/{DbName}?directConnection=true");
        psi.ArgumentList.Add($"--collection={CollName}");
        psi.ArgumentList.Add($"--file={jsonlPath}");
        psi.ArgumentList.Add("--type=json");
        // Um worker: paridade com o cliente unico do PG e com o COPY de uma
        // sessao so. O default do mongoimport e 1 por nucleo, o que daria ao
        // Mongo 4 fluxos de insercao contra 1 do PostgreSQL.
        psi.ArgumentList.Add("--numInsertionWorkers=1");
        psi.ArgumentList.Add($"--writeConcern={wc}");
        psi.ArgumentList.Add("--maintainInsertionOrder");

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException("mongoimport nao iniciou");

        string err = proc.StandardError.ReadToEnd();
        proc.WaitForExit();

        if (proc.ExitCode != 0)
            throw new InvalidOperationException(
                $"mongoimport falhou com codigo {proc.ExitCode}: {err}");
    }

    public long CountDocs() => _coll.CountDocuments(FilterDefinition<BsonDocument>.Empty);

    // ---- medicao -------------------------------------------------------------

    /// O MongoDB nao tem reset de contador equivalente ao
    /// pg_stat_statements_reset(): opLatencies e wiredTiger.log acumulam desde o
    /// inicio do processo. Nao e problema aqui, porque o DELTA entre dois
    /// snapshots e o que se usa, e o container nasce novo por celula. O que esta
    /// linha garante e so que o snapshot inicial seja tomado no lugar certo.
    public void ResetCounters() { /* nada a zerar: o delta resolve */ }

    public CounterSnapshot TakeCounters(CounterScope scope)
    {
        // UMA chamada so: serverStatus, que traz opLatencies (latencia por tipo de
        // operacao) e wiredTiger. NAO se usa $collStats.latencyStats, por dois
        // motivos MEDIDOS no MongoDB 8.3.18:
        //
        //  1. Ele SUB-REGISTRA AGREGACOES. Um $match + $count sobre 100 000
        //     documentos levou 30 ms (relogio; o explain diz executionTimeMillis=30,
        //     docsExamined=100000), mas o latencyStats registrou 154 us. O
        //     serverStatus().opLatencies registrou 27 741 us. Sete das dez consultas
        //     do catalogo sao agregacoes: com o latencyStats o Mongo parecia ~2000x
        //     mais rapido que o PostgreSQL numa varredura completa -- um numero
        //     absurdo que so apareceu ao olhar a ordem de grandeza.
        //  2. Devolve a chave `ns` DUAS VEZES no nivel superior quando latencyStats
        //     e pedido, e o BsonDocument rejeita chave duplicada.
        //
        // As agregacoes caem no bucket `reads` do opLatencies (a suposicao anterior,
        // de que cairiam em `commands`, nunca foi verdadeira). O proprio serverStatus
        // cai em `commands`, entao a instrumentacao NAO contamina reads nem writes.
        var server = _db.RunCommand<BsonDocument>(new BsonDocument("serverStatus", 1));

        if (!server.TryGetValue("opLatencies", out var opLatValue) || !opLatValue.IsBsonDocument)
            throw new InvalidOperationException(
                "serverStatus sem opLatencies: sem ele nao ha tempo de engine no Mongo");
        var latency = opLatValue.AsBsonDocument;

        (double micros, long ops) Bucket(string name)
        {
            if (!latency.TryGetValue(name, out var v) || !v.IsBsonDocument) return (0, 0);
            var d = v.AsBsonDocument;
            return (d.GetValue("latency", 0).ToDouble(), d.GetValue("ops", 0).ToInt64());
        }

        var reads = Bucket("reads");
        var writes = Bucket("writes");
        var commands = Bucket("commands");

        var wt = server.GetValue("wiredTiger", new BsonDocument()).AsBsonDocument;
        var log = wt.GetValue("log", new BsonDocument()).AsBsonDocument;
        var cache = wt.GetValue("cache", new BsonDocument()).AsBsonDocument;

        double Wt(BsonDocument d, string k) => d.TryGetValue(k, out var v) ? v.ToDouble() : 0;

        // ESPERA DE DURABILIDADE do lado do Mongo, o par do pg_stat_io.
        //
        // ESCOPO: este contador e GLOBAL entre as threads do WiredTiger -- inclui o
        // flusher de journal em segundo plano e as trocas de arquivo de journal,
        // nao so o j:true dos nossos inserts. Medido (10k documentos, lotes de
        // 1000 / 500 / 200): 1,20 / 1,45 / 1,64 syncs por lote (esperado: 1) e
        // sync/latencia de 57% / 84% / 103% -- e, repetindo as MESMAS celulas,
        // 116% em L1 e 208% em L3. Logo ele SUPERESTIMA a espera atribuivel as
        // nossas escritas por uma margem INSTAVEL: a divisao trabalho/durabilidade
        // do Mongo NAO e mensuravel com contadores nativos, e so o TOTAL
        // (opLatencies) e exato e reportado. Ver CounterSnapshot.WithDurabilityCapped.
        //
        // No PostgreSQL isto nao acontece: o pg_stat_io separa por backend_type, e o
        // walwriter (15 fsyncs, 426 ms em L3) fica fora da conta.
        double syncMicros = Wt(log, "log sync time duration (usecs)");
        long syncOps = (long)Wt(log, "log sync operations");

        double totalMicros;
        long ops;
        switch (scope)
        {
            case CounterScope.Insert:
                (totalMicros, ops) = writes;
                break;

            case CounterScope.Query:
                // So `reads`: find, getMore e aggregate caem todos ali no opLatencies
                // (medido). `commands` fica de fora de proposito -- e onde caem o
                // serverStatus e os outros comandos da PROPRIA instrumentacao.
                totalMicros = reads.micros;
                ops = reads.ops;
                break;

            default:
                totalMicros = reads.micros + writes.micros + commands.micros;
                ops = reads.ops + writes.ops + commands.ops;
                break;
        }

        // A espera de journal so e atribuivel ao escopo de ESCRITA. Numa fase de
        // leitura nao ha commit, entao subtrair sync de uma consulta misturaria
        // contadores de fases diferentes.
        double durability = scope == CounterScope.Insert ? syncMicros : 0;

        var extra = new Dictionary<string, double>(StringComparer.Ordinal)
        {
            ["lat_reads_us"] = reads.micros,
            ["lat_reads_ops"] = reads.ops,
            ["lat_writes_us"] = writes.micros,
            ["lat_writes_ops"] = writes.ops,
            ["lat_commands_us"] = commands.micros,
            ["lat_commands_ops"] = commands.ops,
            ["log_sync_us"] = syncMicros,
            ["log_sync_ops"] = syncOps,
            ["log_write_ops"] = Wt(log, "log write operations"),
            ["log_bytes_written"] = Wt(log, "log bytes written"),
            ["log_bytes_payload"] = Wt(log, "log bytes of payload data"),
            ["log_max_consecutive_sync"] = Wt(log, "maximum log file size"),
            // Eviction: o par do comportamento de checkpoint do PostgreSQL. A
            // paridade de checkpoint quebra em L2/L3 por motivo declarado, e
            // sao estes contadores que mostram o comportamento de flush do WT.
            ["cache_pages_read"] = Wt(cache, "pages read into cache"),
            ["cache_pages_written"] = Wt(cache, "pages written from cache"),
            ["cache_pages_requested"] = Wt(cache, "pages requested from the cache"),
            ["cache_bytes_inuse"] = Wt(cache, "bytes currently in the cache"),
            ["cache_evict_pages"] = Wt(cache, "pages evicted by application threads"),
            ["cache_dirty_bytes"] = Wt(cache, "tracked dirty bytes in the cache")
        };

        return new CounterSnapshot
        {
            Engine = Engine.Mongo,
            // No MongoDB o TOTAL e nativo e o TRABALHO e derivado -- o oposto do
            // PostgreSQL, onde o trabalho e nativo e o total e a soma. Dai a
            // conferencia cruzada: aqui o trabalho nao pode dar negativo.
            WorkMicros = totalMicros - durability,
            PlanMicros = 0,   // sem contador de tempo de planejamento comparavel
            DurabilityMicros = durability,
            Ops = ops,
            DurabilityOps = scope == CounterScope.Insert ? syncOps : 0,
            LogBytes = (long)Wt(log, "log bytes written"),
            LogRecords = (long)Wt(log, "log write operations"),
            BlocksRead = (long)Wt(cache, "pages read into cache"),
            BlocksHit = (long)Math.Max(0,
                Wt(cache, "pages requested from the cache") - Wt(cache, "pages read into cache")),
            Extra = extra
        };
    }

    /// fsync administrativo: o par do CHECKPOINT do PostgreSQL. Sem isto, parte
    /// dos dados ainda esta no cache do WiredTiger e a leitura de tamanho e ruido.
    public void Flush() =>
        _client.GetDatabase("admin").RunCommand<BsonDocument>(
            new BsonDocument { { "fsync", 1 }, { "lock", false } });

    public SizeSnapshot Sizes()
    {
        var s = _db.RunCommand<BsonDocument>(new BsonDocument
        {
            { "collStats", CollName },
            { "scale", 1 }          // bytes, para nao arredondar em KB
        });

        var perIndex = new Dictionary<string, long>(StringComparer.Ordinal);
        if (s.TryGetValue("indexSizes", out var isz) && isz.IsBsonDocument)
            foreach (var e in isz.AsBsonDocument)
                perIndex[NormalizeIndexKey(e.Name)] = e.Value.ToInt64();

        long data = s.GetValue("storageSize", 0).ToInt64();
        long logical = s.GetValue("size", 0).ToInt64();
        long idx = s.GetValue("totalIndexSize", 0).ToInt64();

        return new SizeSnapshot
        {
            Engine = Engine.Mongo,
            DataBytes = data,
            LogicalBytes = logical,
            IndexBytes = idx,
            TotalBytes = data + idx,
            PerIndex = perIndex,
            PerObject = new Dictionary<string, long>(StringComparer.Ordinal)
            {
                ["storageSize"] = data,
                ["size"] = logical,
                ["totalIndexSize"] = idx,
                ["freeStorageSize"] = s.GetValue("freeStorageSize", 0).ToInt64(),
                ["count"] = s.GetValue("count", 0).ToInt64(),
                ["avgObjSize"] = s.GetValue("avgObjSize", 0).ToInt64()
            }
        };
    }

    private static string NormalizeIndexKey(string mongoName) => mongoName switch
    {
        "_id_" => "id",
        "status_1_created_at_1" => "status_created",
        "customer.address.city_1" => "city",
        "tags_1" => "tags",
        "items.sku_1" => "skus",
        _ => mongoName
    };

    /// Sem equivalente: no MongoDB o documento e sempre contiguo dentro do bloco
    /// comprimido do WiredTiger, nao existe armazenamento out-of-line por
    /// atributo. A ausencia e justamente a diferenca arquitetural que o eixo de
    /// complexidade existe para medir.
    public ToastRegime? Toast() => null;

    // ---- consultas -----------------------------------------------------------

    public QueryOutcome RunQuery(QuerySpec q, QueryArgs args)
    {
        switch (q.Mongo(args))
        {
            case MongoCount c:
            {
                // Pipeline EXPLICITO de $match + $count em vez de CountDocuments.
                // E o que o CountDocuments faz por dentro, mas escrito aqui o
                // mesmo pipeline vai para a execucao E para o explain -- com o
                // helper, o plano auditado poderia nao ser o plano executado.
                var row = _coll.Aggregate<BsonDocument>(CountPipeline(c.Filter)).FirstOrDefault();
                return new QueryOutcome(row?.GetValue("n", 0).ToInt64() ?? 0, null);
            }

            case MongoFind f:
            {
                var find = _coll.Find(f.Filter);
                if (f.Projection is not null) find = find.Project<BsonDocument>(f.Projection);
                if (f.Sort is not null) find = find.Sort(f.Sort);
                if (f.Limit is int lim)
                {
                    find = find.Limit(lim);

                    // batchSize = limit, de proposito. Sem isso o servidor devolve 101
                    // documentos no find e o resto em getMore: a Q9 (limit 1000) vira
                    // DUAS operacoes no opLatencies e dois round trips, contra uma
                    // unica instrucao no lado do PostgreSQL. Foi o que a conferencia de
                    // contagem acusou: "servidor contou 62 operacoes, harness emitiu 30".
                    find.Options.BatchSize = lim;
                }

                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                long rows = 0;
                var buf = new StringBuilder(128);

                using var cursor = find.ToCursor();
                while (cursor.MoveNext())
                    foreach (var doc in cursor.Current)
                    {
                        rows++;
                        buf.Clear();
                        // CONTRATO DE CONSUMO: o mesmo campo escalar que o lado do
                        // PostgreSQL extrai do jsonb depois do parse completo.
                        buf.Append(doc.GetValue("_id", BsonNull.Value).ToString());

                        // Projecao (Q9): as outras colunas entram no checksum na
                        // MESMA ordem em que o SQL as projeta, senao os dois
                        // checksums nunca baterao.
                        if (f.Projection is not null)
                        {
                            buf.Append('|').Append(Path(doc, "customer", "name"));
                            buf.Append('|').Append(Scalar(doc, "status"));
                            buf.Append('|').Append(Scalar(doc, "total_cents"));
                        }

                        buf.Append('\n');
                        sha.AppendData(Encoding.UTF8.GetBytes(buf.ToString()));
                    }

                return new QueryOutcome(rows,
                    Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant());
            }

            case MongoAggregate a:
            {
                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                long rows = 0;
                var buf = new StringBuilder(128);

                // allowDiskUse na paridade com o work_mem do PostgreSQL: os dois
                // derramam para disco em vez de abortar quando o estagio passa de
                // 100 MB. Com 6 e 12 grupos nas agregacoes do catalogo, nenhum dos
                // dois deve derramar -- mas abortar de um lado e derramar do outro
                // seria assimetria de configuracao.
                using var cursor = _coll.Aggregate<BsonDocument>(a.Pipeline,
                    new AggregateOptions { AllowDiskUse = true });

                while (cursor.MoveNext())
                    foreach (var doc in cursor.Current)
                    {
                        rows++;
                        buf.Clear();
                        bool first = true;
                        foreach (var e in doc)
                        {
                            if (!first) buf.Append('|');
                            first = false;
                            buf.Append(e.Value.IsBsonNull ? "" : e.Value.ToString());
                        }
                        buf.Append('\n');
                        sha.AppendData(Encoding.UTF8.GetBytes(buf.ToString()));
                    }

                return new QueryOutcome(rows,
                    Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant());
            }

            default:
                throw new NotSupportedException($"operacao nao suportada em {q.Id}");
        }
    }

    private static BsonDocument[] CountPipeline(BsonDocument filter) =>
    [
        new BsonDocument("$match", filter),
        new BsonDocument("$count", "n")
    ];

    private static string Scalar(BsonDocument d, string key) =>
        d.TryGetValue(key, out var v) && !v.IsBsonNull ? v.ToString()! : "";

    private static string Path(BsonDocument d, string a, string b) =>
        d.TryGetValue(a, out var v) && v.IsBsonDocument ? Scalar(v.AsBsonDocument, b) : "";

    public string Explain(QuerySpec q, QueryArgs args)
    {
        BsonDocument inner = q.Mongo(args) switch
        {
            MongoCount c => new BsonDocument
            {
                { "aggregate", CollName },
                { "pipeline", new BsonArray(CountPipeline(c.Filter)) },
                { "cursor", new BsonDocument() }
            },
            MongoAggregate a => new BsonDocument
            {
                { "aggregate", CollName },
                { "pipeline", new BsonArray(a.Pipeline) },
                { "cursor", new BsonDocument() },
                { "allowDiskUse", true }
            },
            MongoFind f => BuildFind(f),
            _ => throw new NotSupportedException(q.Id)
        };

        var cmd = new BsonDocument
        {
            { "explain", inner },
            { "verbosity", "executionStats" }
        };

        return _db.RunCommand<BsonDocument>(cmd).ToJson();
    }

    public void SetDurable(bool duravel) =>
        _coll = _coll.WithWriteConcern(new WriteConcern(w: 1, journal: duravel));

    public void IndiceQ3(bool comId)
    {
        var chaves = new BsonDocument { { "status", 1 }, { "created_at", 1 } };
        if (comId) chaves.Add("_id", 1);
        _coll.Indexes.DropOne(comId ? "status_1_created_at_1" : "status_1_created_at_1__id_1");
        _coll.Indexes.CreateOne(new CreateIndexModel<BsonDocument>(chaves));
    }

    public BsonDocument WiredTiger() =>
        _db.RunCommand<BsonDocument>(new BsonDocument("serverStatus", 1))["wiredTiger"].AsBsonDocument;

    public IReadOnlyList<string> CapturePlans(Action run)
    {
        void Perfil(int nivel) => _db.RunCommand<BsonDocument>(new BsonDocument("profile", nivel));

        Perfil(0);
        _db.DropCollection("system.profile");
        _db.CreateCollection("system.profile",
            new CreateCollectionOptions { Capped = true, MaxSize = 64L << 20 });
        Perfil(2);
        try { run(); }
        finally { Perfil(0); }

        string ns = _db.DatabaseNamespace.DatabaseName + "." + CollName;
        return _db.GetCollection<BsonDocument>("system.profile")
            .Find(new BsonDocument("ns", ns)).Sort(new BsonDocument("ts", 1)).ToList()
            .Select(d => d.ToJson(new MongoDB.Bson.IO.JsonWriterSettings
            {
                OutputMode = MongoDB.Bson.IO.JsonOutputMode.RelaxedExtendedJson
            })).ToList();
    }

    public IReadOnlyDictionary<string, string> ControlPlans() => new Dictionary<string, string>();

    private static BsonDocument BuildFind(MongoFind f)
    {
        var d = new BsonDocument { { "find", CollName }, { "filter", f.Filter } };
        if (f.Projection is not null) d.Add("projection", f.Projection);
        if (f.Sort is not null) d.Add("sort", f.Sort);
        if (f.Limit is int lim) d.Add("limit", lim);
        return d;
    }

    // ---- auditoria -----------------------------------------------------------

    public string CaptureEffectiveConfig()
    {
        var admin = _client.GetDatabase("admin");

        BsonDocument Run(BsonDocument cmd)
        {
            try { return admin.RunCommand<BsonDocument>(cmd); }
            catch (MongoCommandException ex)
            {
                return new BsonDocument { { "error", ex.Message } };
            }
        }

        var dump = new BsonDocument
        {
            { "getParameter", Run(new BsonDocument { { "getParameter", "*" } }) },
            { "getCmdLineOpts", Run(new BsonDocument("getCmdLineOpts", 1)) },
            { "buildInfo", Run(new BsonDocument("buildInfo", 1)) },
            { "hostInfo", Run(new BsonDocument("hostInfo", 1)) },
            { "serverStatus_wiredTiger",
                Run(new BsonDocument("serverStatus", 1))
                    .GetValue("wiredTiger", new BsonDocument()) }
        };

        return dump.ToJson(new MongoDB.Bson.IO.JsonWriterSettings
        {
            Indent = true,
            OutputMode = MongoDB.Bson.IO.JsonOutputMode.RelaxedExtendedJson
        });
    }

    public void Dispose() => _client?.Dispose();
}
