using Xunit;
using Bench;

namespace Bench.Tests;

/// A conferencia Nivel A x Nivel D, travada com os casos MEDIDOS.
///
/// O erro que ela existe para pegar: o $collStats.latencyStats do MongoDB 8.3.18
/// registrou 154 us para uma agregacao que levou 30 ms (relogio, e
/// executionTimeMillis do explain), e o resultado teria sido publicado como "o
/// Mongo e ~2000x mais rapido numa varredura completa".
public class LevelCrossCheckTests
{
    /// Q10 do Mongo na primeira rodada real: 194 us no servidor, ~30 ms no cliente.
    [Fact]
    public void ServidorRegistrandoQuaseNadaEmVarreduraEAvisado()
    {
        string? w = LevelCrossCheck.Warning(QueryShape.Count, serverMicros: 194, clientMicros: 30_000);

        Assert.NotNull(w);
        Assert.Contains("nao esta registrando", w);
    }

    [Fact]
    public void AgregacaoComServidorQuaseZeroEAvisada() =>
        Assert.NotNull(LevelCrossCheck.Warning(QueryShape.Aggregate, 174, 33_000));

    /// PG Q7 em 100k: o servidor explica quase todo o tempo do cliente.
    [Fact]
    public void ServidorExplicandoOTempoDoClienteNaoEAvisado() =>
        Assert.Null(LevelCrossCheck.Warning(QueryShape.Aggregate, 752_640, 753_400));

    /// Consulta indexada de ~150 us: o overhead de driver e uma fracao grande do
    /// total, mas absoluto e pequeno. Nao e erro.
    [Fact]
    public void OverheadDeDriverEmConsultaRapidaNaoEAvisado() =>
        Assert.Null(LevelCrossCheck.Warning(QueryShape.Count, serverMicros: 150, clientMicros: 700));

    /// Documents: o cliente materializa e faz parse de ate 1 000 documentos, e uma
    /// diferenca grande e legitima.
    [Fact]
    public void DocumentsNuncaEAvisado() =>
        Assert.Null(LevelCrossCheck.Warning(QueryShape.Documents, serverMicros: 3_380, clientMicros: 40_000));

    [Theory]
    [InlineData(0, 30_000)]
    [InlineData(500, 0)]
    public void SemDadosNaoEAvisa(double servidor, double cliente) =>
        Assert.Null(LevelCrossCheck.Warning(QueryShape.Count, servidor, cliente));
}
