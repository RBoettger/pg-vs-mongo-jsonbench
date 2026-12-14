using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Bench;

/// Metadados da rodada. O que nao e visivel de dentro do container do harness
/// (digest de imagem, kernel, modelo de CPU) chega por variavel de ambiente,
/// preenchida pelo orquestrador que roda na distro WSL.
public sealed record RunMetadata
{
    public string StartedUtc { get; init; } = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
    public int Pass { get; init; }
    public string HostName { get; init; } = "";
    public string Kernel { get; init; } = "";
    public string CpuModel { get; init; } = "";
    public int HarnessCpus { get; init; }
    public string PgImage { get; init; } = "";
    public string PgDigest { get; init; } = "";
    public string MongoImage { get; init; } = "";
    public string MongoDigest { get; init; } = "";
    public string WslConfig { get; init; } = "";
    public string DbCgroup { get; init; } = "";
    public string Runtime { get; init; } = "";
    public string DurabilityProfile { get; init; } = "";

    /// Modo de GC em vigor. Entra nos metadados porque o Nivel D depende dele: um
    /// relatorio que mostra percentis de cliente precisa dizer sob que GC foram
    /// medidos.
    public bool ServerGc { get; init; }
    public bool ConcurrentGc { get; init; }

    public static RunMetadata Collect() => new()
    {
        Pass = int.TryParse(E("BENCH_PASS"), out int p) ? p : 1,
        HostName = E("BENCH_HOSTNAME"),
        Kernel = E("BENCH_KERNEL"),
        CpuModel = E("BENCH_CPU_MODEL"),
        HarnessCpus = Environment.ProcessorCount,
        PgImage = E("BENCH_PG_IMAGE"),
        PgDigest = E("BENCH_PG_DIGEST"),
        MongoImage = E("BENCH_MONGO_IMAGE"),
        MongoDigest = E("BENCH_MONGO_DIGEST"),
        WslConfig = E("BENCH_WSLCONFIG"),
        DbCgroup = Cgroups.ScopePath ?? "",
        Runtime = RuntimeInformation.FrameworkDescription + " / " +
                  RuntimeInformation.RuntimeIdentifier,
        DurabilityProfile = Settings.Durability.ToString(),
        ServerGc = System.Runtime.GCSettings.IsServerGC,
        ConcurrentGc = !string.Equals(E("DOTNET_gcConcurrent"), "0", StringComparison.Ordinal)
    };

    private static string E(string k) => Environment.GetEnvironmentVariable(k) ?? "";
}

/// =============================================================================
///  PROVA DE PARIDADE.
///
///  A captura da configuracao efetiva sustenta a afirmacao central do projeto --
///  que nenhuma das duas engines ganha ou perde por configuracao desigual. Mas um
///  dump de 400 linhas de pg_settings anexado ao resultado nao prova nada se
///  ninguem o conferir.
///
///  Entao a matriz de paridade esta codificada aqui e e CONFERIDA a cada celula.
///  Duas coisas por linha:
///
///    1. O valor e o esperado.
///    2. `source` NAO e 'default'.
///
///  A segunda e a que pega o erro de verdade. Um `shared_buffers` com o valor
///  certo mas `source='default'` significa que o arquivo de configuracao nao
///  esta em vigor e que acertamos por coincidencia -- e na proxima linha da
///  matriz a coincidencia nao se repete. Foi exatamente assim que o default de
///  128 MB contra ~1,5 GB do WiredTiger entrou na lista de assimetrias graves.
/// =============================================================================
public static class Capture
{
    /// Valores esperados de pg_settings.setting, JA na unidade que a view usa.
    /// A unidade vai no comentario porque e onde o erro se esconde:
    /// shared_buffers e reportado em blocos de 8 kB, nao em bytes.
    private static readonly (string Name, string Expected, string Note)[] PgExpected =
    [
        // ---- memoria: a assimetria mais grave da bancada ---------------------
        ("shared_buffers",                 "131072", "1GB em blocos de 8kB; o default seria 16384 (128MB)"),
        ("effective_cache_size",           "393216", "3GB em blocos de 8kB"),
        ("work_mem",                       "102400", "100MB em kB; par dos 100MB por estagio do Mongo"),
        ("hash_mem_multiplier",                 "1", "default 2.0 daria 200MB aos nos de hash"),
        ("maintenance_work_mem",           "524288", "512MB em kB; par do maxIndexBuildMemoryUsageMegabytes"),

        // ---- durabilidade ----------------------------------------------------
        ("fsync",                              "on", "par do journal do WiredTiger"),
        ("synchronous_commit",                 "on", "par do writeConcern j:true"),
        ("full_page_writes",                   "on", ""),

        // ---- WAL -------------------------------------------------------------
        ("wal_level",                     "minimal", "default replica escreveria WAL extra sem contrapartida"),
        ("max_wal_senders",                     "0", ""),
        ("archive_mode",                      "off", ""),
        ("wal_compression",                   "lz4", "o journal do WiredTiger e comprimido por padrao"),
        ("checkpoint_timeout",                 "60", "s; o checkpoint do WT e fixo em 60s"),
        ("checkpoint_completion_target",      "0.9", ""),
        ("max_wal_size",                    "16384", "16GB em MB"),

        // ---- compressao ------------------------------------------------------
        ("default_toast_compression",         "lz4", "lz4 e snappy sao da mesma geracao; pglz seria mais lento"),

        // ---- planner ---------------------------------------------------------
        ("random_page_cost",                  "1.1", "default 4.0 pressupoe disco mecanico"),
        ("effective_io_concurrency",          "200", ""),
        ("max_parallel_workers_per_gather",     "0", "o Mongo nao tem paralelismo intra-consulta"),
        ("max_parallel_maintenance_workers",    "0", ""),

        // ---- instrumentacao --------------------------------------------------
        ("track_io_timing",                    "on", "diagnostico: tempo de I/O dos arquivos de dados"),
        ("track_wal_io_timing",                "on", "e o que torna a espera de fsync do WAL mensuravel: sem ele o pg_stat_io conta os fsyncs mas fsync_time fica 0"),
        ("track_counts",                       "on", ""),
        ("pg_stat_statements.track",          "all", ""),
        ("pg_stat_statements.track_planning",  "on", ""),
        ("pg_stat_statements.track_utility",   "on", "sem isto o COPY do W3 nao seria contado"),

        // ---- conexoes e locale ----------------------------------------------
        ("max_connections",                   "100", "par do maxPoolSize"),
        ("TimeZone",                          "UTC", "nome com maiusculas no pg_settings, como DateStyle e IntervalStyle"),
        ("lc_messages",                         "C", ""),
        ("lc_numeric",                          "C", ""),
        ("lc_time",                             "C", ""),

        // ---- manutencao ------------------------------------------------------
        ("autovacuum",                         "on", "par das threads de eviction do WT")
    ];

    /// Valores esperados do Mongo, por caminho dentro do dump. Os de setParameter
    /// vem do getParameter; os de storage, do getCmdLineOpts.
    private static readonly (string Path, string Expected, string Note)[] MongoExpected =
    [
        ("getParameter.maxIndexBuildMemoryUsageMegabytes",            "512", "par do maintenance_work_mem"),
        ("getParameter.internalDocumentSourceGroupMaxMemoryBytes","104857600", "par do work_mem"),
        ("getParameter.internalQueryMaxBlockingSortMemoryUsageBytes","104857600", "par do work_mem"),
        ("getParameter.diagnosticDataCollectionEnabled",             "true", "FTDC e passivo"),
        ("getCmdLineOpts.parsed.storage.wiredTiger.engineConfig.cacheSizeGB", "1", "par do shared_buffers"),
        ("getCmdLineOpts.parsed.storage.wiredTiger.engineConfig.journalCompressor", "snappy", "par do wal_compression"),
        ("getCmdLineOpts.parsed.storage.wiredTiger.collectionConfig.blockCompressor", "snappy", "par do default_toast_compression"),
        ("getCmdLineOpts.parsed.operationProfiling.mode",             "off", "o profiler escreve um documento por operacao")
    ];

    public sealed record ParityProblem(string Name, string Expected, string Actual, string Source, string Note)
    {
        public string Describe() =>
            Source == "default"
                ? $"{Name}: valor '{Actual}' veio do DEFAULT, nao do arquivo de " +
                  $"configuracao. Mesmo que o valor esteja certo, a configuracao nao " +
                  $"esta em vigor e o acerto e coincidencia." +
                  (Note.Length > 0 ? $" ({Note})" : "")
                : $"{Name}: esperado '{Expected}', encontrado '{Actual}' " +
                  $"(source={Source})." + (Note.Length > 0 ? $" {Note}" : "");
    }

    /// Confere o dump de pg_settings contra a matriz. Lista vazia = paridade
    /// provada do lado do PostgreSQL.
    public static List<ParityProblem> CheckPostgres(string pgSettingsJson)
    {
        var problems = new List<ParityProblem>();
        using var doc = JsonDocument.Parse(pgSettingsJson);
        // OrdinalIgnoreCase de proposito: o proprio PostgreSQL trata nome de GUC
        // sem distinguir caixa (SET timezone == SET TimeZone), e alguns nomes vem
        // com maiusculas do pg_settings (TimeZone, DateStyle, IntervalStyle). Com
        // comparacao Ordinal, "timezone" dava "<ausente>" e abortava toda celula.

        var byName = new Dictionary<string, (string Setting, string Source)>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in doc.RootElement.EnumerateArray())
        {
            string name = row.GetProperty("name").GetString() ?? "";
            byName[name] = (
                row.GetProperty("setting").GetString() ?? "",
                row.TryGetProperty("source", out var s) ? s.GetString() ?? "" : "");
        }

        foreach (var (name, expected, note) in PgExpected)
        {
            if (!byName.TryGetValue(name, out var got))
            {
                problems.Add(new ParityProblem(name, expected, "<ausente>", "<ausente>",
                    "o parametro nao existe nesta versao do servidor: a matriz de " +
                    "paridade esta desatualizada em relacao a imagem. " + note));
                continue;
            }

            if (!ValuesMatch(expected, got.Setting))
            {
                problems.Add(new ParityProblem(name, expected, got.Setting, got.Source, note));
                continue;
            }

            // Os parametros de extensao (pg_stat_statements.*) e os de locale
            // podem legitimamente reportar outras origens; o que nao pode e
            // 'default' numa linha da matriz.
            if (got.Source == "default")
                problems.Add(new ParityProblem(name, expected, got.Setting, "default", note));
        }

        return problems;
    }

    public static List<ParityProblem> CheckMongo(string mongoConfigJson)
    {
        var problems = new List<ParityProblem>();
        using var doc = JsonDocument.Parse(mongoConfigJson);

        foreach (var (path, expected, note) in MongoExpected)
        {
            string? actual = Dig(doc.RootElement, path);

            if (actual is null)
            {
                problems.Add(new ParityProblem(path, expected, "<ausente>", "<ausente>",
                    "caminho ausente no dump: ou o parametro nao foi aplicado, ou " +
                    "mudou de nome nesta versao. " + note));
                continue;
            }

            if (!ValuesMatch(expected, actual))
                problems.Add(new ParityProblem(path, expected, actual, "servidor", note));
        }

        return problems;
    }

    /// Caminha um caminho pontuado. O Mongo devolve numeros em Extended JSON
    /// ({"$numberLong":"512"}), entao a extracao desembrulha isso.
    private static string? Dig(JsonElement root, string dottedPath)
    {
        JsonElement cur = root;
        foreach (string part in dottedPath.Split('.'))
        {
            // Os caminhos do getCmdLineOpts tem pontos nos nomes de chave do YAML
            // (storage.wiredTiger...), mas o dump os aninha, entao o split casa.
            if (cur.ValueKind != JsonValueKind.Object ||
                !cur.TryGetProperty(part, out var next)) return null;
            cur = next;
        }

        return cur.ValueKind switch
        {
            JsonValueKind.String => cur.GetString(),
            JsonValueKind.Number => cur.ToString(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            // Extended JSON: {"$numberLong":"104857600"}
            JsonValueKind.Object when cur.TryGetProperty("$numberLong", out var nl) => nl.GetString(),
            JsonValueKind.Object when cur.TryGetProperty("$numberInt", out var ni) => ni.GetString(),
            JsonValueKind.Object when cur.TryGetProperty("$numberDouble", out var nd) => nd.GetString(),
            _ => cur.ToString()
        };
    }

    /// Compara numericamente quando os dois lados sao numeros, para que "1" e
    /// "1.0" nao sejam uma falha de paridade. Fora disso, comparacao exata.
    private static bool ValuesMatch(string expected, string actual)
    {
        if (string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase)) return true;

        return double.TryParse(expected, NumberStyles.Float, CultureInfo.InvariantCulture, out double e)
            && double.TryParse(actual, NumberStyles.Float, CultureInfo.InvariantCulture, out double a)
            && Math.Abs(e - a) < 1e-9;
    }

    /// Quantas linhas a matriz confere em cada lado. Vai no relatorio: "paridade
    /// conferida em N linhas" diz mais que "configuracoes identicas".
    public static int PostgresRowCount => PgExpected.Length;

    /// Os nomes que a matriz confere, para testes que os comparam com o servidor real.
    public static IEnumerable<string> PostgresExpectedNames => PgExpected.Select(e => e.Name);
    public static int MongoRowCount => MongoExpected.Length;
}
