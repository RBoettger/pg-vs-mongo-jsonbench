using System.Diagnostics;

namespace Bench;

/// Estatistica descritiva de uma amostra de duracoes.
/// Tudo em MICROSSEGUNDOS, para casar com a unidade do opLatencies do MongoDB.
public readonly record struct Stats(
    int N,
    double Mean,
    double StdDev,
    double Cv,
    double Min,
    double P50,
    double P95,
    double P99,
    double Max,
    double Sum)
{
    public static readonly Stats Empty = new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0);

    /// `values` e consumido ordenado; o chamador nao deve depender da ordem original.
    public static Stats From(double[] values)
    {
        if (values.Length == 0) return Empty;

        Array.Sort(values);

        double sum = 0;
        foreach (double v in values) sum += v;
        double mean = sum / values.Length;

        double sq = 0;
        foreach (double v in values) { double d = v - mean; sq += d * d; }
        // Desvio amostral (n-1): a amostra e um subconjunto das execucoes possiveis.
        double sd = values.Length > 1 ? Math.Sqrt(sq / (values.Length - 1)) : 0;

        return new Stats(
            N: values.Length,
            Mean: mean,
            StdDev: sd,
            Cv: mean != 0 ? sd / mean : 0,
            Min: values[0],
            P50: Percentile(values, 0.50),
            P95: Percentile(values, 0.95),
            P99: Percentile(values, 0.99),
            Max: values[^1],
            Sum: sum);
    }

    /// Percentil por interpolacao linear sobre o vetor JA ORDENADO (metodo "linear",
    /// o default do numpy). Escolhido por ser exato e trivialmente testavel, em vez
    /// de uma das varias convencoes de rank aproximado.
    public static double Percentile(double[] sorted, double p)
    {
        if (sorted.Length == 0) return 0;
        if (sorted.Length == 1) return sorted[0];

        double idx = p * (sorted.Length - 1);
        int lo = (int)Math.Floor(idx);
        int hi = (int)Math.Ceiling(idx);
        if (lo == hi) return sorted[lo];
        return sorted[lo] + (sorted[hi] - sorted[lo]) * (idx - lo);
    }

    /// Coeficiente de variacao entre passagens da suite. Acima de 0,05 a celula e
    /// marcada como instavel no relatorio (throttling termico ou contencao).
    public static double CoefficientOfVariation(IReadOnlyList<double> passMeans)
    {
        if (passMeans.Count < 2) return double.NaN;

        double sum = 0;
        foreach (double v in passMeans) sum += v;
        double mean = sum / passMeans.Count;
        if (mean == 0) return 0;

        double sq = 0;
        foreach (double v in passMeans) { double d = v - mean; sq += d * d; }
        return Math.Sqrt(sq / (passMeans.Count - 1)) / mean;
    }
}

/// Contadores de GC em volta de uma fase medida.
///
/// Existe para tornar a ressalva do C# AUDITAVEL em vez de invisivel: se uma celula
/// tiver cauda de latencia estranha, da para verificar se foi pausa de coletor em vez
/// de especular. Afeta somente o Nivel D — os Niveis A, B e C saem de contadores do
/// servidor e do cgroup, onde o GC do cliente e irrelevante por construcao.
public readonly record struct GcSnapshot(int Gen0, int Gen1, int Gen2, long AllocatedBytes)
{
    public static GcSnapshot Take() => new(
        GC.CollectionCount(0),
        GC.CollectionCount(1),
        GC.CollectionCount(2),
        GC.GetTotalAllocatedBytes(precise: false));

    public GcSnapshot Since(GcSnapshot start) => new(
        Gen0 - start.Gen0,
        Gen1 - start.Gen1,
        Gen2 - start.Gen2,
        AllocatedBytes - start.AllocatedBytes);
}

/// Coletor de duracoes do Nivel D.
///
/// Usa Stopwatch.GetTimestamp (QueryPerformanceCounter no Windows, clock_gettime
/// monotonico no Linux), nao DateTime: resolucao de sub-microssegundo e imune a
/// ajuste de relogio.
public sealed class Sampler
{
    private static readonly double TicksToMicros = 1_000_000.0 / Stopwatch.Frequency;

    private readonly List<double> _micros;
    private GcSnapshot _gcStart;

    public Sampler(int capacityHint = 64) => _micros = new List<double>(capacityHint);

    public string Label { get; init; } = "";

    /// Chamar imediatamente antes da primeira operacao cronometrada da fase.
    public void BeginPhase() => _gcStart = GcSnapshot.Take();

    public long Start() => Stopwatch.GetTimestamp();

    public void Stop(long startTimestamp)
        => _micros.Add((Stopwatch.GetTimestamp() - startTimestamp) * TicksToMicros);

    public void AddMicros(double micros) => _micros.Add(micros);

    public int Count => _micros.Count;

    public Stats Compute() => Stats.From([.. _micros]);

    public GcSnapshot Gc() => GcSnapshot.Take().Since(_gcStart);

    /// Duracoes cruas, para a serie temporal de throughput da carga de 500k.
    public IReadOnlyList<double> Raw => _micros;

    public void Clear() => _micros.Clear();
}
