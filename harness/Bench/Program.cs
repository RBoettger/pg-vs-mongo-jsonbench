using MongoDB.Bson;
using System.Globalization;
using System.Text;

namespace Bench;

public static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length == 0) { Usage(); return 1; }

        return args[0] switch
        {
            "gen-sample" => GenSample(args),
            "gen-stats" => GenStats(args),
            "gen-budget" => GenBudget(args),
            "run" => Run(args),
            "explain" => Explain(args),
            "control" => Control(args),
            "verify" => VerifyCmd(args),
            "catalog" => Catalog(),
            _ => Unknown(args[0])
        };
    }

    private static int Unknown(string cmd)
    {
        Console.Error.WriteLine($"comando desconhecido: {cmd}");
        Usage();
        return 1;
    }

    private static void Usage() => Console.Error.WriteLine(
        """
        uso: Bench <comando> [opcoes]

          gen-sample [--level L1|L2|L3] [--index N] [--out ARQUIVO]
              Imprime um documento de exemplo. Sem --level, imprime um de cada nivel.

          gen-stats [--n N]
              Gera N documentos de cada nivel e reporta o histograma de tamanho,
              o sha256 do fluxo e a conferencia do piso por documento.

          gen-budget [--n N]
              Orcamento de bytes medido por chave de primeiro nivel, e contagem
              de folhas por documento. Diagnostico de calibracao do gerador.

          run --engine postgres|mongo --level L1|L2|L3 --scale N
              --group G1|G2a|G2b|G3|G4|G5r|G5w [--pass N] [--cold] [--clients N]
              G5r/G5w: leitura/escrita com N clientes simultaneos (--clients).
              Executa UMA celula e grava em results/raw/. Precisa de banco vivo.

          explain --engine ... --level ... --scale N
              Nivel B: planos das 10 consultas, em passagem separada da
              cronometragem. Grava em results/plans/.

          verify [--level L1|L2|L3] [--scale N]
              Portao de correcao: as DUAS engines de pe, mesmas consultas,
              mesmos parametros. Codigo de saida 1 se divergirem. Roda ANTES
              de qualquer medicao.

          catalog
              Imprime o catalogo Q1..Q10 com o par PG/Mongo lado a lado e a
              justificativa de cada uma. Nao precisa de banco.
        """);

    // ---- gen-sample ----------------------------------------------------------

    private static int GenSample(string[] args)
    {
        string? level = Opt(args, "--level");
        long index = long.Parse(Opt(args, "--index") ?? "0", CultureInfo.InvariantCulture);
        string? outPath = Opt(args, "--out");

        Complexity[] levels = level is null
            ? [Complexity.L1, Complexity.L2, Complexity.L3]
            : [Enum.Parse<Complexity>(level, ignoreCase: true)];

        var sb = new StringBuilder();
        foreach (Complexity c in levels)
        {
            var gen = new DocGen(c);
            string doc = gen.Generate(index);
            sb.AppendLine($"=== {c} | indice {index} | {doc.Length} bytes | piso {gen.Spec.MinBytes} ===");
            sb.AppendLine(doc);
            sb.AppendLine();
        }

        if (outPath is not null)
        {
            File.WriteAllText(outPath, sb.ToString(), new UTF8Encoding(false));
            Console.WriteLine($"escrito em {outPath}");
        }
        else
        {
            Console.Write(sb.ToString());
        }

        return 0;
    }

    // ---- gen-stats -----------------------------------------------------------

    private static int GenStats(string[] args)
    {
        int n = int.Parse(Opt(args, "--n") ?? "20000", CultureInfo.InvariantCulture);

        Console.WriteLine($"Gerando {n:N0} documentos por nivel (seed {Settings.Seed}).");
        Console.WriteLine();

        foreach (Complexity c in (Complexity[])[Complexity.L1, Complexity.L2, Complexity.L3])
        {
            var gen = new DocGen(c);
            var spec = gen.Spec;

            double[] sizes = new double[n];
            long total = 0;
            long notesTotal = 0;
            long itemsTotal = 0;
            int belowFloor = 0;
            using var sha = System.Security.Cryptography.SHA256.Create();

            var sw = System.Diagnostics.Stopwatch.StartNew();
            for (long i = 0; i < n; i++)
            {
                string doc = gen.Generate(i);
                sizes[i] = doc.Length;
                total += doc.Length;
                if (doc.Length < spec.MinBytes) belowFloor++;
                notesTotal += NotesLengthOf(doc);
                itemsTotal += CountOf(doc, "\"sku\":");

                byte[] bytes = Encoding.UTF8.GetBytes(doc);
                sha.TransformBlock(bytes, 0, bytes.Length, null, 0);
            }
            sha.TransformFinalBlock([], 0, 0);
            sw.Stop();

            var st = Stats.From(sizes);
            double notesMean = notesTotal / (double)n;
            double itemsMean = itemsTotal / (double)n;
            string hash = Convert.ToHexString(sha.Hash!).ToLowerInvariant();

            Console.WriteLine($"--- {c} ---");
            Console.WriteLine($"  piso configurado : {spec.MinBytes:N0} bytes");
            Console.WriteLine($"  abaixo do piso   : {belowFloor} documentos  <-- tem de ser 0");
            Console.WriteLine($"  min / p50 / max  : {st.Min:N0} / {st.P50:N0} / {st.Max:N0} bytes");
            Console.WriteLine($"  media            : {st.Mean:N0} bytes (desvio {st.StdDev:N0})");
            Console.WriteLine($"  volume total     : {total / 1024.0 / 1024.0:N1} MiB em {n:N0} docs");
            Console.WriteLine($"  projecao em {Settings.ScaleLabel(Settings.TopScale)}   : {total / (double)n * Settings.TopScale / 1024 / 1024 / 1024:N1} GiB");
            Console.WriteLine($"  itens por lote   : {spec.BatchDocs}  ({spec.BatchDocs * st.Mean / 1024 / 1024:N1} MiB por lote)");
            Console.WriteLine($"  notes            : {notesMean:N0} bytes, {notesMean / st.Mean * 100:N1}% do documento");
            Console.WriteLine($"  items            : {itemsMean:N1} por documento (cardinalidade de indice)");
            Console.WriteLine($"  sha256 do fluxo  : {hash}");
            Console.WriteLine($"  geracao          : {n / sw.Elapsed.TotalSeconds:N0} docs/s");
            Console.WriteLine();
        }

        return 0;
    }

    /// Mede o tamanho de `notes` sem desserializar: a chave aparece uma unica vez
    /// e o conteudo nao tem escape, entao o fim e a proxima aspas.
    private static int NotesLengthOf(string doc)
    {
        const string marker = ",\"notes\":\"";
        int i = doc.IndexOf(marker, StringComparison.Ordinal);
        if (i < 0) return 0;
        int start = i + marker.Length;
        int end = doc.IndexOf('"', start);
        return end < 0 ? 0 : end - start;
    }

    private static int CountOf(string doc, string needle)
    {
        int count = 0, i = 0;
        while ((i = doc.IndexOf(needle, i, StringComparison.Ordinal)) >= 0)
        {
            count++;
            i += needle.Length;
        }
        return count;
    }

    private static string? Opt(string[] args, string name)
    {
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i] == name) return args[i + 1];
        return null;
    }

    // ---- gen-budget ----------------------------------------------------------

    /// Orcamento de bytes medido, por chave de primeiro nivel. Diagnostico de
    /// calibracao: diz onde o documento gasta espaco, para ajustar o gerador com
    /// medicao em vez de estimativa. Fora de qualquer caminho cronometrado.
    private static int GenBudget(string[] args)
    {
        int n = int.Parse(Opt(args, "--n") ?? "400", CultureInfo.InvariantCulture);

        foreach (Complexity c in (Complexity[])[Complexity.L1, Complexity.L2, Complexity.L3])
        {
            var gen = new DocGen(c);
            var bytes = new Dictionary<string, long>(StringComparer.Ordinal);
            var leaves = new Dictionary<string, long>(StringComparer.Ordinal);
            long docTotal = 0;

            for (long i = 0; i < n; i++)
            {
                string doc = gen.Generate(i);
                docTotal += doc.Length;
                using var jd = System.Text.Json.JsonDocument.Parse(doc);
                foreach (var prop in jd.RootElement.EnumerateObject())
                {
                    string raw = prop.Value.GetRawText();
                    // chave + aspas + dois-pontos + virgula + valor
                    long span = prop.Name.Length + 4 + raw.Length;
                    bytes[prop.Name] = bytes.GetValueOrDefault(prop.Name) + span;
                    leaves[prop.Name] = leaves.GetValueOrDefault(prop.Name) + CountLeaves(prop.Value);
                }
            }

            double mean = docTotal / (double)n;
            Console.WriteLine($"--- {c} --- media {mean:N0} bytes, {n:N0} documentos");
            Console.WriteLine("  chave                 bytes     %   folhas");
            foreach (var kv in bytes.OrderByDescending(k => k.Value))
            {
                double b = kv.Value / (double)n;
                double l = leaves[kv.Key] / (double)n;
                Console.WriteLine($"  {kv.Key,-18} {b,9:N0} {b / mean * 100,5:N1}  {l,7:N1}");
            }
            double totalLeaves = leaves.Values.Sum() / (double)n;
            Console.WriteLine($"  {"TOTAL",-18} {mean,9:N0} {100.0,5:N1}  {totalLeaves,7:N1}");
            Console.WriteLine($"  folhas em {Settings.ScaleLabel(Settings.TopScale)} documentos: {totalLeaves * (double)Settings.TopScale / 1e9:N2} bilhoes");
            Console.WriteLine();
        }

        return 0;
    }

    /// Conta valores escalares. E a metrica que decide o custo de parse de jsonb e
    /// o tamanho de um indice GIN sobre o documento inteiro.
    private static long CountLeaves(System.Text.Json.JsonElement e) => e.ValueKind switch
    {
        System.Text.Json.JsonValueKind.Object =>
            e.EnumerateObject().Sum(p => CountLeaves(p.Value)),
        System.Text.Json.JsonValueKind.Array =>
            e.EnumerateArray().Sum(CountLeaves),
        _ => 1
    };
    // ---- run / explain / verify ---------------------------------------------

    private static Engine ParseEngine(string[] args)
    {
        string? e = Opt(args, "--engine")
            ?? throw new ArgumentException("--engine e obrigatorio (postgres|mongo)");
        return e.ToLowerInvariant() switch
        {
            "postgres" or "pg" => Engine.Postgres,
            "mongo" or "mongodb" => Engine.Mongo,
            _ => throw new ArgumentException($"engine desconhecida: {e}")
        };
    }

    private static WorkloadGroup ParseGroup(string[] args)
    {
        string? g = Opt(args, "--group")
            ?? throw new ArgumentException("--group e obrigatorio (G1|G2a|G2b|G3|G4|G5r|G5w)");
        return g.ToLowerInvariant() switch
        {
            "g1" => WorkloadGroup.G1_InsertSingle,
            "g2a" => WorkloadGroup.G2a_BatchIndexesFirst,
            "g2b" => WorkloadGroup.G2b_BatchIndexesAfter,
            "g3" => WorkloadGroup.G3_BulkNative,
            "g4" => WorkloadGroup.G4_Reads,
            "g5r" => WorkloadGroup.G5_ConcurrentReads,
            "g5w" => WorkloadGroup.G5_ConcurrentWrites,
            _ => throw new ArgumentException($"grupo desconhecido: {g}")
        };
    }

    private static CellSpec ParseCell(string[] args) => new()
    {
        Engine = ParseEngine(args),
        Level = Enum.Parse<Complexity>(Opt(args, "--level") ?? "L1", ignoreCase: true),
        Scale = int.Parse(Opt(args, "--scale") ?? "10000", CultureInfo.InvariantCulture),
        Group = Has(args, "--group") ? ParseGroup(args) : WorkloadGroup.G4_Reads,
        Pass = int.Parse(Opt(args, "--pass") ?? "1", CultureInfo.InvariantCulture),
        ColdCache = Has(args, "--cold"),
        Clients = int.Parse(Opt(args, "--clients") ?? "0", CultureInfo.InvariantCulture)
    };

    private static int Run(string[] args)
    {
        var spec = ParseCell(args);
        var r = Runner.RunCell(spec);

        // Paridade quebrada ja abortou a celula dentro do RunCell; aqui o codigo
        // de saida informa o orquestrador para nao seguir medindo.
        if (r.ParityProblems.Count > 0) return 2;
        return 0;
    }

    private static int Explain(string[] args)
    {
        Runner.RunExplain(ParseCell(args) with { ExplainOnly = true });
        return 0;
    }

    private static int Control(string[] args)
    {
        Controls.Run(ParseCell(args), Opt(args, "--tipo") ?? "misto", Opt(args, "--variante") ?? "padrao");
        return 0;
    }

    private static int VerifyCmd(string[] args)
    {
        var level = Enum.Parse<Complexity>(Opt(args, "--level") ?? "L1", ignoreCase: true);
        int scale = int.Parse(Opt(args, "--scale") ?? "10000", CultureInfo.InvariantCulture);
        return Runner.VerifyBoth(level, scale) ? 0 : 1;
    }

    // ---- catalog -------------------------------------------------------------

    private static int Catalog()
    {
        if (Queries.CatalogWarning() is string w)
        {
            Console.Error.WriteLine("catalogo invalido: " + w);
            return 1;
        }

        var args = QueryParams.Sample(Complexity.L1, Settings.TopScale, 1)[0];

        foreach (var q in Queries.All)
        {
            Console.WriteLine($"=== {q.Id} — {q.Description}  [{q.Shape}] ===");
            Console.WriteLine();
            Console.WriteLine("  PostgreSQL:");
            foreach (string line in q.Sql.Split('\n'))
                Console.WriteLine("    " + line.Trim());

            object[] vals = q.SqlArgs(args);
            if (vals.Length > 0)
                Console.WriteLine("    parametros: " +
                    string.Join(", ", vals.Select((v, i) => "$" + (i + 1) + " = " + v)));

            Console.WriteLine();
            Console.WriteLine("  MongoDB:");
            Console.WriteLine("    " + q.Mongo(args) switch
            {
                MongoCount c => "countDocuments " + c.Filter.ToJson(),
                MongoFind f => "find " + f.Filter.ToJson() +
                               (f.Projection is null ? "" : " proj " + f.Projection.ToJson()) +
                               (f.Sort is null ? "" : " sort " + f.Sort.ToJson()) +
                               (f.Limit is null ? "" : " limit " + f.Limit),
                MongoAggregate a => "aggregate [" +
                    string.Join(", ", a.Pipeline.Select(s => s.ToJson())) + "]",
                _ => "?"
            });

            Console.WriteLine();
            Console.WriteLine($"  indice esperado: PG '{(q.ExpectPg.Length == 0 ? "varredura" : q.ExpectPg)}'" +
                              $" / Mongo '{(q.ExpectMongo.Length == 0 ? "varredura" : q.ExpectMongo)}'");
            Console.WriteLine();
            Console.WriteLine("  " + q.Why.Replace(". ", ".\n  "));
            Console.WriteLine();
        }

        Console.WriteLine($"{Queries.All.Length} consultas, par PG/Mongo em todas.");
        Console.WriteLine($"Paridade conferida em {Capture.PostgresRowCount} linhas no " +
                          $"PostgreSQL e {Capture.MongoRowCount} no MongoDB.");
        return 0;
    }

    private static bool Has(string[] args, string flag) =>
        Array.IndexOf(args, flag) >= 0;

}
