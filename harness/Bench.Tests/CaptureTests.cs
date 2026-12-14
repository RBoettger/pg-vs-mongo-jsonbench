using System.Text.Json;
using Xunit;
using Bench;

namespace Bench.Tests;

/// O conferidor de paridade. Logica pura, roda sem banco vivo.
///
/// Estes testes existem porque um conferidor que aprova tudo e PIOR que nenhum:
/// daria a aparencia de prova sem a prova. Entao cada teste quebra a paridade de
/// propria mao e exige que o conferidor reclame.
public class CaptureTests
{
    /// Monta um dump de pg_settings com todos os valores da matriz corretos e
    /// source='configuration file'. Os overrides sabotam linhas especificas.
    private static string PgDump(params (string Name, string Setting, string Source)[] overrides)
    {
        // valores que a matriz espera, espelhados aqui de proposito: se a matriz
        // mudar e este espelho nao, o teste acusa.
        var baseline = new Dictionary<string, string>
        {
            ["shared_buffers"] = "131072",
            ["effective_cache_size"] = "393216",
            ["work_mem"] = "102400",
            ["hash_mem_multiplier"] = "1",
            ["maintenance_work_mem"] = "524288",
            ["fsync"] = "on",
            ["synchronous_commit"] = "on",
            ["full_page_writes"] = "on",
            ["wal_level"] = "minimal",
            ["max_wal_senders"] = "0",
            ["archive_mode"] = "off",
            ["wal_compression"] = "lz4",
            ["checkpoint_timeout"] = "60",
            ["checkpoint_completion_target"] = "0.9",
            ["max_wal_size"] = "16384",
            ["default_toast_compression"] = "lz4",
            ["random_page_cost"] = "1.1",
            ["effective_io_concurrency"] = "200",
            ["max_parallel_workers_per_gather"] = "0",
            ["max_parallel_maintenance_workers"] = "0",
            ["track_io_timing"] = "on",
            ["track_wal_io_timing"] = "on",
            ["track_counts"] = "on",
            ["pg_stat_statements.track"] = "all",
            ["pg_stat_statements.track_planning"] = "on",
            ["pg_stat_statements.track_utility"] = "on",
            ["max_connections"] = "100",
            ["TimeZone"] = "UTC",
            ["lc_messages"] = "C",
            ["lc_numeric"] = "C",
            ["lc_time"] = "C",
            ["autovacuum"] = "on"
        };

        var sources = baseline.Keys.ToDictionary(k => k, _ => "configuration file");

        foreach (var (name, setting, source) in overrides)
        {
            baseline[name] = setting;
            sources[name] = source;
        }

        // algumas linhas de ruido, como no dump real de ~400 parametros
        baseline["application_name"] = "jsonbench";
        sources["application_name"] = "client";

        var rows = baseline.Select(kv => new
        {
            name = kv.Key,
            setting = kv.Value,
            unit = (string?)null,
            source = sources[kv.Key],
            boot_val = "",
            reset_val = kv.Value
        });

        return JsonSerializer.Serialize(rows);
    }

    [Fact]
    public void ConfiguracaoCorretaPassaSemProblemas()
    {
        var problemas = Capture.CheckPostgres(PgDump());
        Assert.Empty(problemas.Select(p => p.Describe()));
    }

    /// A matriz confere um numero conhecido de linhas. Se alguem apagar linhas da
    /// matriz, "paridade conferida" passaria a significar menos do que diz.
    [Fact]
    public void MatrizConfereUmNumeroSubstancialDeLinhas()
    {
        Assert.True(Capture.PostgresRowCount >= 30,
            $"a matriz do PostgreSQL confere so {Capture.PostgresRowCount} linhas");
        Assert.True(Capture.MongoRowCount >= 8,
            $"a matriz do MongoDB confere so {Capture.MongoRowCount} linhas");
    }

    /// O ACHADO CENTRAL que a matriz existe para pegar: num container de 4 GB o
    /// default do PostgreSQL sao 128 MB contra ~1,5 GB do WiredTiger.
    [Fact]
    public void SharedBuffersNoDefaultEPego()
    {
        var problemas = Capture.CheckPostgres(
            PgDump(("shared_buffers", "16384", "default")));

        var p = Assert.Single(problemas);
        Assert.Equal("shared_buffers", p.Name);
    }

    /// O caso perigoso: o valor esta CERTO, mas veio do default. Significa que o
    /// arquivo de configuracao nao esta em vigor e o acerto e coincidencia.
    [Fact]
    public void ValorCertoVindoDoDefaultTambemEProblema()
    {
        var problemas = Capture.CheckPostgres(
            PgDump(("track_io_timing", "on", "default")));

        var p = Assert.Single(problemas);
        Assert.Equal("default", p.Source);
        Assert.Contains("DEFAULT", p.Describe(), StringComparison.Ordinal);
        Assert.Contains("coincidencia", p.Describe(), StringComparison.Ordinal);
    }

    [Fact]
    public void ParametroAusenteEProblema()
    {
        // remove uma linha da matriz do dump
        string dump = PgDump();
        using var doc = JsonDocument.Parse(dump);
        var kept = doc.RootElement.EnumerateArray()
            .Where(r => r.GetProperty("name").GetString() != "wal_compression")
            .Select(r => JsonSerializer.Deserialize<JsonElement>(r.GetRawText()))
            .ToArray();

        var problemas = Capture.CheckPostgres(JsonSerializer.Serialize(kept));
        var p = Assert.Single(problemas);
        Assert.Equal("wal_compression", p.Name);
        Assert.Contains("desatualizada", p.Describe(), StringComparison.Ordinal);
    }

    /// Os dois achados de paridade descobertos durante a implementacao, que nao
    /// estavam no plano original.
    [Theory]
    [InlineData("work_mem", "4096")]           // default do PG: 4MB contra 100MB do Mongo
    [InlineData("wal_compression", "off")]     // WAL cru contra journal snappy
    [InlineData("hash_mem_multiplier", "2")]   // daria 200MB aos nos de hash
    public void AchadosDeParidadeSaoPegos(string name, string wrong)
    {
        var problemas = Capture.CheckPostgres(PgDump((name, wrong, "configuration file")));
        var p = Assert.Single(problemas);
        Assert.Equal(name, p.Name);
        Assert.Equal(wrong, p.Actual);
    }

    /// "1" e "1.0" sao o mesmo valor: comparacao numerica quando os dois lados
    /// sao numeros, senao a conferencia reprovaria por formatacao.
    [Theory]
    [InlineData("hash_mem_multiplier", "1.0")]
    [InlineData("random_page_cost", "1.10")]
    [InlineData("checkpoint_completion_target", "0.90")]
    public void FormatacaoNumericaNaoEFalhaDeParidade(string name, string equivalent)
    {
        var problemas = Capture.CheckPostgres(PgDump((name, equivalent, "configuration file")));
        Assert.Empty(problemas.Select(p => p.Describe()));
    }

    // ---- lado do MongoDB -----------------------------------------------------

    private static string MongoDump(string? cacheSize = "1", string? profiling = "off",
                                    string? groupMem = "104857600")
    {
        // Extended JSON com $numberLong, como o driver serializa de verdade
        return $$"""
        {
          "getParameter": {
            "maxIndexBuildMemoryUsageMegabytes": 512,
            "internalDocumentSourceGroupMaxMemoryBytes": { "$numberLong": "{{groupMem}}" },
            "internalQueryMaxBlockingSortMemoryUsageBytes": { "$numberLong": "104857600" },
            "diagnosticDataCollectionEnabled": true
          },
          "getCmdLineOpts": {
            "parsed": {
              "storage": {
                "wiredTiger": {
                  "engineConfig": { "cacheSizeGB": {{cacheSize}}, "journalCompressor": "snappy" },
                  "collectionConfig": { "blockCompressor": "snappy" }
                }
              },
              "operationProfiling": { "mode": "{{profiling}}" }
            }
          }
        }
        """;
    }

    [Fact]
    public void ConfiguracaoDoMongoCorretaPassa()
    {
        var problemas = Capture.CheckMongo(MongoDump());
        Assert.Empty(problemas.Select(p => p.Describe()));
    }

    /// A outra metade da assimetria mais grave: o WiredTiger dimensiona o cache em
    /// ~1,5 GB por padrao num container de 4 GB.
    [Fact]
    public void CacheDoWiredTigerForaDaParidadeEPego()
    {
        var problemas = Capture.CheckMongo(MongoDump(cacheSize: "1.5"));
        var p = Assert.Single(problemas);
        Assert.Contains("cacheSizeGB", p.Name, StringComparison.Ordinal);
    }

    /// O profiler em nivel 2 escreve um documento em system.profile por operacao:
    /// carga de escrita real que o PostgreSQL nao paga.
    [Fact]
    public void ProfilerLigadoEPego()
    {
        var problemas = Capture.CheckMongo(MongoDump(profiling: "all"));
        var p = Assert.Single(problemas);
        Assert.Contains("operationProfiling", p.Name, StringComparison.Ordinal);
    }

    /// Extended JSON tem de ser desembrulhado: {"$numberLong":"104857600"} e o
    /// numero, nao um objeto. Sem isso toda linha numerica do Mongo reprovaria.
    [Fact]
    public void ExtendedJsonEDesembrulhado()
    {
        Assert.Empty(Capture.CheckMongo(MongoDump()).Select(p => p.Describe()));

        var problemas = Capture.CheckMongo(MongoDump(groupMem: "33554432"));
        var p = Assert.Single(problemas);
        Assert.Equal("33554432", p.Actual);
    }

    /// A matriz foi escrita de memoria. Cada nome tem de existir no servidor REAL,
    /// com a grafia exata -- a primeira celula real abortou com "timezone <ausente>"
    /// porque o PostgreSQL grafa TimeZone. Isto teria pego o erro sem banco vivo.
    [Fact]
    public void TodoNomeDaMatrizExisteNoPostgres18Real()
    {
        var inexistentes = Capture.PostgresExpectedNames
            .Where(n => !Pg18Settings.Names.Contains(n))
            .ToList();

        Assert.True(inexistentes.Count == 0,
            "nomes que nao existem no pg_settings do PG 18: " +
            string.Join(", ", inexistentes));
    }

    /// O erro desta rodada: track_wal_io_timing off faz o pg_stat_io CONTAR os
    /// fsyncs mas devolver tempo zero, e a espera de durabilidade do PostgreSQL
    /// some da comparacao -- favorecendo o PostgreSQL. O conferidor tem de acusar.
    [Fact]
    public void TrackWalIoTimingDesligadoEPego()
    {
        var problemas = Capture.CheckPostgres(
            PgDump(("track_wal_io_timing", "off", "configuration file")));

        Assert.Contains(problemas, p => p.Name == "track_wal_io_timing");
    }

    /// O nome de GUC nao distingue caixa no PostgreSQL (SET timezone == SET
    /// TimeZone), entao o conferidor tambem nao pode distinguir.
    [Fact]
    public void CaixaDoNomeNaoEFalhaDeParidade()
    {
        var emMinusculas = PgDump(("timezone", "UTC", "configuration file"));
        Assert.Empty(Capture.CheckPostgres(emMinusculas).Select(p => p.Describe()));
    }
}
