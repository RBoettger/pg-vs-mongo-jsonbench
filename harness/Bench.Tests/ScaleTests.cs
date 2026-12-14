using Xunit;
using Bench;

namespace Bench.Tests;

/// A matriz de escalas: 10k, 100k e 500k. O 1M foi retirado por decisao do usuario
/// (2026-12-10) por custo de execucao.
public class ScaleTests
{
    [Fact]
    public void AMatrizEDeTresEscalasSemOUmMilhao() =>
        Assert.Equal([10_000, 100_000, 500_000], Settings.Scales);

    /// O relatorio le "o caso grande" daqui. Se alguem acrescentar uma escala, as
    /// tabelas e figuras acompanham; se esquecer de ordenar, aqui acusa.
    [Fact]
    public void AsEscalasEstaoEmOrdemCrescenteETopScaleEAUltima()
    {
        Assert.Equal(Settings.Scales.OrderBy(x => x), Settings.Scales);
        Assert.Equal(500_000, Settings.TopScale);
        Assert.Equal(Settings.Scales.Max(), Settings.TopScale);
    }

    /// Cache frio so faz sentido numa escala que existe na matriz: senao a celula
    /// "fria" nunca roda, em silencio.
    [Fact]
    public void AsEscalasDeCacheFrioEstaoDentroDaMatriz() =>
        Assert.All(Settings.ColdCacheScales, s => Assert.Contains(s, Settings.Scales));

    [Theory]
    [InlineData(10_000, "10k")]
    [InlineData(100_000, "100k")]
    [InlineData(500_000, "500k")]
    [InlineData(1_000_000, "1M")]
    public void RotuloDaEscala(int escala, string esperado) =>
        Assert.Equal(esperado, Settings.ScaleLabel(escala));

    /// O orquestrador (shell) tem a propria lista. O que se pode travar aqui e que a
    /// do C# nao voltou a conter o 1M; a do shell e conferida por quem le o diff.
    [Fact]
    public void OTopScaleNaoEMaisUmMilhao() =>
        Assert.NotEqual(1_000_000, Settings.TopScale);
}
