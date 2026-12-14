using System.Globalization;
using System.Text;
using Bench;

namespace Bench.Report;

public static class Program
{
    private const string Pg = "Postgres";
    private const string Mo = "Mongo";
    private static readonly string[] Levels = ["L1", "L2", "L3"];
    private static readonly int[] Scales = Settings.Scales;
    private static string TopLabel => Settings.ScaleLabel(Settings.TopScale);

    public static int Main(string[] args)
    {
        string results = args.FirstOrDefault(a => !a.StartsWith("--"))
            ?? Environment.GetEnvironmentVariable("BENCH_RESULTS")
            ?? "results";

        Console.WriteLine($"lendo celulas de {results}/raw");
        var cells = Aggregate.LoadCells(results);
        var volumes = Aggregate.LoadVolumes(results);

        if (cells.Count == 0)
        {
            Console.Error.WriteLine(
                "nenhuma celula em results/raw. Rode ./scripts/run-all.sh primeiro.");
            return 1;
        }

        int passes = cells.Select(c => c.Pass).Distinct().Count();
        Console.WriteLine($"{cells.Count} celulas, {passes} passagem(ns)");

        var tidy = Aggregate.Tidy(cells, volumes);
        var cons = Aggregate.Consolidate(tidy);

        Console.WriteLine("escrevendo CSVs");
        Aggregate.WriteCsv(Path.Combine(results, "aggregated", "tidy.csv"), tidy);
        Aggregate.WriteConsolidated(Path.Combine(results, "aggregated", "consolidado.csv"), cons);
        Aggregate.WriteBatchSeries(Path.Combine(results, "aggregated", "lotes.csv"), cells);
        Console.WriteLine($"  tidy.csv ({tidy.Count} linhas)");
        Console.WriteLine($"  consolidado.csv ({cons.Count} linhas)");

        Console.WriteLine("renderizando figuras");
        try
        {
            Figures.All(cons, cells, Path.Combine(results, "figures"));
        }
        catch (Exception ex)
        {
            // As figuras sao apresentacao; os dados crus e os CSVs sao o resultado.
            // Uma falha de renderizacao nao pode destruir a rodada.
            Console.Error.WriteLine($"  ! figuras falharam: {ex.Message}");
        }

        Console.WriteLine("escrevendo relatorio");
        string md = BuildReport(cells, cons, volumes, passes);
        File.WriteAllText(Path.Combine(results, "relatorio.md"), md, new UTF8Encoding(false));
        Console.WriteLine($"  relatorio.md ({md.Split('\n').Length} linhas)");

        return 0;
    }

    // =========================================================================

    private static string BuildReport(List<CellResult> cells,
        List<Aggregate.Consolidated> cons, Dictionary<string, long> volumes, int passes)
    {
        var sb = new StringBuilder();
        var meta = cells.Select(c => c.Metadata).FirstOrDefault(m => m is not null);

        sb.AppendLine("# PostgreSQL (JSONB) vs MongoDB — dados semiestruturados");
        sb.AppendLine();
        sb.AppendLine($"Gerado em {DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC a partir de " +
                      $"{cells.Count} células e {passes} passagem(ns).");
        sb.AppendLine();

        // ---- 1. prova de paridade -------------------------------------------
        Section(sb, "1. Prova de paridade de configuração");

        var broken = cells.Where(c => c.ParityProblems.Count > 0).ToList();
        if (broken.Count > 0)
        {
            sb.AppendLine("> **ATENÇÃO.** " + broken.Count + " célula(s) foram abortadas por " +
                          "configuração fora da matriz de paridade. Os números destas células " +
                          "não existem, e é assim que deve ser: medir sob configuração desigual " +
                          "produz um resultado que parece válido e não é.");
            sb.AppendLine();
            foreach (var c in broken.Take(10))
            {
                sb.AppendLine($"- `{c.Key}`:");
                foreach (string p in c.ParityProblems) sb.AppendLine($"  - {p}");
            }
            sb.AppendLine();
        }
        else
        {
            sb.AppendLine($"Todas as {cells.Count} células passaram pela conferência automática " +
                          $"da matriz de paridade: **{Capture.PostgresRowCount} parâmetros " +
                          $"conferidos no PostgreSQL** e **{Capture.MongoRowCount} no MongoDB**, " +
                          "cada um com o valor esperado *e* com `source` indicando que veio do " +
                          "arquivo de configuração, não do default.");
            sb.AppendLine();
            sb.AppendLine("A segunda metade da conferência é a que importa: um `shared_buffers` " +
                          "com o valor certo mas `source='default'` significaria que o arquivo " +
                          "de configuração não está em vigor e que acertamos por coincidência. " +
                          "Os dumps completos estão em `results/config/`.");
            sb.AppendLine();
        }

        // ---- 2. portao de correcao ------------------------------------------
        Section(sb, "2. Correção antes de desempenho");

        var divergences = CrossCheck(cells);
        if (divergences.Count > 0)
        {
            sb.AppendLine("> **ATENÇÃO.** As duas engines devolveram resultados diferentes " +
                          "nas consultas abaixo. Nenhuma comparação de desempenho nelas vale: " +
                          "uma engine que devolve menos linhas roda mais rápido, e isso " +
                          "apareceria como vitória.");
            sb.AppendLine();
            foreach (string d in divergences.Take(20)) sb.AppendLine($"- {d}");
            sb.AppendLine();
        }
        else
        {
            int compared = cells.Count(c => c.QueryOutcomes.Count > 0);
            sb.AppendLine($"As contagens e os checksums das {compared} células de leitura são " +
                          "idênticos entre PostgreSQL e MongoDB. O checksum cobre a sequência " +
                          "inteira das repetições, não uma só: cada repetição usa parâmetros " +
                          "diferentes (repetir o mesmo lookup 30 vezes mediria uma linha " +
                          "completamente aquecida) e as duas engines recebem a mesma sequência.");
            sb.AppendLine();
        }

        // ---- 3. o que foi e o que NAO foi medido ----------------------------
        Section(sb, "3. O que estes números são, e o que não são");

        sb.AppendLine("| Nível | O que mede | Papel |");
        sb.AppendLine("|---|---|---|");
        sb.AppendLine("| **A** | Tempo interno de execução, dos contadores do servidor " +
                      "(`pg_stat_statements` + `pg_stat_io` / `latencyStats` + `wiredTiger.log`) | " +
                      "**métrica primária** |");
        sb.AppendLine("| **B** | Trabalho realizado (`EXPLAIN ANALYZE` / `executionStats`), " +
                      "em passagem separada | diagnóstico |");
        sb.AppendLine("| **C** | Recursos do container do SGBD (cgroup v2) | " +
                      "a mais robusta: imune a throttling térmico |");
        sb.AppendLine("| **D** | Wall-clock do cliente | **secundário**, nunca manchete |");
        sb.AppendLine();

        sb.AppendLine("### Não foi medido, e o relatório diz com todas as letras");
        sb.AppendLine();
        sb.AppendLine("- **Vazão de leitura (grupo principal).** Com cliente único, vazão de leitura é apenas o " +
                      "inverso da latência, não uma medida independente: vazão real exige " +
                      "clientes concorrentes disputando a engine. Para leitura o relatório " +
                      "apresenta **latência**. A vazão de leitura com clientes simultâneos só existe " +
                      "na seção 8, e apenas se a etapa de concorrência foi executada. Para inserção o " +
                      "problema não existe — o lote produz vazão genuína com um cliente só.");
        sb.AppendLine("- **Tempo da carga de setup** que prepara a base para as consultas: roda " +
                      "sem instrumentação, por decisão de desenho.");
        sb.AppendLine("- **Tempo de rede.**");
        if (passes < 2)
            sb.AppendLine("- **Coeficiente de variação.** Com **uma única passagem não existe " +
                          "CV**. Os números abaixo são de uma execução, não médias estáveis. " +
                          "Rode `./scripts/run-all.sh --pass 2` para acumular estatística.");
        sb.AppendLine();

        sb.AppendLine("### Diferenças de arquitetura, declaradas e não \"corrigidas\"");
        sb.AppendLine();
        sb.AppendLine("Forçar paridade aqui distorceria as engines:");
        sb.AppendLine();
        sb.AppendLine("1. **Onde o JSON é convertido.** O PostgreSQL recebe *texto JSON* e converte " +
                      "para jsonb **no servidor**: é trabalho do SGBD e está dentro do Nível A. O " +
                      "MongoDB recebe BSON já codificado; a conversão é do **driver**, no cliente. " +
                      "Não é desigualdade da medição: a fronteira é o processo do servidor, a " +
                      "mesma para os dois, e cada protocolo coloca a conversão de um lado. O " +
                      "resultado descreve o trabalho de cada SGBD, e não o custo total de uma " +
                      "aplicação.");
        sb.AppendLine("2. **Granularidade da compressão.** O PostgreSQL comprime *um atributo " +
                      "jsonb por vez*; o WiredTiger comprime *blocos contendo vários " +
                      "documentos*, e portanto explora redundância entre documentos vizinhos " +
                      "que o PostgreSQL não vê.");
        sb.AppendLine("3. **Acesso parcial ao documento.** Com armazenamento out-of-line, o " +
                      "PostgreSQL remonta e descomprime o jsonb **inteiro** para extrair " +
                      "qualquer campo. É o que as figuras de detoast medem.");
        sb.AppendLine("4. **Atomicidade do lote.** Um `INSERT` multi-linha é uma transação " +
                      "atômica; um `insert_many` não é atômico entre documentos em nenhum modo. " +
                      "O PostgreSQL faz estritamente *mais* trabalho.");
        sb.AppendLine();

        // ---- 4. calibracao do regime de TOAST -------------------------------
        Section(sb, "4. Calibração verificada dos três níveis");

        sb.AppendLine("Os três níveis existem para cair em três regimes de armazenamento " +
                      "diferentes do PostgreSQL. Se um nível não caiu onde devia, os três não " +
                      "medem três coisas diferentes e o eixo de complexidade perde o sentido — " +
                      "então isto é verificado, não presumido.");
        sb.AppendLine();
        sb.AppendLine("| Nível | Chunks de TOAST/doc | Esperado | Armazenado | Lógico | Compressão |");
        sb.AppendLine("|---|---|---|---|---|---|");

        foreach (string level in Levels)
        {
            var t = cells.FirstOrDefault(c =>
                c.Level == level && c.Engine == Pg && c.Toast is { Docs: > 0 })?.Toast;
            var (lo, hi) = ToastRegime.Expected(Enum.Parse<Complexity>(level));

            if (t is null)
            {
                sb.AppendLine($"| {level} | não medido | {lo:N1}–{hi:N1} | — | — | — |");
                continue;
            }

            string ok = t.ChunksPerDoc >= lo && t.ChunksPerDoc <= hi ? "" : " ⚠";
            sb.AppendLine($"| {level} | {t.ChunksPerDoc:N2}{ok} | {lo:N1}–{hi:N1} | " +
                          $"{t.StoredAvgBytes:N0} B | {t.LogicalAvgBytes:N0} B | " +
                          $"{t.CompressionRatio:N2}× |");
        }
        sb.AppendLine();
        sb.AppendLine("Os três níveis ficam **fora da linha**: o lz4 comprime este JSON pouco " +
                      "em documentos pequenos (a razão cresce com o tamanho), então até o L1 " +
                      "passa de 2032 B depois de comprimido. O eixo mede portanto a " +
                      "**intensidade** de TOAST, não a presença dele; o controle de detoast é " +
                      "a Q2 (indexada) dentro de cada nível. No MongoDB não há equivalente: o " +
                      "documento é sempre contíguo dentro do bloco comprimido do WiredTiger, " +
                      "e essa ausência é justamente a diferença arquitetural que o eixo mede.");
        sb.AppendLine();

        // ---- 5. equivalencia de indice --------------------------------------
        Section(sb, "5. Equivalência de índice");

        sb.AppendLine("Se o GIN sobre `doc_skus(doc)` e o multikey `{\"items.sku\":1}` " +
                      "divergirem, os dois lados indexaram coisas diferentes e a comparação de " +
                      "consulta não vale.");
        sb.AppendLine();
        sb.AppendLine("| Nível | Índice | PostgreSQL | MongoDB | Razão |");
        sb.AppendLine("|---|---|---|---|---|");

        foreach (string level in Levels)
            foreach (string idx in (string[])["tags", "skus", "id"])
            {
                double p = Aggregate.Get(cons, Pg, level, Settings.TopScale, $"entries.{idx}", "G4_Reads");
                double m = Aggregate.Get(cons, Mo, level, Settings.TopScale, $"entries.{idx}", "G4_Reads");
                if (double.IsNaN(p) && double.IsNaN(m)) continue;

                string ratio = p > 0 && m > 0 ? $"{p / m:N3}×" : "—";
                string flag = p > 0 && m > 0 && (p / m < 0.98 || p / m > 1.02) ? " ⚠" : "";
                sb.AppendLine($"| {level} | {idx} | {Num(p)} | {Num(m)} | {ratio}{flag} |");
            }
        sb.AppendLine();

        // ---- 6. insercao ----------------------------------------------------
        Section(sb, "6. Inserção");

        sb.AppendLine("### A decomposição que torna a comparação justa");
        sb.AppendLine();
        sb.AppendLine("Para um `COMMIT`, o `ProcessUtility` do PostgreSQL apenas marca o estado " +
                      "da transação; o `XLogFlush()` — o fsync — roda em " +
                      "`finish_xact_command()`, **depois** que o hook do `pg_stat_statements` " +
                      "parou o cronômetro. **O custo de durabilidade do PostgreSQL não aparece " +
                      "em nenhuma entrada do `pg_stat_statements`.** No MongoDB a espera de " +
                      "journal do `j:true` ocorre *dentro* do comando e já está em " +
                      "`latencyStats.writes`. Somar `INSERT` + `COMMIT` daria ao PostgreSQL um " +
                      "número que exclui o fsync contra um número do Mongo que o inclui.");
        sb.AppendLine();
        sb.AppendLine("Então cada lado é decomposto em **trabalho** + **espera de durabilidade**, " +
                      "de contadores nativos: `pg_stat_statements` + `pg_stat_io` " +
                      "(`object='wal'`) de um lado, `latencyStats.writes` + " +
                      "`wiredTiger.log` do outro.");
        sb.AppendLine();
        sb.AppendLine("**A divisão só é mensurável no PostgreSQL.** Lá a atribuição é exata: o " +
                      "`pg_stat_io` separa por tipo de backend, e o `walwriter` fica fora da " +
                      "conta. No MongoDB o contador de sync do WiredTiger é **global entre as " +
                      "threads** e inclui o flusher de journal em segundo plano, e a margem " +
                      "não é estável: repetindo a *mesma* célula, a razão sync ÷ latência foi " +
                      "de 57 % para 116 % em L1 e de 103 % para 208 % em L3. Por isso o " +
                      "relatório mostra, para o MongoDB, **só o total** (`n/d` na divisão). " +
                      "**O total, que é o que se compara, é exato nos dois lados.**");
        sb.AppendLine();

        EngineTable(sb, cons, "Inserção em lote (W2, índices já criados) — Nível A",
            "G2a_BatchIndexesFirst",
            [("trabalho por lote", "work_us_per_op"),
             ("durabilidade por lote", "durability_us_per_op"),
             ("total por lote", "engine_us_per_op"),
             ("docs/s", "docs_per_second")]);

        EngineTable(sb, cons, "Inserção em lote — Nível C e log de escrita",
            "G2a_BatchIndexesFirst",
            [("CPU s/mil docs", "cpu_seconds_per_thousand"),
             ("bytes escritos/doc", "write_bytes_per_doc"),
             ("WAL ou journal bytes/doc", "log_bytes_per_doc"),
             ("amplificação de escrita", "write_amplification")]);

        EngineTable(sb, cons, "Inserção unitária (W1) — latência do cliente",
            "G1_InsertSingle",
            [("p50", "client_p50_us"), ("p95", "client_p95_us"),
             ("p99", "client_p99_us")]);

        // ---- 7. consultas ---------------------------------------------------
        Section(sb, "7. Consultas");

        sb.AppendLine("Tempo de engine por execução (Nível A) com " + TopLabel + " de " +
                      "documentos. O catálogo é idêntico nos três níveis e os campos " +
                      "consultados têm a mesma seletividade — o que muda é o custo de chegar " +
                      "até eles.");
        sb.AppendLine();
        sb.AppendLine("| Consulta | " + string.Join(" | ",
            Levels.SelectMany(l => (string[])[$"{l} PG", $"{l} Mongo"])) + " |");
        sb.AppendLine("|---" + string.Concat(Enumerable.Repeat("|---", Levels.Length * 2)) + "|");

        foreach (var q in Queries.All)
        {
            var cols = new List<string>();
            foreach (string level in Levels)
                foreach (string engine in (string[])[Pg, Mo])
                    cols.Add(Dur(Aggregate.Get(cons, engine, level, Settings.TopScale,
                        "engine_us_per_op", "G4_Reads", q.Id)));

            sb.AppendLine($"| **{q.Id}** {q.Description} | {string.Join(" | ", cols)} |");
        }
        sb.AppendLine();

        sb.AppendLine("### Onde o eixo de complexidade age");
        sb.AppendLine();
        sb.AppendLine("- **Nos índices, não aparece.** Q2 e Q3 filtram por índice de expressão " +
                      "e o valor está dentro do índice: o filtro não detoasta.");
        sb.AppendLine("- **Na projeção, aparece.** Q9 materializa 1000 documentos projetando 4 " +
                      "campos — mas no PostgreSQL extrair qualquer campo força o detoast " +
                      "completo, enquanto o Mongo projeta do documento contíguo.");
        sb.AppendLine("- **No full scan, aparece inteiro.** Q10 detoasta " + TopLabel + " documentos; em L3 " +
                      "são ~33 GiB descomprimidos atravessando a engine.");
        sb.AppendLine();
        sb.AppendLine("Os três níveis de resultado de consulta têm contrato de tamanho " +
                      "declarado: `Count` avalia o predicado por inteiro sem transferir nada, " +
                      "`Documents` tem `LIMIT` explícito, `Aggregate` devolve poucas linhas por " +
                      "construção. Sem isso, a Q4 (que casa ~25% dos documentos) transferiria " +
                      "~17 GiB por execução em L3 e a medição passaria a ser de rede.");
        sb.AppendLine();

        // ---- 8. concorrencia ------------------------------------------------
        var concCells = cells.Where(c => c.Clients > 0).ToList();
        if (concCells.Count > 0)
        {
            Section(sb, "8. Concorrência");

            int concScale = concCells.Max(c => c.Scale);
            int[] ks = [.. concCells.Select(c => c.Clients).Distinct().OrderBy(x => x)];

            sb.AppendLine($"Carga com N clientes simultâneos sobre {Settings.ScaleLabel(concScale)} " +
                          "documentos. Cada janela tem **tempo fixo** e a vazão é **operações " +
                          "completadas ÷ duração real da janela** (até o último término, e não só " +
                          "até o prazo: numa varredura de segundos, cortar no prazo inflaria o " +
                          "número). Antes de cada janela a consulta roda sequencialmente e o " +
                          "resultado é guardado; sob concorrência, **todo** resultado tem de ser " +
                          "idêntico. O servidor conta as mesmas operações que os clientes " +
                          "completaram, o que prova que o Nível A mede esta janela.");
            sb.AppendLine();

            string[] cargas = ["Q2", "Q4", "Q10", "W1", "W2"];
            string GroupOf(string wid, int k) =>
                (wid.StartsWith('W') ? "G5_ConcurrentWrites" : "G5_ConcurrentReads") + "_c" + k;

            foreach (string level in Levels)
            {
                if (!concCells.Any(c => c.Level == level)) continue;

                sb.AppendLine($"#### Vazão em {level} (operações/s; W1 e W2 em documentos/s; lote do W2 de " +
                              $"{Settings.ConcurrencyBatchDocs(ComplexitySpec.For(Enum.Parse<Complexity>(level)))} documentos)");
                sb.AppendLine();
                sb.AppendLine("| Carga | Engine | " + string.Join(" | ", ks.Select(k => $"{k} cl.")) +
                              $" | {ks[^1]} ÷ {ks[0]} |");
                sb.AppendLine("|---|---|" + string.Concat(Enumerable.Repeat("---|", ks.Length + 1)));

                foreach (string wid in cargas)
                    foreach (string engine in (string[])[Pg, Mo])
                    {
                        string metric = wid.StartsWith('W') ? "throughput_docs_s" : "throughput_ops_s";
                        var v = ks.Select(k => Aggregate.Get(cons, engine, level, concScale,
                            metric, GroupOf(wid, k), wid)).ToArray();
                        if (v.All(double.IsNaN)) continue;

                        string ratio = v[0] > 0 && v[^1] > 0 ? $"{v[^1] / v[0]:N1}×" : "—";
                        sb.AppendLine($"| {wid} | {engine} | {string.Join(" | ", v.Select(Num))} | {ratio} |");
                    }
                sb.AppendLine();
            }

            sb.AppendLine("#### Leituras: tempo no servidor por operação e CPU do banco por operação");
            sb.AppendLine();
            sb.AppendLine("| Nível | Consulta | Engine | " +
                          string.Join(" | ", ks.Select(k => $"{k} cl.")) + " |");
            sb.AppendLine("|---|---|---|" + string.Concat(Enumerable.Repeat("---|", ks.Length)));
            foreach (string level in Levels)
                foreach (string wid in (string[])["Q2", "Q4", "Q10"])
                    foreach (string engine in (string[])[Pg, Mo])
                    {
                        var cel = ks.Select(k =>
                        {
                            double us = Aggregate.Get(cons, engine, level, concScale,
                                "engine_us_per_op", GroupOf(wid, k), wid);
                            double cpu = Aggregate.Get(cons, engine, level, concScale,
                                "cpu_seconds_per_op", GroupOf(wid, k), wid);
                            return double.IsNaN(us) ? "não medido"
                                : $"{Dur(us)} · {(double.IsNaN(cpu) ? "?" : Num(cpu * 1000))} ms CPU";
                        }).ToArray();
                        if (cel.All(x => x == "não medido")) continue;
                        sb.AppendLine($"| {level} | {wid} | {engine} | {string.Join(" | ", cel)} |");
                    }
            sb.AppendLine();

            sb.AppendLine("**Escritas: sem tempo por operação no servidor.** No PostgreSQL o fsync do " +
                          "commit em grupo é feito por um dos backends, e os demais esperam fora do " +
                          "`pg_stat_statements` e do `pg_stat_io`, então o tempo por operação " +
                          "subestimaria a espera deles. No MongoDB a espera está dentro do comando. " +
                          "A vazão não sofre disso, e por isso é o que se reporta.");
            sb.AppendLine();
            sb.AppendLine("**Validação.** A fração de CPU do próprio cliente e o estrangulamento do " +
                          "banco por janela aparecem nos avisos por célula: um cliente acima de 80 % " +
                          "da CPU significa que a vazão pode ser a do harness, não a do banco. Isso é " +
                          "instrumento de validação; a fronteira da medição continua sendo o SGBD.");
            sb.AppendLine();
        }

        // ---- 9. espaco em disco ---------------------------------------------
        Section(sb, "9. Espaço em disco");

        sb.AppendLine("Lido sempre **depois** de descarregar o pendente (`CHECKPOINT` / " +
                      "`fsync`): sem isso parte dos dados ainda está em memória e a comparação " +
                      "é ruído. O `volume` é a pegada real (`du -sb`), que inclui WAL e journal.");
        sb.AppendLine();
        sb.AppendLine("| Nível | Engine | Dados | Índices | Total | B/doc | Volume | Compressão |");
        sb.AppendLine("|---|---|---|---|---|---|---|---|");

        foreach (string level in Levels)
            foreach (string engine in (string[])[Pg, Mo])
            {
                double data = Aggregate.Get(cons, engine, level, Settings.TopScale, "data_bytes", "G4_Reads");
                if (double.IsNaN(data)) continue;

                sb.AppendLine($"| {level} | {engine} | {Mib(data)} | " +
                    $"{Mib(Aggregate.Get(cons, engine, level, Settings.TopScale, "index_bytes", "G4_Reads"))} | " +
                    $"{Mib(Aggregate.Get(cons, engine, level, Settings.TopScale, "total_bytes", "G4_Reads"))} | " +
                    $"{Num(Aggregate.Get(cons, engine, level, Settings.TopScale, "bytes_per_doc", "G4_Reads"))} | " +
                    $"{Mib(Aggregate.Get(cons, engine, level, Settings.TopScale, "volume_bytes", "G4_Reads"))} | " +
                    $"{Num(Aggregate.Get(cons, engine, level, Settings.TopScale, engine == Pg ? "toast_compression_ratio" : "compression_ratio", "G4_Reads"))}× |");
            }
        sb.AppendLine();

        // ---- 10. estabilidade e avisos ---------------------------------------
        Section(sb, "10. Estabilidade e avisos");

        var unstable = cons.Where(c => c.Unstable).ToList();
        if (passes < 2)
        {
            sb.AppendLine("Com **uma passagem** não há coeficiente de variação para calcular. " +
                          "Isto é dito explicitamente em vez de apresentar os números como se " +
                          "fossem estáveis.");
        }
        else if (unstable.Count == 0)
        {
            sb.AppendLine($"Nenhuma célula com CV acima de 5% em {passes} passagens.");
        }
        else
        {
            sb.AppendLine($"**{unstable.Count} célula(s) com CV acima de 5%** em {passes} " +
                          "passagens — instáveis, provavelmente por throttling térmico ou " +
                          "contenção. Tratar com cuidado:");
            sb.AppendLine();
            foreach (var u in unstable.OrderByDescending(u => u.Cv).Take(15))
                sb.AppendLine($"- `{u.Engine} {u.Complexity} {u.Scale} {u.Metric}" +
                              $"{(u.QueryId.Length > 0 ? " " + u.QueryId : "")}`: CV {u.Cv:P1}");
        }
        sb.AppendLine();

        var throttled = cells.Where(c => c.Cgroup is { Available: true } g && g.ThrottleFraction > 0.02).ToList();
        if (throttled.Count > 0)
        {
            sb.AppendLine($"**{throttled.Count} célula(s) com estrangulamento de CPU pelo " +
                          "cgroup acima de 2%.** Parte da latência medida nelas é limite de " +
                          "CPU, não a engine:");
            sb.AppendLine();
            foreach (var c in throttled.Take(10))
                sb.AppendLine($"- `{c.Key}`: {c.Cgroup!.ThrottleFraction:P1} dos períodos de cota");
            sb.AppendLine();
        }

        var withWarnings = cells.Where(c => c.Warnings.Count > 0).ToList();
        if (withWarnings.Count > 0)
        {
            sb.AppendLine($"### Avisos por célula ({withWarnings.Count})");
            sb.AppendLine();
            foreach (var c in withWarnings.Take(30))
            {
                sb.AppendLine($"- `{c.Key}`");
                foreach (string w in c.Warnings) sb.AppendLine($"  - {w}");
            }
            sb.AppendLine();
        }

        // ---- 11. figuras ----------------------------------------------------
        Section(sb, "11. Figuras");

        foreach (var (name, caption) in (( string, string )[])
        [
            ("insert-engine-time-vs-scale", "Tempo de engine por documento inserido vs escala"),
            ("insert-work-vs-durability", "Trabalho de engine vs espera de durabilidade"),
            ("insert-cpu-per-thousand", "CPU-segundos por mil documentos"),
            ("insert-write-bytes-per-doc", "Bytes escritos em disco por documento"),
            ("query-time-by-complexity", "**Figura central:** tempo de engine por consulta × nível"),
            ("detoast-cost-q9-q10", "**Figura central:** custo de detoast — Q2 vs Q9 vs Q10"),
            ("disk-size-stacked", "Espaço em disco: dados e índices"),
            ("compression-and-toast-by-level", "Compressão efetiva e chunks de TOAST por nível"),
            ("index-build-time", "Tempo de construção de cada índice"),
            ("level-a-vs-level-d-gap", "Gap Nível A vs Nível D: o custo de driver e serialização")
        ])
        {
            sb.AppendLine($"### {caption}");
            sb.AppendLine();
            sb.AppendLine($"![{caption}](figures/{name}.png)");
            sb.AppendLine();
        }

        if (concCells.Count > 0)
        {
            foreach (var (name, caption) in (( string, string )[])
            [
                ("concurrency-Q2", "Vazão × clientes: Q2 (igualdade indexada)"),
                ("concurrency-Q4", "Vazão × clientes: Q4 (containment em array)"),
                ("concurrency-Q10", "Vazão × clientes: Q10 (varredura completa)"),
                ("concurrency-W1", "Vazão × clientes: inserção unitária"),
                ("concurrency-W2", "Vazão × clientes: inserção em lote")
            ])
            {
                sb.AppendLine($"### {caption}");
                sb.AppendLine();
                sb.AppendLine($"![{caption}](figures/{name}.png)");
                sb.AppendLine();
            }
        }

        // ---- 12. metadados --------------------------------------------------
        Section(sb, "12. Metadados da rodada");

        if (meta is not null)
        {
            sb.AppendLine("| | |");
            sb.AppendLine("|---|---|");
            sb.AppendLine($"| kernel | `{meta.Kernel}` |");
            sb.AppendLine($"| CPU | {meta.CpuModel} |");
            sb.AppendLine($"| imagem PostgreSQL | `{meta.PgImage}` |");
            sb.AppendLine($"| digest | `{meta.PgDigest}` |");
            sb.AppendLine($"| imagem MongoDB | `{meta.MongoImage}` |");
            sb.AppendLine($"| digest | `{meta.MongoDigest}` |");
            sb.AppendLine($"| runtime do harness | {meta.Runtime} |");
            sb.AppendLine($"| perfil de durabilidade | {meta.DurabilityProfile} |");
            sb.AppendLine($"| GC | {(meta.ServerGc ? "server" : "workstation")}, " +
                          $"{(meta.ConcurrentGc ? "concorrente" : "não concorrente")} |");
            sb.AppendLine($"| `.wslconfig` | `{meta.WslConfig}` |");
            sb.AppendLine();
        }

        var versions = cells.GroupBy(c => (c.Engine, c.ServerVersion))
                            .Select(g => $"{g.Key.Engine}: `{g.Key.ServerVersion}`").Distinct();
        sb.AppendLine("Versões dos servidores: " + string.Join(" · ", versions));
        sb.AppendLine();
        sb.AppendLine("---");
        sb.AppendLine();
        sb.AppendLine("Dados crus em `results/raw/` · planos em `results/plans/` · " +
                      "configuração efetiva em `results/config/` · " +
                      "tabela tidy em `results/aggregated/tidy.csv`.");

        return sb.ToString();
    }

    // =========================================================================

    /// Conferencia cruzada RETROATIVA. O portao de correcao roda antes de medir,
    /// com as duas engines de pe; isto confere as celulas que foram MEDIDAS, que
    /// rodaram uma engine por vez. E uma rede de seguranca: se uma divergencia
    /// aparecer aqui e nao la, algo mudou entre o portao e a medicao.
    private static List<string> CrossCheck(List<CellResult> cells)
    {
        var problems = new List<string>();

        foreach (var g in cells
            .Where(c => c.QueryOutcomes.Count > 0)
            .GroupBy(c => (c.Pass, c.Level, c.Scale, c.ColdCache)))
        {
            var pg = g.FirstOrDefault(c => c.Engine == Pg);
            var mo = g.FirstOrDefault(c => c.Engine == Mo);
            if (pg is null || mo is null) continue;

            foreach (var (qid, po) in pg.QueryOutcomes)
            {
                if (!mo.QueryOutcomes.TryGetValue(qid, out var mOut)) continue;

                var d = Verify.Compare(qid,
                    new QueryOutcome(po.Count, po.Checksum),
                    new QueryOutcome(mOut.Count, mOut.Checksum));

                if (d is not null)
                    problems.Add($"`{g.Key.Level}` com {g.Key.Scale:N0} documentos — " +
                                 d.Describe());
            }
        }

        return problems;
    }

    private static void EngineTable(StringBuilder sb, List<Aggregate.Consolidated> cons,
        string title, string group, (string Label, string Metric)[] metrics)
    {
        sb.AppendLine($"#### {title}");
        sb.AppendLine();
        sb.AppendLine("| Nível | Escala | Engine | " +
                      string.Join(" | ", metrics.Select(m => m.Label)) + " |");
        sb.AppendLine("|---|---|---" + string.Concat(Enumerable.Repeat("|---", metrics.Length)) + "|");

        bool any = false;
        foreach (string level in Levels)
            foreach (int scale in Scales)
                foreach (string engine in (string[])[Pg, Mo])
                {
                    var cols = metrics
                        .Select(m => Aggregate.Get(cons, engine, level, scale, m.Metric, group))
                        .ToArray();
                    if (cols.All(double.IsNaN)) continue;

                    any = true;
                    var txt = cols.Select((v, i) =>
                    {
                        string s =
                            metrics[i].Metric.EndsWith("_us_per_op", StringComparison.Ordinal) ||
                            metrics[i].Metric.StartsWith("client_p", StringComparison.Ordinal)
                                ? Dur(v) : Num(v);

                        // MongoDB: a divisao trabalho/durabilidade NAO e mensuravel (o
                        // contador de sync do WiredTiger e global entre threads, com margem
                        // de erro instavel). So o total e exato.
                        if (engine == Mo && !double.IsNaN(v) &&
                            (metrics[i].Metric == "work_us_per_op" ||
                             metrics[i].Metric == "durability_us_per_op"))
                            s = "n/d";
                        return s;
                    });

                    sb.AppendLine($"| {level} | {scale / 1000}k | {engine} | " +
                        string.Join(" | ", txt) + " |");
                }

        if (!any) sb.AppendLine("| — | — | — |" +
            string.Concat(Enumerable.Repeat(" não medido |", metrics.Length)));
        sb.AppendLine();
    }

    private static void Section(StringBuilder sb, string title)
    {
        sb.AppendLine();
        sb.AppendLine("## " + title);
        sb.AppendLine();
    }

    /// "não medido" em vez de 0: zero seria lido como "mediu e deu zero".
    private static string Fmt(double v, string format) =>
        double.IsNaN(v) ? "não medido" : v.ToString(format, CultureInfo.InvariantCulture);

    /// Precisão escolhida pela MAGNITUDE, não fixa.
    ///
    /// As métricas da mesma tabela variam seis ordens de grandeza: CPU-segundos
    /// por mil documentos fica na casa de 0,04 enquanto bytes por documento passa
    /// de 35.000. Um "N1" para todas imprimia `0,0` na coluna inteira de CPU --
    /// uma coluna que sempre mostra zero não informa nada, e pior, parece medição
    /// com resultado nulo em vez de formatação errada.
    private static string Num(double v)
    {
        if (double.IsNaN(v)) return "não medido";

        double a = Math.Abs(v);
        string f = a == 0 ? "0"
                 : a < 0.001 ? "G3"
                 : a < 1 ? "N4"
                 : a < 10 ? "N2"
                 : a < 1000 ? "N1"
                 : "N0";
        return v.ToString(f, CultureInfo.InvariantCulture);
    }

    /// Duração em microssegundos, promovida à unidade legível. Os tempos de
    /// consulta vão de ~60 us (lookup pontual) a ~45 s (desnormalização de array
    /// em L3 com 500k): imprimir tudo em microssegundos daria "45.675.000,0" numa
    /// célula de tabela, que ninguém lê.
    private static string Dur(double micros)
    {
        if (double.IsNaN(micros)) return "não medido";
        if (micros >= 1e6) return $"{micros / 1e6:N2} s";
        if (micros >= 1e3) return $"{micros / 1e3:N2} ms";
        return $"{micros:N1} µs";
    }

    private static string Mib(double bytes) =>
        double.IsNaN(bytes) ? "não medido"
        : bytes >= 1024.0 * 1024 * 1024 ? $"{bytes / 1024 / 1024 / 1024:N2} GiB"
        : $"{bytes / 1024 / 1024:N0} MiB";
}
