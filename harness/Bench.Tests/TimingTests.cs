using Xunit;
using Bench;

namespace Bench.Tests;

/// A matematica do Nivel D. Referencias calculadas a mao, nao geradas pelo
/// proprio codigo que esta sendo testado -- senao o teste so confirmaria que a
/// implementacao concorda consigo mesma.
public class TimingTests
{
    /// Amostra canonica 1..10. Com o metodo "linear" (interpolacao sobre o vetor
    /// ordenado, o default do numpy), os percentis sao:
    ///
    ///   p25: idx = 0,25 x 9 = 2,25  ->  3 + (4-3) x 0,25 = 3,25
    ///   p50: idx = 0,50 x 9 = 4,50  ->  5 + (6-5) x 0,50 = 5,50
    ///   p95: idx = 0,95 x 9 = 8,55  ->  9 + (10-9) x 0,55 = 9,55
    ///   p99: idx = 0,99 x 9 = 8,91  ->  9 + (10-9) x 0,91 = 9,91
    private static double[] UmADez() => [1, 2, 3, 4, 5, 6, 7, 8, 9, 10];

    [Theory]
    [InlineData(0.00, 1.00)]
    [InlineData(0.25, 3.25)]
    [InlineData(0.50, 5.50)]
    [InlineData(0.95, 9.55)]
    [InlineData(0.99, 9.91)]
    [InlineData(1.00, 10.00)]
    public void PercentilBateComOCalculoAMao(double p, double esperado)
        => Assert.Equal(esperado, Stats.Percentile(UmADez(), p), 10);

    [Fact]
    public void PercentilComUmElementoDevolveOElemento()
    {
        double[] um = [42.0];
        Assert.Equal(42.0, Stats.Percentile(um, 0.0), 10);
        Assert.Equal(42.0, Stats.Percentile(um, 0.5), 10);
        Assert.Equal(42.0, Stats.Percentile(um, 0.99), 10);
    }

    [Fact]
    public void PercentilComVetorVazioDevolveZero()
        => Assert.Equal(0.0, Stats.Percentile([], 0.95), 10);

    /// Propriedade, nao exemplo: o percentil tem de ser monotono em p e cair
    /// sempre dentro de [min, max]. Um erro de indice que passasse nos exemplos
    /// acima seria pego aqui.
    [Fact]
    public void PercentilEMonotonoEFicaDentroDoIntervalo()
        => Assert.All(Enumerable.Range(0, 200), semente =>
        {
            var rng = new Rng((ulong)(7_919 + semente));
            int n = rng.Range(2, 60);
            var v = new double[n];
            for (int i = 0; i < n; i++) v[i] = rng.NextDouble() * 1_000;
            Array.Sort(v);

            double anterior = double.NegativeInfinity;
            for (double p = 0; p <= 1.0001; p += 0.05)
            {
                double atual = Stats.Percentile(v, Math.Min(p, 1.0));
                Assert.True(atual >= anterior - 1e-9,
                    $"semente {semente}: percentil caiu de {anterior} para {atual} em p={p:N2}");
                Assert.InRange(atual, v[0] - 1e-9, v[^1] + 1e-9);
                anterior = atual;
            }
        });

    // ---- Stats ---------------------------------------------------------------

    [Fact]
    public void StatsBateComOCalculoAMao()
    {
        var s = Stats.From(UmADez());

        Assert.Equal(10, s.N);
        Assert.Equal(5.5, s.Mean, 10);
        Assert.Equal(55.0, s.Sum, 10);
        Assert.Equal(1.0, s.Min, 10);
        Assert.Equal(10.0, s.Max, 10);
        Assert.Equal(5.5, s.P50, 10);
        Assert.Equal(9.55, s.P95, 10);
        Assert.Equal(9.91, s.P99, 10);
    }

    /// A amostra e um subconjunto das execucoes possiveis, entao o desvio e
    /// AMOSTRAL (n-1) e nao populacional (n). Em 1..10 a diferenca e visivel:
    /// soma dos quadrados dos desvios = 82,5; /9 da 9,1667 (sd 3,0277), /10 daria
    /// 8,25 (sd 2,8723). Com n=30 por consulta a escolha importa.
    [Fact]
    public void DesvioEAmostralNaoPopulacional()
    {
        var s = Stats.From(UmADez());

        Assert.Equal(Math.Sqrt(82.5 / 9), s.StdDev, 10);
        Assert.NotEqual(Math.Sqrt(82.5 / 10), s.StdDev, 10);
    }

    [Fact]
    public void CvEDesvioSobreMedia()
    {
        var s = Stats.From(UmADez());
        Assert.Equal(s.StdDev / s.Mean, s.Cv, 10);
        Assert.Equal(Math.Sqrt(82.5 / 9) / 5.5, s.Cv, 10);
    }

    [Fact]
    public void StatsDeVetorVazioEEmpty()
        => Assert.Equal(Stats.Empty, Stats.From([]));

    [Fact]
    public void StatsDeUmElementoTemDesvioZero()
    {
        var s = Stats.From([7.0]);
        Assert.Equal(1, s.N);
        Assert.Equal(7.0, s.Mean, 10);
        Assert.Equal(0.0, s.StdDev, 10);
        Assert.Equal(0.0, s.Cv, 10);
    }

    /// Entrada desordenada tem de dar o mesmo resultado: o From ordena por conta.
    [Fact]
    public void OrdemDaEntradaNaoImporta()
    {
        var a = Stats.From([10, 3, 7, 1, 9, 4, 6, 2, 8, 5]);
        var b = Stats.From(UmADez());
        Assert.Equal(b, a);
    }

    [Fact]
    public void MediaZeroNaoDivideCvPorZero()
    {
        var s = Stats.From([-1.0, 0.0, 1.0]);
        Assert.Equal(0.0, s.Mean, 10);
        Assert.Equal(0.0, s.Cv, 10);
    }

    // ---- coeficiente de variacao entre passagens -----------------------------

    /// Com uma passagem so nao existe CV, e o relatorio tem de DIZER isso em vez
    /// de apresentar um numero como se fosse estavel. NaN e o sinal.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void CvComMenosDeDuasPassagensENaN(int n)
        => Assert.True(double.IsNaN(
            Stats.CoefficientOfVariation(Enumerable.Repeat(100.0, n).ToArray())));

    [Fact]
    public void CvDePassagensIdenticasEZero()
        => Assert.Equal(0.0, Stats.CoefficientOfVariation([100.0, 100.0, 100.0]), 10);

    /// Calculo a mao: medias 90, 100, 110. Media 100, desvios -10/0/+10, soma dos
    /// quadrados 200, /(3-1) = 100, sd 10, CV = 10/100 = 0,10 -- acima do limiar
    /// de 0,05, entao a celula seria marcada como instavel.
    [Fact]
    public void CvBateComOCalculoAMao()
    {
        double cv = Stats.CoefficientOfVariation([90.0, 100.0, 110.0]);
        Assert.Equal(0.10, cv, 10);
        Assert.True(cv > 0.05, "esta celula deveria ser marcada como instavel");
    }

    [Fact]
    public void CvDeMediasZeroNaoDividePorZero()
        => Assert.Equal(0.0, Stats.CoefficientOfVariation([0.0, 0.0]), 10);

    // ---- Sampler -------------------------------------------------------------

    [Fact]
    public void SamplerAcumulaEComputa()
    {
        var s = new Sampler(16) { Label = "teste" };
        foreach (double v in UmADez()) s.AddMicros(v);

        Assert.Equal(10, s.Count);
        Assert.Equal("teste", s.Label);

        var st = s.Compute();
        Assert.Equal(5.5, st.Mean, 10);
        Assert.Equal(9.55, st.P95, 10);
    }

    /// O Raw e a serie temporal de duracao por lote, que expoe as paradas de
    /// checkpoint e de eviction. Tem de preservar a ORDEM de chegada -- o Compute
    /// ordena, o Raw nao pode.
    [Fact]
    public void RawPreservaAOrdemDeChegada()
    {
        var s = new Sampler(4);
        s.AddMicros(30); s.AddMicros(10); s.AddMicros(20);

        Assert.Equal([30.0, 10.0, 20.0], s.Raw);

        s.Compute();   // ordena uma copia, nao o Raw
        Assert.Equal([30.0, 10.0, 20.0], s.Raw);
    }

    [Fact]
    public void ClearZeraAsAmostras()
    {
        var s = new Sampler(4);
        s.AddMicros(1); s.AddMicros(2);
        s.Clear();

        Assert.Equal(0, s.Count);
        Assert.Equal(Stats.Empty, s.Compute());
    }

    /// Start/Stop usa Stopwatch.GetTimestamp, nao DateTime: resolucao de
    /// sub-microssegundo e imune a ajuste de relogio. Aqui so se confere que a
    /// conversao para microssegundos tem a ordem de magnitude certa -- cronometrar
    /// com precisao dentro de um teste seria medir o agendador do sistema.
    [Fact]
    public void StartStopMedeEmMicrossegundos()
    {
        var s = new Sampler(4);
        long t = s.Start();
        System.Threading.Thread.Sleep(20);
        s.Stop(t);

        Assert.Equal(1, s.Count);
        // 20 ms = 20.000 us; folga larga para cima porque o Sleep so garante o piso
        Assert.InRange(s.Raw[0], 15_000, 500_000);
    }
}

/// Colecao SERIAL, e a razao e o proprio objeto do teste.
///
/// O GC.GetTotalAllocatedBytes() e um contador DO PROCESSO, nao da thread. O
/// xunit roda classes de teste em PARALELO, entao as alocacoes de DocGenTests e
/// InvariantTests -- que geram milhares de documentos -- caiam no mesmo contador
/// e o delta medido aqui estourava o teto (visto na pratica: razao de 1,41
/// contra teto de 1,30, falhando ~1 em 8 execucoes).
///
/// Nao e o teste que estava folgado demais: a asserção era insustentavel sob
/// concorrencia. Serializar reproduz a condicao em que o contador e usado DE
/// VERDADE -- o harness e single-thread por decisao de desenho -- em vez de
/// afrouxar o limite até o teste parar de reclamar e deixar de medir algo.
[CollectionDefinition("alocacao-serial", DisableParallelization = true)]
public class ColecaoSerial;

[Collection("alocacao-serial")]
public class GcSnapshotTests
{
    /// Contadores de GC em volta de uma fase medida. O snapshot tem de dar DELTA,
    /// nao absoluto: os contadores do processo sao cumulativos e so a diferenca em
    /// volta da fase medida significa algo.
    ///
    /// A tolerancia existe porque GetTotalAllocatedBytes(precise: false) le um
    /// acumulado aproximado, que fica atras do alocado de verdade pelo tanto que
    /// ainda esta no contexto de alocacao da thread. O `false` e deliberado: o
    /// modo preciso sincroniza todas as threads, e isso perturbaria justamente a
    /// medicao de latencia que estes contadores existem para explicar.
    [Fact]
    public void GcSnapshotDaDeltaNaoAbsoluto()
    {
        const int blocos = 200, tamanho = 8_192;

        var inicio = GcSnapshot.Take();
        Assert.True(inicio.AllocatedBytes > 0, "o acumulado do processo deveria ser > 0");

        var objetos = new List<byte[]>(blocos);
        for (int i = 0; i < blocos; i++) objetos.Add(new byte[tamanho]);

        var delta = GcSnapshot.Take().Since(inicio);
        long esperado = (long)blocos * tamanho;

        // o delta e muito menor que o acumulado do processo: e isso que prova que
        // Since() subtraiu em vez de devolver o absoluto
        Assert.True(delta.AllocatedBytes < inicio.AllocatedBytes,
            $"delta {delta.AllocatedBytes} nao e menor que o acumulado {inicio.AllocatedBytes}");

        Assert.InRange(delta.AllocatedBytes / (double)esperado, 0.95, 1.30);
        Assert.True(delta.Gen0 >= 0 && delta.Gen1 >= 0 && delta.Gen2 >= 0,
            "contagem de coleta negativa: Since() inverteu os operandos");
        Assert.Equal(blocos, objetos.Count);
    }

    [Fact]
    public void GcSnapshotDeSiMesmoEZero()
    {
        var s = GcSnapshot.Take();
        var delta = s.Since(s);

        Assert.Equal(0, delta.Gen0);
        Assert.Equal(0, delta.Gen1);
        Assert.Equal(0, delta.Gen2);
        Assert.Equal(0, delta.AllocatedBytes);
    }
}
