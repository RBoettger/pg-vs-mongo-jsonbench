using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Bench;

namespace Bench.Report;

/// Uma linha da tabela tidy. Um valor por linha, com todas as dimensoes
/// explicitas: e o formato que qualquer ferramenta de analise consome sem
/// pre-processamento, e que deixa visivel de qual NIVEL DE MEDICAO cada numero
/// veio -- a distincao mais importante do relatorio.
public readonly record struct TidyRow(
    int Pass,
    string Engine,
    string Complexity,
    int Scale,
    string Group,
    string Workload,
    string QueryId,
    string MeasureLevel,
    string Metric,
    double Value)
{
    public static string Header =>
        "pass,engine,complexity,scale,group,workload,query_id,measure_level,metric,value";

    public string ToCsv() => string.Join(',',
        Pass.ToString(CultureInfo.InvariantCulture),
        Engine, Complexity,
        Scale.ToString(CultureInfo.InvariantCulture),
        Group, Workload, QueryId, MeasureLevel, Metric,
        Value.ToString("R", CultureInfo.InvariantCulture));
}

public static class Aggregate
{
    private static readonly JsonSerializerOptions Json = new()
    {
        Converters = { new JsonStringEnumConverter() },
        PropertyNameCaseInsensitive = true
    };

    public static List<CellResult> LoadCells(string resultsDir)
    {
        string raw = Path.Combine(resultsDir, "raw");
        var cells = new List<CellResult>();
        if (!Directory.Exists(raw)) return cells;

        foreach (string f in Directory.EnumerateFiles(raw, "*.json").OrderBy(x => x))
        {
            try
            {
                var c = JsonSerializer.Deserialize<CellResult>(File.ReadAllText(f), Json);
                if (c is not null) cells.Add(c);
            }
            catch (JsonException ex)
            {
                Console.Error.WriteLine($"  ! {Path.GetFileName(f)} ilegivel: {ex.Message}");
            }
        }
        return cells;
    }

    /// Pegada real do volume, medida pelo orquestrador (du -sb) e nao pelo
    /// harness: inclui WAL, journal e tudo que pg_table_size e storageSize nao
    /// contam.
    public static Dictionary<string, long> LoadVolumes(string resultsDir)
    {
        var d = new Dictionary<string, long>(StringComparer.Ordinal);
        string dir = Path.Combine(resultsDir, "volumes");
        if (!Directory.Exists(dir)) return d;

        foreach (string f in Directory.EnumerateFiles(dir, "*.json"))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(f));
                string key = doc.RootElement.GetProperty("key").GetString() ?? "";
                long bytes = doc.RootElement.GetProperty("volume_bytes").GetInt64();
                if (key.Length > 0) d[key] = bytes;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"  ! {Path.GetFileName(f)}: {ex.Message}");
            }
        }
        return d;
    }

    // =========================================================================

    public static List<TidyRow> Tidy(List<CellResult> cells, Dictionary<string, long> volumes)
    {
        var rows = new List<TidyRow>(cells.Count * 40);

        foreach (var c in cells)
        {
            string workload = WorkloadOf(c.Group);

            // Celulas G5: o numero de clientes entra no nome do grupo, para o
            // Aggregate.Get achar cada contagem sem mudar o esquema do CSV.
            //
            // Celulas de CACHE FRIO: mesmo tratamento, com o sufixo _cold. Sem ele,
            // a 500k cada cenario de leitura entra DUAS vezes por passagem (uma com
            // cache quente e outra com cache frio) sob a mesma chave, e a
            // consolidacao tira a media das duas -- o que nao e nem uma coisa nem
            // outra, infla o CV e marca a celula como instavel. Com o sufixo,
            // "G4_Reads" passa a ser so o cache quente, que e o que o artigo analisa,
            // e o cache frio fica em "G4_Reads_cold", disponivel e separado.
            bool conc = c.Clients > 0;
            string grp = conc ? $"{c.Group}_c{c.Clients}"
                       : c.ColdCache ? $"{c.Group}_cold"
                       : c.Group;

            TidyRow R(string level, string metric, double value, string queryId = "") =>
                new(c.Pass, c.Engine, c.Level, c.Scale, grp, workload, queryId,
                    level, metric, value);

            // ---- Nivel A: tempo interno de execucao, a metrica PRIMARIA -----
            if (!conc && c.Counters is { } a)
            {
                if (a.Ops > 0)
                {
                    // engine_us_per_op e a latencia do SGBD: planejamento + execucao +
                    // sincronizacao. No PostgreSQL o planejamento vem a parte, em
                    // PlanMicros, e precisa ser somado; no MongoDB o opLatencies ja o
                    // inclui e PlanMicros e zero. Sem a soma, o PostgreSQL apareceria
                    // mais rapido do que e, contra um numero do Mongo que conta o
                    // planejamento.
                    rows.Add(R("A", "engine_us_per_op", a.TotalPerOp + a.PlanMicros / a.Ops));
                    rows.Add(R("A", "plan_us_per_op", a.PlanMicros / a.Ops));
                    rows.Add(R("A", "work_us_per_op", a.WorkPerOp));
                    rows.Add(R("A", "durability_us_per_op", a.DurabilityPerOp));
                    rows.Add(R("A", "ops", a.Ops));

                    // Vazao server-side. Para LEITURA isto NAO e reportado como
                    // vazao: com cliente unico seria apenas o inverso da latencia.
                    if (c.Group != "G4_Reads" && a.TotalMicros > 0 && c.DocsLoaded > 0)
                        rows.Add(R("A", "docs_per_second",
                            c.DocsLoaded / (a.TotalMicros / 1e6)));
                }

                if (c.DocsLoaded > 0)
                {
                    rows.Add(R("A", "log_bytes_per_doc", a.LogBytes / (double)c.DocsLoaded));
                    rows.Add(R("A", "log_records_per_doc", a.LogRecords / (double)c.DocsLoaded));
                }

                if (a.BlocksRead + a.BlocksHit > 0)
                    rows.Add(R("A", "cache_hit_ratio",
                        a.BlocksHit / (double)(a.BlocksRead + a.BlocksHit)));
            }

            // ---- Nivel A por consulta ---------------------------------------
            foreach (var (qid, qa) in c.QueryCounters)
            {
                if (qa.Ops > 0)
                {
                    rows.Add(R("A", "engine_us_per_op",
                        qa.TotalPerOp + qa.PlanMicros / qa.Ops, qid));
                    rows.Add(R("A", "plan_us_per_op", qa.PlanMicros / qa.Ops, qid));
                    rows.Add(R("A", "work_us_per_op", qa.WorkPerOp, qid));
                }
                if (qa.BlocksRead + qa.BlocksHit > 0)
                    rows.Add(R("A", "blocks_read", qa.BlocksRead, qid));
            }

            // ---- Nivel C: recursos do container do SGBD ---------------------
            if (!conc && c.Cgroup is { Available: true } g)
            {
                if (c.DocsLoaded > 0)
                {
                    rows.Add(R("C", "cpu_seconds_per_thousand",
                        g.CpuSecondsPerThousand(c.DocsLoaded)));
                    rows.Add(R("C", "write_bytes_per_doc", g.WriteBytesPerDoc(c.DocsLoaded)));
                    rows.Add(R("C", "read_bytes_per_doc", g.IoReadBytes / (double)c.DocsLoaded));
                }

                rows.Add(R("C", "cpu_seconds", g.CpuUsageUsec / 1e6));
                rows.Add(R("C", "memory_peak_mb", g.MemoryPeak / 1024.0 / 1024));
                rows.Add(R("C", "major_faults", g.MemMajorFaults));
                rows.Add(R("C", "throttle_fraction", g.ThrottleFraction));

                // Amplificacao de escrita: quanto o disco escreveu por byte de dado.
                if (c.Sizes is { DataBytes: > 0 } sz)
                    rows.Add(R("C", "write_amplification", g.WriteAmplification(sz.DataBytes)));
            }

            // ---- Nivel D: wall-clock do cliente. SECUNDARIO -----------------
            foreach (var (label, s) in c.Timings)
            {
                bool isQuery = label.StartsWith('Q') || conc;
                string qid = isQuery ? label : "";

                rows.Add(R("D", "client_mean_us", s.Mean, qid));
                rows.Add(R("D", "client_p50_us", s.P50, qid));
                rows.Add(R("D", "client_p95_us", s.P95, qid));
                rows.Add(R("D", "client_p99_us", s.P99, qid));
                rows.Add(R("D", "client_cv", s.Cv, qid));
                rows.Add(R("D", "client_n", s.N, qid));
            }

            foreach (var (label, gc) in c.Gc)
            {
                string qid = label.StartsWith('Q') ? label : "";
                rows.Add(R("D", "gc_gen0", gc.Gen0, qid));
                rows.Add(R("D", "gc_gen2", gc.Gen2, qid));
                rows.Add(R("D", "gc_allocated_mb", gc.AllocatedBytes / 1024.0 / 1024, qid));
            }

            // ---- concorrencia (G5): uma janela por workload -----------------
            foreach (var (wid, win) in c.Concurrency)
            {
                // Vazao = operacoes completadas / duracao real da janela. O Nivel A confere
                // que o servidor contou as mesmas operacoes (senao a celula leva aviso).
                rows.Add(R("A", "throughput_ops_s", win.OpsPerSecond, wid));
                if (wid.StartsWith('W'))
                    rows.Add(R("A", "throughput_docs_s", win.DocsPerSecond, wid));
                rows.Add(R("A", "ops_completed", win.Completed, wid));
                rows.Add(R("A", "ops_failed", win.Failed, wid));
                rows.Add(R("A", "ops_mismatch", win.Mismatches, wid));
                rows.Add(R("A", "window_seconds", win.Seconds, wid));

                // instrumento de validacao, nao resultado
                rows.Add(R("D", "harness_cpu_fraction", win.HarnessCpuFraction, wid));

                if (c.WindowCgroups.TryGetValue(wid, out var wg) && wg.Available && win.Completed > 0)
                {
                    rows.Add(R("C", "cpu_seconds_per_op", wg.CpuUsageUsec / 1e6 / win.Completed, wid));
                    rows.Add(R("C", "throttle_fraction", wg.ThrottleFraction, wid));
                    rows.Add(R("C", "memory_peak_mb", wg.MemoryPeak / 1024.0 / 1024, wid));
                }
            }

            // ---- espaco em disco --------------------------------------------
            if (c.Sizes is { } s2)
            {
                rows.Add(R("space", "data_bytes", s2.DataBytes));
                rows.Add(R("space", "index_bytes", s2.IndexBytes));
                rows.Add(R("space", "total_bytes", s2.TotalBytes));
                if (c.DocsLoaded > 0)
                    rows.Add(R("space", "bytes_per_doc", s2.BytesPerDoc(c.DocsLoaded)));
                if (s2.CompressionRatio > 0)
                    rows.Add(R("space", "compression_ratio", s2.CompressionRatio));

                foreach (var (idx, bytes) in s2.PerIndex)
                    rows.Add(R("space", $"index_bytes.{idx}", bytes));
            }

            if (volumes.TryGetValue(c.Key, out long vb) && vb > 0)
            {
                rows.Add(R("space", "volume_bytes", vb));
                if (c.DocsLoaded > 0)
                    rows.Add(R("space", "volume_bytes_per_doc", vb / (double)c.DocsLoaded));
            }

            // ---- regime de TOAST (so PostgreSQL) ----------------------------
            if (c.Toast is { Docs: > 0 } t)
            {
                rows.Add(R("space", "toast_chunks_per_doc", t.ChunksPerDoc));
                rows.Add(R("space", "stored_avg_bytes", t.StoredAvgBytes));
                rows.Add(R("space", "logical_avg_bytes", t.LogicalAvgBytes));
                rows.Add(R("space", "toast_compression_ratio", t.CompressionRatio));
            }

            // ---- indices ----------------------------------------------------
            foreach (var (idx, sec) in c.IndexBuildSeconds)
                rows.Add(R("index", $"build_seconds.{idx}", sec));

            foreach (var (idx, n) in c.IndexEntries)
                rows.Add(R("index", $"entries.{idx}", n));
        }

        return rows;
    }

    private static string WorkloadOf(string group) => group switch
    {
        "G1_InsertSingle" => "W1_insert_single",
        "G2a_BatchIndexesFirst" => "W2_insert_batch_indexes_first",
        "G2b_BatchIndexesAfter" => "W2_insert_batch_indexes_after",
        "G3_BulkNative" => "W3_bulk_native",
        "G4_Reads" => "reads",
        _ => group
    };

    public static void WriteCsv(string path, IEnumerable<TidyRow> rows)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var sb = new StringBuilder();
        sb.AppendLine(TidyRow.Header);
        foreach (var r in rows) sb.AppendLine(r.ToCsv());
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
    }

    /// Serie temporal de duracao por lote, num CSV proprio: a tabela tidy e por
    /// celula, e isto e por lote dentro de uma celula.
    public static void WriteBatchSeries(string path, List<CellResult> cells)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var sb = new StringBuilder("pass,engine,complexity,scale,group,batch_index,micros\n");

        foreach (var c in cells.Where(c => c.BatchMicros is { Length: > 0 }))
            for (int i = 0; i < c.BatchMicros!.Length; i++)
                sb.Append(c.Pass).Append(',').Append(c.Engine).Append(',')
                  .Append(c.Level).Append(',').Append(c.Scale).Append(',')
                  .Append(c.Group).Append(',').Append(i).Append(',')
                  .Append(c.BatchMicros[i].ToString("R", CultureInfo.InvariantCulture))
                  .Append('\n');

        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
    }

    // =========================================================================
    //  Consolidacao entre passagens: media e coeficiente de variacao
    // =========================================================================

    public readonly record struct Consolidated(
        string Engine, string Complexity, int Scale, string Group, string QueryId,
        string MeasureLevel, string Metric, double Mean, double Cv, int Passes)
    {
        /// Acima de 0,05 a celula e instavel (throttling termico ou contencao). Com
        /// UMA passagem nao existe CV, e o relatorio diz isso em vez de apresentar
        /// um numero como se fosse estavel.
        public bool Unstable => Passes > 1 && Cv > 0.05;
        public bool NoCv => Passes < 2;
    }

    public static List<Consolidated> Consolidate(List<TidyRow> rows) =>
        [.. rows
            .GroupBy(r => (r.Engine, r.Complexity, r.Scale, r.Group, r.QueryId,
                           r.MeasureLevel, r.Metric))
            .Select(g =>
            {
                double[] vals = [.. g.Select(r => r.Value)];
                return new Consolidated(
                    g.Key.Engine, g.Key.Complexity, g.Key.Scale, g.Key.Group,
                    g.Key.QueryId, g.Key.MeasureLevel, g.Key.Metric,
                    Mean: vals.Average(),
                    Cv: Stats.CoefficientOfVariation(vals) is var cv && double.IsNaN(cv) ? 0 : cv,
                    Passes: vals.Length);
            })
            .OrderBy(c => c.Metric).ThenBy(c => c.Complexity).ThenBy(c => c.Scale)
            .ThenBy(c => c.Engine)];

    public static void WriteConsolidated(string path, List<Consolidated> cons)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var sb = new StringBuilder(
            "engine,complexity,scale,group,query_id,measure_level,metric,mean,cv,passes,unstable\n");

        foreach (var c in cons)
            sb.Append(c.Engine).Append(',').Append(c.Complexity).Append(',')
              .Append(c.Scale).Append(',').Append(c.Group).Append(',')
              .Append(c.QueryId).Append(',').Append(c.MeasureLevel).Append(',')
              .Append(c.Metric).Append(',')
              .Append(c.Mean.ToString("R", CultureInfo.InvariantCulture)).Append(',')
              .Append(c.Cv.ToString("R", CultureInfo.InvariantCulture)).Append(',')
              .Append(c.Passes).Append(',')
              .Append(c.Unstable ? "true" : "false").Append('\n');

        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
    }

    /// Busca um valor consolidado. Devolve NaN quando a celula nao existe -- e o
    /// que permite ao relatorio dizer "nao medido" em vez de imprimir zero, que
    /// seria lido como "mediu e deu zero".
    public static double Get(List<Consolidated> cons, string engine, string level,
                             int scale, string metric, string group = "", string queryId = "")
    {
        var hit = cons.FirstOrDefault(c =>
            c.Engine == engine && c.Complexity == level && c.Scale == scale &&
            c.Metric == metric && c.QueryId == queryId &&
            (group.Length == 0 || c.Group == group));

        return hit.Metric is null ? double.NaN : hit.Mean;
    }
}
