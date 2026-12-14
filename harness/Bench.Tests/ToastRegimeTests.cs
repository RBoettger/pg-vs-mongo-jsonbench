using Xunit;
using Bench;

namespace Bench.Tests;

/// A calibracao de TOAST, travada com os valores MEDIDOS no PostgreSQL 18 real
/// (lz4, 10k documentos, 2026-12-11, documentos de 3 / 5 / 8 KB):
///
///   nivel | logico | armazenado | razao | chunks/doc
///   L1    |  3 535 |      2 669 | 1,32x |  2,00
///   L2    |  5 974 |      3 922 | 1,52x |  2,32
///   L3    |  9 532 |      5 564 | 1,71x |  3,01
///
/// Estes testes existem porque o modelo ANTERIOR (L1 inline, 0 chunks) estava
/// errado e so a primeira medicao real mostrou.
public class ToastRegimeTests
{
    private static ToastRegime Medido(double chunks, double logico, double armazenado) => new()
    {
        Docs = 10_000,
        LogicalAvgBytes = logico,
        StoredAvgBytes = armazenado,
        CompressionRatio = logico / armazenado,
        ToastChunks = (long)(chunks * 10_000),
        ChunksPerDoc = chunks
    };

    [Theory]
    [InlineData(Complexity.L1, 2.00, 3_535, 2_669)]
    [InlineData(Complexity.L2, 2.32, 5_974, 3_922)]
    [InlineData(Complexity.L3, 3.01, 9_532, 5_564)]
    public void OsValoresMedidosNaoGeramAviso(Complexity nivel, double chunks, double logico, double armazenado) =>
        Assert.Null(Medido(chunks, logico, armazenado).RegimeWarning(nivel));

    /// O requisito original: o menor nivel tem >= 2 KB PARA ser atingido pelo
    /// limiar de TOAST. Um L1 inline (0 chunks) e o defeito, nao o desenho.
    [Fact]
    public void L1InlineEAvisadoPorqueORequisitoEQueSejaAtingidoPeloToast()
    {
        string? w = Medido(0.0, 3_535, 1_900).RegimeWarning(Complexity.L1);

        Assert.NotNull(w);
        Assert.Contains("FORA da linha", w);
    }

    [Fact]
    public void ONivelMaiorTemMaisChunksQueOMenor()
    {
        // o eixo de complexidade so faz sentido se a intensidade de TOAST cresce
        var (l1Lo, l1Hi) = ToastRegime.Expected(Complexity.L1);
        var (l2Lo, l2Hi) = ToastRegime.Expected(Complexity.L2);
        var (l3Lo, _) = ToastRegime.Expected(Complexity.L3);

        Assert.True(l1Hi < l2Lo, "as faixas de L1 e L2 se sobrepoem: o eixo nao separa os niveis");
        Assert.True(l2Hi < l3Lo, "as faixas de L2 e L3 se sobrepoem: o eixo nao separa os niveis");
        Assert.True(l1Lo >= 1.0, "L1 tem de ter pelo menos 1 chunk por documento");
    }

    /// Cada faixa precisa conter o valor medido, com folga para variacao amostral.
    [Theory]
    [InlineData(Complexity.L1, 2.00)]
    [InlineData(Complexity.L2, 2.32)]
    [InlineData(Complexity.L3, 3.01)]
    public void AFaixaContemOValorMedidoComFolga(Complexity nivel, double medido)
    {
        var (lo, hi) = ToastRegime.Expected(nivel);
        Assert.InRange(medido, lo, hi);
        Assert.True(medido - lo > 0.1 && hi - medido > 0.1, "a faixa nao deixa folga dos dois lados");
    }

    [Fact]
    public void ChunksForaDaFaixaSaoAvisados()
    {
        // L2 com a quantidade de chunks de L3 antigo: o gerador mudou
        Assert.NotNull(Medido(12.6, 18_948, 8_942).RegimeWarning(Complexity.L2));
    }

    /// A razao do lz4 cresce com o tamanho; a de L1 (1,32x) NAO pode ser tratada
    /// como defeito -- o modelo anterior a reprovava por ficar abaixo de 2x.
    [Fact]
    public void RazaoBaixaDeL1ENormalMasBaixaDeMaisEmL3EAvisada()
    {
        Assert.Null(Medido(2.00, 3_535, 2_669).RegimeWarning(Complexity.L1));

        // chunks de L3 mas compressao de L1: compressao nao esta ativa
        string? w = Medido(3.0, 9_532, 8_900).RegimeWarning(Complexity.L3);
        Assert.NotNull(w);
        Assert.Contains("lz4", w);
    }
}
