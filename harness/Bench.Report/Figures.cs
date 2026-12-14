using ScottPlot;
using Bench;
using Cons = System.Collections.Generic.List<Bench.Report.Aggregate.Consolidated>;

namespace Bench.Report;

public static class Figures
{
    // Azul e laranja: o par mais seguro para daltonismo, e distinguivel tambem
    // impresso em tons de cinza.
    private static readonly Color PgColor = Color.FromHex("#4C78A8");
    private static readonly Color MoColor = Color.FromHex("#F58518");

    private const string Pg = "Postgres";
    private const string Mo = "Mongo";

    private static readonly string[] Levels = ["L1", "L2", "L3"];
    private static readonly int[] Scales = Settings.Scales;
    private static string TopLabel => Settings.ScaleLabel(Settings.TopScale);

    private static Color ColorOf(string engine) => engine == Pg ? PgColor : MoColor;

    private static string Label(string engine) =>
        engine == Pg ? "PostgreSQL (jsonb)" : "MongoDB";

    /// Eixo logaritmico plotando log10 do valor e formatando os rotulos de volta.
    /// Os tempos de consulta vao de dezenas de microssegundos a minutos -- cinco
    /// ordens de magnitude -- e num eixo linear tudo que nao e a Q10 vira uma
    /// linha rente ao zero.
    private static void UseLogY(Plot plot)
    {
        var minor = new ScottPlot.TickGenerators.LogMinorTickGenerator();
        var tick = new ScottPlot.TickGenerators.NumericAutomatic
        {
            MinorTickGenerator = minor,
            // Os tempos vao de dezenas de microssegundos a dezenas de segundos.
            // Um formato so ficaria ilegivel num dos extremos.
            LabelFormatter = y =>
            {
                double v = Math.Pow(10, y);
                if (v >= 1e6) return $"{v / 1e6:0.#} s";
                if (v >= 1e3) return $"{v / 1e3:0.#} ms";
                return $"{v:0.#} µs";
            }
        };
        plot.Axes.Left.TickGenerator = tick;
    }

    private static double Log(double v) => v > 0 ? Math.Log10(v) : 0;

    /// Vazao em funcao do numero de clientes simultaneos, uma figura por carga.
    /// Eixo y logaritmico: de leitura por id (milhares/s) a varredura (unidades/s) sao
    /// ordens de grandeza, e num eixo linear so a Q1 apareceria.
    private static void ConcurrencyThroughput(Cons cons, List<CellResult> cells, string dir)
    {
        var conc = cells.Where(c => c.Clients > 0).ToList();
        if (conc.Count == 0) { Console.WriteLine("  (sem dados para concorrencia)"); return; }

        int[] ks = [.. conc.Select(c => c.Clients).Distinct().OrderBy(x => x)];
        int scale = conc.Max(c => c.Scale);

        foreach (var (wid, titulo, unidade, metric) in new[]
        {
            ("Q2", "Q2, igualdade indexada", "operacoes por segundo", "throughput_ops_s"),
            ("Q4", "Q4, containment em array", "operacoes por segundo", "throughput_ops_s"),
            ("Q10", "Q10, varredura completa", "operacoes por segundo", "throughput_ops_s"),
            ("W1", "insercao unitaria", "documentos por segundo", "throughput_docs_s"),
            ("W2", "insercao em lote", "documentos por segundo", "throughput_docs_s")
        })
        {
            var p = NewPlot($"{titulo}: vazao x clientes simultaneos ({Settings.ScaleLabel(scale)} documentos)",
                "clientes simultaneos", unidade);
            double yMin = double.MaxValue, yMax = double.MinValue;

            string group = wid.StartsWith('W') ? "G5_ConcurrentWrites" : "G5_ConcurrentReads";
            bool any = false;

            foreach (string level in Levels)
                foreach (string engine in (string[])[Pg, Mo])
                {
                    var xs = new List<double>();
                    var ys = new List<double>();
                    for (int i = 0; i < ks.Length; i++)
                    {
                        double v = Aggregate.Get(cons, engine, level, scale, metric, $"{group}_c{ks[i]}", wid);
                        if (double.IsNaN(v) || v <= 0) continue;
                        xs.Add(i);
                        ys.Add(Log(v));
                        yMin = Math.Min(yMin, Log(v));
                        yMax = Math.Max(yMax, Log(v));
                    }
                    if (xs.Count == 0) continue;

                    any = true;
                    var sc = p.Add.Scatter(xs.ToArray(), ys.ToArray());
                    sc.Color = ColorOf(engine);
                    sc.LegendText = $"{Label(engine)} - {level}";
                    sc.MarkerSize = 8;
                    sc.LineWidth = level == "L1" ? 1 : level == "L2" ? 2 : 3;
                }

            if (!any) continue;

            UseLogYRate(p, yMin, yMax);
            p.Axes.Bottom.TickGenerator = new ScottPlot.TickGenerators.NumericManual(
                [.. ks.Select((k, i) => new Tick(i, k.ToString()))]);
            p.ShowLegend(Edge.Right);
            Save(p, dir, $"concurrency-{wid}");
        }
    }

    /// Eixo y logaritmico para taxas (ops/s): so as potencias de dez (1, 10, 100, 1k...).
    /// O gerador automatico rotula cada subdivisao do log (501,2 / 398,1 / 316,2...) e o
    /// eixo fica ilegivel.
    private static void UseLogYRate(Plot plot, double yMin, double yMax)
    {
        int lo = (int)Math.Floor(yMin), hi = (int)Math.Ceiling(yMax);
        if (hi == lo) hi = lo + 1;
        plot.Axes.Left.TickGenerator = new ScottPlot.TickGenerators.NumericManual(
            [.. Enumerable.Range(lo, hi - lo + 1).Select(e =>
                new Tick(e, Math.Pow(10, e) >= 1000 ? $"{Math.Pow(10, e) / 1000:0.#}k" : $"{Math.Pow(10, e):0.#}"))]);
        plot.Axes.SetLimitsY(lo - 0.15, hi + 0.15);
    }

    /// Alfa por nivel: L1 claro, L3 solido. A matiz diz a engine, a saturacao
    /// diz o nivel -- duas dimensoes numa barra so, o que exige legenda.
    private static double AlphaOf(string level) =>
        level == "L1" ? 0.45 : level == "L2" ? 0.7 : 1.0;

    /// Legenda manual. Barras nao geram itens de legenda sozinhas no ScottPlot,
    /// e sem legenda um grupo de seis barras nao diz nada ao leitor.
    private static void LegendByEngineAndLevel(Plot p)
    {
        foreach (string engine in (string[])[Pg, Mo])
            foreach (string level in Levels)
                p.Legend.ManualItems.Add(new LegendItem
                {
                    LabelText = $"{(engine == Pg ? "PostgreSQL" : "MongoDB")} {level}",
                    FillColor = ColorOf(engine).WithAlpha(AlphaOf(level))
                });

        p.ShowLegend(Edge.Right);
    }

    private static void LegendByEngine(Plot p, string suffixBase, string suffixTop)
    {
        foreach (string engine in (string[])[Pg, Mo])
        {
            p.Legend.ManualItems.Add(new LegendItem
            {
                LabelText = $"{(engine == Pg ? "PostgreSQL" : "MongoDB")} - {suffixBase}",
                FillColor = ColorOf(engine)
            });
            p.Legend.ManualItems.Add(new LegendItem
            {
                LabelText = $"{(engine == Pg ? "PostgreSQL" : "MongoDB")} - {suffixTop}",
                FillColor = ColorOf(engine).WithAlpha(0.42)
            });
        }
        p.ShowLegend(Edge.Right);
    }

    private static Plot NewPlot(string title, string xLabel, string yLabel)
    {
        var p = new Plot();
        p.Title(title);
        p.Axes.Bottom.Label.Text = xLabel;
        p.Axes.Left.Label.Text = yLabel;
        return p;
    }

    private static void Save(Plot p, string dir, string name, int w = 1100, int h = 650)
    {
        Directory.CreateDirectory(dir);
        p.SavePng(Path.Combine(dir, name + ".png"), w, h);
        Console.WriteLine($"  {name}.png");
    }

    // =========================================================================

    public static void All(Cons cons, List<CellResult> cells, string dir)
    {
        InsertEngineTimeVsScale(cons, dir);
        InsertWorkVsDurability(cons, dir);
        CpuPerThousand(cons, dir);
        WriteBytesPerDoc(cons, dir);
        ThroughputOverTime(cells, dir);
        QueryTimeByComplexity(cons, dir);
        DetoastCost(cons, dir);
        DiskSize(cons, dir);
        CompressionAndToast(cons, dir);
        IndexBuildTime(cons, dir);
        LevelAVsLevelD(cons, dir);
        ConcurrencyThroughput(cons, cells, dir);
        foreach (int s in Scales) QueryTimeAtScale(cons, dir, s);
    }

    // ---- insercao ------------------------------------------------------------

    /// Tempo de engine por documento inserido vs escala, por nivel. A figura
    /// basica da carga de escrita.
    private static void InsertEngineTimeVsScale(Cons cons, string dir)
    {
        var p = NewPlot(
            "Insercao em lote: tempo de engine por documento (Nivel A)",
            "documentos na base", "tempo de engine por documento");
        UseLogY(p);

        foreach (string level in Levels)
            foreach (string engine in (string[])[Pg, Mo])
            {
                var xs = new List<double>();
                var ys = new List<double>();

                foreach (int scale in Scales)
                {
                    double usPerOp = Aggregate.Get(cons, engine, level, scale,
                        "engine_us_per_op", "G2a_BatchIndexesFirst");
                    double ops = Aggregate.Get(cons, engine, level, scale,
                        "ops", "G2a_BatchIndexesFirst");
                    if (double.IsNaN(usPerOp) || double.IsNaN(ops) || ops <= 0) continue;

                    // o contador conta LOTES; dividir pelo tamanho do lote da o
                    // custo por documento
                    double perDoc = usPerOp * ops / scale;
                    xs.Add(Log(scale));
                    ys.Add(Log(perDoc));
                }

                if (xs.Count == 0) continue;

                var sc = p.Add.Scatter(xs.ToArray(), ys.ToArray());
                sc.Color = ColorOf(engine);
                sc.LegendText = $"{Label(engine)} - {level}";
                sc.MarkerSize = 8;
                sc.LineWidth = level == "L1" ? 1 : level == "L2" ? 2 : 3;
            }

        p.Axes.Bottom.TickGenerator = new ScottPlot.TickGenerators.NumericAutomatic
        {
            LabelFormatter = x => $"{Math.Pow(10, x) / 1000:0.#}k"
        };
        p.ShowLegend(Edge.Right);
        Save(p, dir, "insert-engine-time-vs-scale");
    }

    /// A DECOMPOSICAO: trabalho de engine vs espera de durabilidade.
    ///
    /// E a figura que a correcao do desenho de medicao tornou possivel. "Qual
    /// engine faz mais trabalho por documento" e "qual engine espera mais pelo
    /// disco" sao perguntas diferentes, e a segunda depende muito mais do
    /// hardware que a primeira.
    private static void InsertWorkVsDurability(Cons cons, string dir)
    {
        var p = NewPlot(
            "Insercao: trabalho de engine vs espera de durabilidade (Nivel A)",
            "", "microssegundos por documento");

        var bars = new List<Bar>();
        var ticks = new List<Tick>();
        double pos = 0;

        foreach (string level in Levels)
            foreach (string engine in (string[])[Pg, Mo])
            {
                double work = Aggregate.Get(cons, engine, level, Settings.TopScale,
                    "work_us_per_op", "G2a_BatchIndexesFirst");
                double dur = Aggregate.Get(cons, engine, level, Settings.TopScale,
                    "durability_us_per_op", "G2a_BatchIndexesFirst");
                double ops = Aggregate.Get(cons, engine, level, Settings.TopScale,
                    "ops", "G2a_BatchIndexesFirst");
                if (double.IsNaN(work) || double.IsNaN(ops) || ops <= 0) continue;

                double scale = ops / (double)Settings.TopScale;   // lotes -> documentos
                if (double.IsNaN(dur)) dur = 0;

                if (engine == Mo)
                {
                    // MongoDB: o contador de sync do WiredTiger e global entre threads e
                    // a margem de erro nao e estavel (57% -> 116% em L1, 103% -> 208% em
                    // L3 na MESMA celula), entao a divisao nao e mensuravel. Barra unica,
                    // o TOTAL -- que e exato.
                    bars.Add(new Bar
                    {
                        Position = pos,
                        Value = (work + dur) * scale,
                        FillColor = ColorOf(engine).WithAlpha(0.45)
                    });
                }
                else
                {
                    // empilhada: trabalho na base, durabilidade em cima
                    bars.Add(new Bar { Position = pos, Value = work * scale, FillColor = ColorOf(engine) });
                    bars.Add(new Bar
                    {
                        Position = pos,
                        ValueBase = work * scale,
                        Value = (work + dur) * scale,
                        FillColor = ColorOf(engine).WithAlpha(0.45)
                    });
                }

                ticks.Add(new Tick(pos, $"{level}\n{(engine == Pg ? "PG" : "Mongo")}"));
                pos += 1;
            }
            // espaco entre niveis

        if (bars.Count == 0) { Console.WriteLine("  (sem dados para work-vs-durability)"); return; }

        p.Add.Bars(bars);
        p.Axes.Bottom.TickGenerator = new ScottPlot.TickGenerators.NumericManual([.. ticks]);
        p.Axes.Margins(bottom: 0);
        p.Legend.ManualItems.Add(new LegendItem { LabelText = "PostgreSQL - trabalho", FillColor = ColorOf(Pg) });
        p.Legend.ManualItems.Add(new LegendItem { LabelText = "PostgreSQL - espera de durabilidade", FillColor = ColorOf(Pg).WithAlpha(0.45) });
        p.Legend.ManualItems.Add(new LegendItem { LabelText = "MongoDB - total (divisao nao mensuravel)", FillColor = ColorOf(Mo).WithAlpha(0.45) });
        p.ShowLegend(Edge.Right);
        Save(p, dir, "insert-work-vs-durability", 1250, 650);
    }

    /// CPU-segundos por mil documentos: eficiencia computacional, independente de
    /// hardware e imune ao throttling termico.
    private static void CpuPerThousand(Cons cons, string dir)
        => GroupedByLevelAndScale(cons, dir,
            metric: "cpu_seconds_per_thousand",
            group: "G2a_BatchIndexesFirst",
            title: "Insercao: CPU-segundos por mil documentos (Nivel C)",
            yLabel: "segundos de CPU por mil documentos",
            name: "insert-cpu-per-thousand");

    private static void WriteBytesPerDoc(Cons cons, string dir)
        => GroupedByLevelAndScale(cons, dir,
            metric: "write_bytes_per_doc",
            group: "G2a_BatchIndexesFirst",
            title: "Insercao: bytes escritos em disco por documento (Nivel C)",
            yLabel: "bytes escritos por documento",
            name: "insert-write-bytes-per-doc");

    /// Serie temporal de vazao na carga de 500k. Nao e so o pico: e se a vazao se
    /// sustenta. As paradas de checkpoint e de eviction aparecem aqui.
    private static void ThroughputOverTime(List<CellResult> cells, string dir)
    {
        foreach (string level in Levels)
        {
            var p = NewPlot(
                $"Vazao ao longo da carga de {TopLabel} documentos - {level}",
                "lote", "documentos por segundo no lote");

            bool any = false;
            foreach (var c in cells.Where(c =>
                c.Level == level && c.Scale == Settings.TopScale &&
                c.Group == "G2a_BatchIndexesFirst" && c.BatchMicros is { Length: > 1 }))
            {
                int batchDocs = ComplexitySpec.For(Enum.Parse<Complexity>(level)).BatchDocs;
                double[] micros = c.BatchMicros!;
                var xs = new double[micros.Length];
                var ys = new double[micros.Length];

                for (int i = 0; i < micros.Length; i++)
                {
                    xs[i] = i;
                    ys[i] = micros[i] > 0 ? batchDocs / (micros[i] / 1e6) : 0;
                }

                var sc = p.Add.Scatter(xs, ys);
                sc.Color = ColorOf(c.Engine);
                sc.LegendText = Label(c.Engine);
                sc.MarkerSize = 0;
                sc.LineWidth = 1;
                any = true;
            }

            if (!any) continue;
            p.ShowLegend(Edge.Top);
            Save(p, dir, $"throughput-over-time-{TopLabel}-{level}");
        }
    }

    // ---- consultas -----------------------------------------------------------

    /// A FIGURA CENTRAL DO EIXO DE COMPLEXIDADE: tempo de engine por consulta em
    /// L1 vs L2 vs L3, com 500k de documentos. O catalogo e identico nos tres
    /// niveis e os campos consultados tem a mesma seletividade -- o que muda e o
    /// custo de chegar neles.
    private static void QueryTimeByComplexity(Cons cons, string dir)
    {
        var p = NewPlot(
            "Tempo de engine por consulta x nivel de complexidade, " + TopLabel + " documentos (Nivel A)",
            "", "tempo de engine por execucao");
        UseLogY(p);

        var bars = new List<Bar>();
        var ticks = new List<Tick>();
        double pos = 0;

        foreach (var q in Queries.All)
        {
            double start = pos;
            foreach (string level in Levels)
                foreach (string engine in (string[])[Pg, Mo])
                {
                    double us = Aggregate.Get(cons, engine, level, Settings.TopScale,
                        "engine_us_per_op", "G4_Reads", q.Id);
                    if (double.IsNaN(us) || us <= 0) { pos += 1; continue; }

                    bars.Add(new Bar
                    {
                        Position = pos,
                        Value = Log(us),
                        FillColor = ColorOf(engine).WithAlpha(AlphaOf(level))
                    });
                    pos += 1;
                }

            ticks.Add(new Tick((start + pos - 1) / 2, q.Id));
            pos += 1.5;   // respiro entre consultas
        }

        if (bars.Count == 0) { Console.WriteLine("  (sem dados para query-by-complexity)"); return; }

        p.Add.Bars(bars);
        p.Axes.Bottom.TickGenerator = new ScottPlot.TickGenerators.NumericManual([.. ticks]);
        LegendByEngineAndLevel(p);
        Save(p, dir, "query-time-by-complexity", 1500, 700);
    }

    /// A OUTRA FIGURA CENTRAL: o custo de detoast isolado.
    ///
    /// A Q9 projeta 4 campos de 1000 documentos e a Q10 varre a base inteira sem
    /// indice. Nos dois casos o PostgreSQL precisa remontar e descomprimir o
    /// jsonb INTEIRO para extrair um campo -- nao existe acesso por caminho em
    /// jsonb vindo do TOAST. A Q2, indexada, e o controle: o valor esta dentro do
    /// indice e o filtro nao detoasta.
    private static void DetoastCost(Cons cons, string dir)
    {
        var p = NewPlot(
            "Custo de detoast: Q2 (indexada, controle) vs Q9 (projecao) vs Q10 (varredura)",
            "", "tempo de engine por execucao");
        UseLogY(p);

        var bars = new List<Bar>();
        var ticks = new List<Tick>();
        double pos = 0;

        foreach (string qid in (string[])["Q2", "Q9", "Q10"])
        {
            double start = pos;
            foreach (string level in Levels)
                foreach (string engine in (string[])[Pg, Mo])
                {
                    double us = Aggregate.Get(cons, engine, level, Settings.TopScale,
                        "engine_us_per_op", "G4_Reads", qid);
                    if (double.IsNaN(us) || us <= 0) { pos += 1; continue; }

                    bars.Add(new Bar
                    {
                        Position = pos,
                        Value = Log(us),
                        FillColor = ColorOf(engine).WithAlpha(AlphaOf(level))
                    });
                    pos += 1;
                }
            ticks.Add(new Tick((start + pos - 1) / 2, qid));
            pos += 1.5;
        }

        if (bars.Count == 0) { Console.WriteLine("  (sem dados para detoast-cost)"); return; }

        p.Add.Bars(bars);
        p.Axes.Bottom.TickGenerator = new ScottPlot.TickGenerators.NumericManual([.. ticks]);
        LegendByEngineAndLevel(p);
        Save(p, dir, "detoast-cost-q9-q10", 1250, 650);
    }

    private static void QueryTimeAtScale(Cons cons, string dir, int scale)
    {
        var p = NewPlot(
            $"Tempo de engine por consulta, L3 com {scale / 1000}k documentos (Nivel A)",
            "", "tempo de engine por execucao");
        UseLogY(p);

        var bars = new List<Bar>();
        var ticks = new List<Tick>();
        double pos = 0;

        foreach (var q in Queries.All)
        {
            double start = pos;
            foreach (string engine in (string[])[Pg, Mo])
            {
                double us = Aggregate.Get(cons, engine, "L3", scale,
                    "engine_us_per_op", "G4_Reads", q.Id);
                if (double.IsNaN(us) || us <= 0) { pos += 1; continue; }

                bars.Add(new Bar { Position = pos, Value = Log(us), FillColor = ColorOf(engine) });
                pos += 1;
            }
            ticks.Add(new Tick((start + pos - 1) / 2, q.Id));
            pos += 1;
        }

        if (bars.Count == 0) return;

        p.Add.Bars(bars);
        p.Axes.Bottom.TickGenerator = new ScottPlot.TickGenerators.NumericManual([.. ticks]);
        foreach (string e in (string[])[Pg, Mo])
            p.Legend.ManualItems.Add(new LegendItem { LabelText = Label(e), FillColor = ColorOf(e) });
        p.ShowLegend(Edge.Right);
        Save(p, dir, $"query-time-scale-{scale}");
    }

    // ---- espaco --------------------------------------------------------------

    private static void DiskSize(Cons cons, string dir)
    {
        var p = NewPlot(
            "Espaco em disco com " + TopLabel + " documentos: dados e indices (Nivel espaco)",
            "", "GiB");

        var bars = new List<Bar>();
        var ticks = new List<Tick>();
        double pos = 0;
        const double gib = 1024.0 * 1024 * 1024;

        foreach (string level in Levels)
            foreach (string engine in (string[])[Pg, Mo])
            {
                double data = Aggregate.Get(cons, engine, level, Settings.TopScale,
                    "data_bytes", "G4_Reads");
                double idx = Aggregate.Get(cons, engine, level, Settings.TopScale,
                    "index_bytes", "G4_Reads");
                if (double.IsNaN(data)) { pos += 1; continue; }
                if (double.IsNaN(idx)) idx = 0;

                bars.Add(new Bar { Position = pos, Value = data / gib, FillColor = ColorOf(engine) });
                bars.Add(new Bar
                {
                    Position = pos,
                    ValueBase = data / gib,
                    Value = (data + idx) / gib,
                    FillColor = ColorOf(engine).WithAlpha(0.45)
                });

                ticks.Add(new Tick(pos, $"{level}\n{(engine == Pg ? "PG" : "Mongo")}"));
                pos += 1;
            }

        if (bars.Count == 0) { Console.WriteLine("  (sem dados para disk-size)"); return; }

        p.Add.Bars(bars);
        p.Axes.Bottom.TickGenerator = new ScottPlot.TickGenerators.NumericManual([.. ticks]);
        p.Axes.Margins(bottom: 0);
        LegendByEngine(p, "dados", "indices");
        Save(p, dir, "disk-size-stacked", 1250, 650);
    }

    /// Razao de compressao e chunks de TOAST por documento, por nivel. A contagem
    /// de chunks e o que EXPLICA o comportamento de leitura nos niveis maiores,
    /// e so existe no lado do PostgreSQL.
    private static void CompressionAndToast(Cons cons, string dir)
    {
        var p = NewPlot(
            "Compressao efetiva e chunks de TOAST por documento, por nivel",
            "", "razao de compressao (x)  /  chunks por documento");

        var bars = new List<Bar>();
        var ticks = new List<Tick>();
        double pos = 0;

        foreach (string level in Levels)
        {
            double pgRatio = Aggregate.Get(cons, Pg, level, Settings.TopScale,
                "toast_compression_ratio", "G4_Reads");
            double moRatio = Aggregate.Get(cons, Mo, level, Settings.TopScale,
                "compression_ratio", "G4_Reads");
            double chunks = Aggregate.Get(cons, Pg, level, Settings.TopScale,
                "toast_chunks_per_doc", "G4_Reads");

            if (!double.IsNaN(pgRatio))
            {
                bars.Add(new Bar { Position = pos, Value = pgRatio, FillColor = PgColor });
                ticks.Add(new Tick(pos, $"{level}\nPG lz4")); pos += 1;
            }
            if (!double.IsNaN(moRatio))
            {
                bars.Add(new Bar { Position = pos, Value = moRatio, FillColor = MoColor });
                ticks.Add(new Tick(pos, $"{level}\nWT snappy")); pos += 1;
            }
            if (!double.IsNaN(chunks))
            {
                bars.Add(new Bar
                {
                    Position = pos, Value = chunks,
                    FillColor = PgColor.WithAlpha(0.45)
                });
                ticks.Add(new Tick(pos, $"{level}\nchunks")); pos += 1;
            }
            pos += 1;
        }

        if (bars.Count == 0) { Console.WriteLine("  (sem dados para compression-toast)"); return; }

        p.Add.Bars(bars);
        p.Axes.Bottom.TickGenerator = new ScottPlot.TickGenerators.NumericManual([.. ticks]);
        p.Axes.Margins(bottom: 0);
        Save(p, dir, "compression-and-toast-by-level");
    }

    private static void IndexBuildTime(Cons cons, string dir)
    {
        var p = NewPlot(
            "Tempo de construcao de indice, " + TopLabel + " documentos em L3",
            "", "segundos");

        var bars = new List<Bar>();
        var ticks = new List<Tick>();
        double pos = 0;

        foreach (string idx in (string[])["id", "status_created", "city", "tags", "skus"])
        {
            double start = pos;
            foreach (string engine in (string[])[Pg, Mo])
            {
                double sec = Aggregate.Get(cons, engine, "L3", Settings.TopScale,
                    $"build_seconds.{idx}", "G2b_BatchIndexesAfter");
                if (double.IsNaN(sec)) { pos += 1; continue; }

                bars.Add(new Bar { Position = pos, Value = sec, FillColor = ColorOf(engine) });
                pos += 1;
            }
            ticks.Add(new Tick((start + pos - 1) / 2, idx));
            pos += 1;
        }

        if (bars.Count == 0) { Console.WriteLine("  (sem dados para index-build-time)"); return; }

        p.Add.Bars(bars);
        p.Axes.Bottom.TickGenerator = new ScottPlot.TickGenerators.NumericManual([.. ticks]);
        p.Axes.Margins(bottom: 0);
        foreach (string e in (string[])[Pg, Mo])
            p.Legend.ManualItems.Add(new LegendItem { LabelText = Label(e), FillColor = ColorOf(e) });
        p.ShowLegend(Edge.Right);
        Save(p, dir, "index-build-time");
    }

    /// O GAP entre o Nivel A e o Nivel D quantifica o custo de driver e de
    /// serializacao -- e e onde a assimetria estrutural aparece: o jsonb paga
    /// parse NO SERVIDOR (dentro do Nivel A), o BSON paga NO CLIENTE (fora dele).
    private static void LevelAVsLevelD(Cons cons, string dir)
    {
        var p = NewPlot(
            "Nivel A (tempo de engine) vs Nivel D (wall-clock do cliente), L3 com " + TopLabel + "",
            "", "microssegundos por execucao");
        UseLogY(p);

        var bars = new List<Bar>();
        var ticks = new List<Tick>();
        double pos = 0;

        foreach (var q in Queries.All)
        {
            double start = pos;
            foreach (string engine in (string[])[Pg, Mo])
            {
                double a = Aggregate.Get(cons, engine, "L3", Settings.TopScale,
                    "engine_us_per_op", "G4_Reads", q.Id);
                double d = Aggregate.Get(cons, engine, "L3", Settings.TopScale,
                    "client_mean_us", "G4_Reads", q.Id);
                if (double.IsNaN(a) || double.IsNaN(d) || a <= 0 || d <= 0) { pos += 1; continue; }

                bars.Add(new Bar { Position = pos, Value = Log(a), FillColor = ColorOf(engine) });
                bars.Add(new Bar
                {
                    Position = pos, ValueBase = Log(a), Value = Log(d),
                    FillColor = ColorOf(engine).WithAlpha(0.35)
                });
                pos += 1;
            }
            ticks.Add(new Tick((start + pos - 1) / 2, q.Id));
            pos += 1;
        }

        if (bars.Count == 0) { Console.WriteLine("  (sem dados para level-a-vs-d)"); return; }

        p.Add.Bars(bars);
        p.Axes.Bottom.TickGenerator = new ScottPlot.TickGenerators.NumericManual([.. ticks]);
        LegendByEngine(p, "Nivel A (engine)", "Nivel D (cliente)");
        Save(p, dir, "level-a-vs-level-d-gap", 1250, 650);
    }

    // ---- utilitario de figura agrupada --------------------------------------

    private static void GroupedByLevelAndScale(Cons cons, string dir, string metric,
        string group, string title, string yLabel, string name)
    {
        var p = NewPlot(title, "documentos na base", yLabel);

        foreach (string level in Levels)
            foreach (string engine in (string[])[Pg, Mo])
            {
                var xs = new List<double>();
                var ys = new List<double>();

                foreach (int scale in Scales)
                {
                    double v = Aggregate.Get(cons, engine, level, scale, metric, group);
                    if (double.IsNaN(v)) continue;
                    xs.Add(Log(scale));
                    ys.Add(v);
                }

                if (xs.Count == 0) continue;

                var sc = p.Add.Scatter(xs.ToArray(), ys.ToArray());
                sc.Color = ColorOf(engine);
                sc.LegendText = $"{Label(engine)} - {level}";
                sc.MarkerSize = 8;
                sc.LineWidth = level == "L1" ? 1 : level == "L2" ? 2 : 3;
            }

        p.Axes.Bottom.TickGenerator = new ScottPlot.TickGenerators.NumericAutomatic
        {
            LabelFormatter = x => $"{Math.Pow(10, x) / 1000:0.#}k"
        };
        p.ShowLegend(Edge.Right);
        Save(p, dir, name);
    }
}
