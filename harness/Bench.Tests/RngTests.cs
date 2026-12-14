using Xunit;
using Bench;

namespace Bench.Tests;

/// O gerador de numeros usa xoshiro256** proprio em vez de System.Random porque a
/// reprodutibilidade da bancada nao pode depender de detalhe interno do runtime:
/// o algoritmo do System.Random mudou entre versoes do .NET, e um upgrade de runtime
/// mudaria os dados sem mudar uma linha de codigo.
public class RngTests
{
    [Fact]
    public void MesmaSeedProduzMesmaSequencia()
    {
        var a = new Rng(12_345);
        var b = new Rng(12_345);

        for (int i = 0; i < 1_000; i++) Assert.Equal(a.NextUInt64(), b.NextUInt64());
    }

    [Fact]
    public void SeedsDiferentesDivergemImediatamente()
    {
        var a = new Rng(1);
        var b = new Rng(2);
        Assert.NotEqual(a.NextUInt64(), b.NextUInt64());
    }

    /// Seed derivada por (nivel, indice): o mesmo indice em niveis diferentes tem de
    /// dar fluxos independentes, senao os tres niveis correlacionariam e o eixo de
    /// complexidade teria ruido compartilhado.
    [Fact]
    public void SeedDeDocumentoSeparaNivelEIndice()
    {
        Assert.NotEqual(Rng.DocSeed(Complexity.L1, 0), Rng.DocSeed(Complexity.L2, 0));
        Assert.NotEqual(Rng.DocSeed(Complexity.L1, 0), Rng.DocSeed(Complexity.L1, 1));
        Assert.Equal(Rng.DocSeed(Complexity.L3, 999), Rng.DocSeed(Complexity.L3, 999));
    }

    /// Sem colisao de seed em 50 mil indices. Uma colisao produziria dois documentos
    /// identicos com _id diferente, inflando a taxa de acerto do cache.
    [Fact]
    public void SeedsDeDocumentoNaoColidem()
    {
        foreach (Complexity level in (Complexity[])[Complexity.L1, Complexity.L2, Complexity.L3])
        {
            var vistas = new HashSet<ulong>(50_000);
            for (long i = 0; i < 50_000; i++)
                Assert.True(vistas.Add(Rng.DocSeed(level, i)),
                    $"{level}: colisao de seed no indice {i}");
        }
    }

    [Fact]
    public void RangeRespeitaOsLimitesInclusive()
    {
        var rng = new Rng(7);
        var vistos = new HashSet<int>();

        for (int i = 0; i < 20_000; i++)
        {
            int v = rng.Range(3, 9);
            Assert.InRange(v, 3, 9);
            vistos.Add(v);
        }

        // ambos os extremos tem de aparecer: Range e fechado nas duas pontas
        Assert.Equal(7, vistos.Count);
        Assert.Contains(3, vistos);
        Assert.Contains(9, vistos);
    }

    [Fact]
    public void RangeDegeneradoRetornaOMinimo()
    {
        var rng = new Rng(7);
        Assert.Equal(5, rng.Range(5, 5));
        Assert.Equal(5, rng.Range(5, 4));
        Assert.Equal(0, rng.Range((0, 0)));
    }

    [Fact]
    public void NextDoubleFicaNoIntervaloUnitario()
    {
        var rng = new Rng(99);
        double min = 1, max = 0;

        for (int i = 0; i < 50_000; i++)
        {
            double d = rng.NextDouble();
            Assert.InRange(d, 0.0, 1.0);
            min = Math.Min(min, d);
            max = Math.Max(max, d);
        }

        // cobre o intervalo de verdade, nao so uma faixa estreita
        Assert.True(min < 0.01, $"minimo observado {min:F4}");
        Assert.True(max > 0.99, $"maximo observado {max:F4}");
    }

    /// Chance(p) tem de dar frequencia p. E o que fixa a taxa de ~30% dos campos
    /// opcionais, que por sua vez fixa a seletividade da Q6.
    [Theory]
    [InlineData(0.30)]
    [InlineData(0.50)]
    [InlineData(0.75)]
    public void ChanceRespeitaAProbabilidade(double p)
    {
        var rng = new Rng(2_024);
        int acertos = 0;
        const int n = 100_000;

        for (int i = 0; i < n; i++) if (rng.Chance(p)) acertos++;

        Assert.InRange(acertos / (double)n, p - 0.01, p + 0.01);
    }

    /// PickWeighted tem de reproduzir a distribuicao enviesada de status: e ela que
    /// da seletividade realista a Q3 e a Q7.
    [Fact]
    public void PickWeightedReproduzOsPesos()
    {
        double[] pesos = [0.10, 0.20, 0.15, 0.30, 0.20, 0.05];
        var rng = new Rng(555);
        int[] contagem = new int[pesos.Length];
        const int n = 200_000;

        for (int i = 0; i < n; i++) contagem[rng.PickWeighted(pesos)]++;

        for (int i = 0; i < pesos.Length; i++)
            Assert.InRange(contagem[i] / (double)n, pesos[i] - 0.01, pesos[i] + 0.01);
    }

    /// DistinctSorted alimenta tags e metadata: tem de dar valores distintos, em
    /// ordem crescente, dentro do espaco. A ordem crescente e o que faz as chaves de
    /// metadata sairem em ordem alfabetica sem um sort por documento.
    [Fact]
    public void DistinctSortedEDistintoEOrdenado()
    {
        var rng = new Rng(31);

        for (int caso = 0; caso < 2_000; caso++)
        {
            int espaco = rng.Range(1, 40);
            int quantos = rng.Range(0, espaco);
            int[] v = rng.DistinctSorted(quantos, espaco);

            Assert.Equal(quantos, v.Length);
            Assert.Equal(v.Length, v.Distinct().Count());
            for (int i = 1; i < v.Length; i++) Assert.True(v[i - 1] < v[i]);
            Assert.All(v, x => Assert.InRange(x, 0, espaco - 1));
        }
    }

    /// Pedir mais do que o espaco nao pode entrar em laco infinito nem repetir.
    [Fact]
    public void DistinctSortedSaturaNoEspaco()
    {
        var rng = new Rng(31);
        int[] v = rng.DistinctSorted(50, 10);

        Assert.True(v.Length <= 10, $"devolveu {v.Length} valores num espaco de 10");
        Assert.Equal(v.Length, v.Distinct().Count());
    }

    /// Pick nunca pode sair do vetor, e tem de cobrir todas as posicoes.
    [Fact]
    public void PickCobreTodoOVetor()
    {
        string[] a = ["a", "b", "c", "d"];
        var rng = new Rng(17);
        var vistos = new HashSet<string>(StringComparer.Ordinal);

        for (int i = 0; i < 1_000; i++) vistos.Add(rng.Pick(a));

        Assert.Equal(4, vistos.Count);
    }
}
