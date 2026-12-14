using Xunit;
using Bench;

namespace Bench.Tests;

/// Aritmetica e conferencias do Nivel A. Logica pura, sem banco vivo.
public class CountersTests
{
    private static CounterSnapshot Snap(Engine e = Engine.Postgres, double work = 0,
        double dur = 0, long ops = 0, long durOps = 0, Dictionary<string, double>? extra = null) =>
        new()
        {
            Engine = e, WorkMicros = work, DurabilityMicros = dur, Ops = ops,
            DurabilityOps = durOps, Extra = extra ?? []
        };

    // ---- Sum: o total da celula G4 -----------------------------------------

    [Fact]
    public void SumSomaTodosOsCampos()
    {
        var total = CounterSnapshot.Sum([
            new CounterSnapshot { Engine = Engine.Postgres, WorkMicros = 100, PlanMicros = 5,
                DurabilityMicros = 10, Ops = 30, DurabilityOps = 2, LogBytes = 1000,
                LogRecords = 7, BlocksRead = 3, BlocksHit = 90 },
            new CounterSnapshot { Engine = Engine.Postgres, WorkMicros = 50, PlanMicros = 1,
                DurabilityMicros = 4, Ops = 30, DurabilityOps = 1, LogBytes = 500,
                LogRecords = 3, BlocksRead = 1, BlocksHit = 10 }
        ]);

        Assert.Equal(150, total.WorkMicros);
        Assert.Equal(6, total.PlanMicros);
        Assert.Equal(14, total.DurabilityMicros);
        Assert.Equal(60, total.Ops);
        Assert.Equal(3, total.DurabilityOps);
        Assert.Equal(1500, total.LogBytes);
        Assert.Equal(10, total.LogRecords);
        Assert.Equal(4, total.BlocksRead);
        Assert.Equal(100, total.BlocksHit);
    }

    /// O caso real: dez consultas de 30 repeticoes. O erro da primeira rodada foi
    /// o total da celula valer UMA consulta (30 ops) em vez de dez (300).
    [Fact]
    public void SumDeDezConsultasDa300OperacoesENaoTrinta()
    {
        var porConsulta = Enumerable.Range(0, 10)
            .Select(_ => Snap(work: 1000, ops: 30)).ToList();

        var total = CounterSnapshot.Sum(porConsulta);

        Assert.Equal(300, total.Ops);
        Assert.Null(total.ConsistencyWarning(300, opsAllowance: 24));
    }

    [Fact]
    public void SumSomaOsContadoresExtraPorChave()
    {
        var total = CounterSnapshot.Sum([
            Snap(extra: new() { ["a"] = 1, ["b"] = 10 }),
            Snap(extra: new() { ["a"] = 2, ["c"] = 5 })
        ]);

        Assert.Equal(3, total.Extra["a"]);
        Assert.Equal(10, total.Extra["b"]);
        Assert.Equal(5, total.Extra["c"]);
    }

    [Fact]
    public void SumEntreEnginesDiferentesFalhaAlto() =>
        Assert.Throws<InvalidOperationException>(() =>
            CounterSnapshot.Sum([Snap(Engine.Postgres), Snap(Engine.Mongo)]));

    [Fact]
    public void SumDeNadaFalhaAltoEmVezDeDevolverZero() =>
        // um total zero parece uma medicao que deu zero
        Assert.Throws<InvalidOperationException>(() => CounterSnapshot.Sum([]));

    // ---- contagem sem tempo -------------------------------------------------

    /// O erro desta rodada: 13 fsyncs contados, 0.0 ms de tempo. Sem o aviso a
    /// celula seguia valida com "0.0 de durabilidade".
    [Fact]
    public void FsyncsContadosSemTempoSaoAvisados()
    {
        string? w = Snap(work: 384_000, dur: 0, ops: 10, durOps: 13).ConsistencyWarning(10);

        Assert.NotNull(w);
        Assert.Contains("track_wal_io_timing", w);
    }

    [Fact]
    public void FsyncsComTempoNaoSaoAvisados() =>
        Assert.Null(Snap(work: 384_000, dur: 20_000, ops: 10, durOps: 13).ConsistencyWarning(10));

    /// Uma leitura nao tem fsync de commit: zero esperas e zero tempo e o normal.
    [Fact]
    public void ZeroEsperasEZeroTempoNaoEProblema() =>
        Assert.Null(Snap(work: 1000, dur: 0, ops: 30, durOps: 0).ConsistencyWarning(30));

    // ---- as conferencias que ja existiam, agora travadas ---------------------

    [Fact]
    public void ContagemDeOperacoesForaDaFolgaEAvisada()
    {
        string? w = Snap(work: 100, ops: 30).ConsistencyWarning(300, opsAllowance: 24);
        Assert.NotNull(w);
        Assert.Contains("operacoes", w);
    }

    [Fact]
    public void TrabalhoNegativoEAvisado() =>
        Assert.NotNull(Snap(Engine.Mongo, work: -5, dur: 100, ops: 10).ConsistencyWarning(10));

    // ---- o limite da durabilidade do Mongo ----------------------------------

    /// O caso MEDIDO no Mongo L3: latencia total 3 181 817 us, sync 3 280 726 us
    /// (103%). Derivado ingenuamente o trabalho da -98 909 us; o limite o leva a
    /// zero e a durabilidade ao total, e a soma continua sendo o total exato.
    [Fact]
    public void SyncMaiorQueATotalEmL3VaiParaZeroDeTrabalhoENaoNegativo()
    {
        var bruto = Snap(Engine.Mongo, work: 3_181_817 - 3_280_726, dur: 3_280_726, ops: 50);
        Assert.True(bruto.WorkMicros < 0);

        var limitado = bruto.WithDurabilityCapped();

        Assert.Equal(0, limitado.WorkMicros);
        Assert.Equal(3_181_817, limitado.DurabilityMicros);
        Assert.Equal(bruto.TotalMicros, limitado.TotalMicros);   // o total nao muda
        Assert.Equal(98_909, limitado.Extra["durability_capped_us"]);
    }

    /// Sem corte, devolve o mesmo objeto: nao toca em quem esta consistente.
    [Fact]
    public void LimiteNaoMexeEmDeltaConsistente()
    {
        var ok = Snap(Engine.Mongo, work: 10_000, dur: 54_000, ops: 20);
        Assert.Same(ok, ok.WithDurabilityCapped());
    }

    /// O excesso do sync do Mongo varia de ~3% a 108% entre repeticoes da MESMA
    /// celula (L3: 103% e depois 208% de sync/latencia), entao nenhum limiar separa
    /// "normal" de "anormal". O corte e registrado, nao vira aviso -- e o relatorio
    /// nao apresenta a divisao do Mongo. Este teste documenta a decisao.
    // (trabalho derivado, sync) com TOTAL = soma > 0, como nos casos medidos:
    [Theory]
    [InlineData(-98_909, 3_280_726)]       // 1a medicao em L3: sync = 103% da latencia
    [InlineData(-800_000, 3_000_000)]      // ~136%
    [InlineData(-3_435_183, 6_617_000)]    // 2a medicao em L3: sync = 208% da latencia
    public void ExcessoDeQualquerTamanhoERegistradoMasNaoViraAviso(double trabalho, double sync)
    {
        var bruto = Snap(Engine.Mongo, work: trabalho, dur: sync, ops: 50);
        Assert.True(bruto.TotalMicros > 0, "entrada fisicamente impossivel: total <= 0");

        var limitado = bruto.WithDurabilityCapped();

        Assert.Equal(-trabalho, limitado.Extra["durability_capped_us"]);
        Assert.Equal(bruto.TotalMicros, limitado.TotalMicros);
        Assert.Null(limitado.ConsistencyWarning(50));
    }

    /// Para o PostgreSQL a atribuicao e exata; o limite nunca atua.
    [Fact]
    public void PostgresNuncaEAfetadoPeloLimite()
    {
        var pg = Snap(Engine.Postgres, work: 62_000, dur: 54_600, ops: 50);
        Assert.Same(pg, pg.WithDurabilityCapped());
    }

    // ---- operacoes alheias do MongoDB ----------------------------------------

    /// O caso MEDIDO: Q8 em 100k, 30 execucoes de ~285 ms + 4 leituras internas do
    /// Mongo (~230 us cada). Dividir pelo Ops do servidor (34) diluia a media em
    /// ~12%; o denominador tem de ser o que o harness emitiu (30).
    [Fact]
    public void LeiturasAlheiasNaoDiluemAMedia()
    {
        var bruto = Snap(Engine.Mongo, work: 30 * 285_000.0 + 4 * 230, ops: 34);
        double diluida = bruto.WorkPerOp;

        var norm = bruto.WithEmittedOps(30);

        Assert.Equal(30, norm.Ops);
        Assert.InRange(norm.WorkPerOp, 285_000, 285_050);
        Assert.True(diluida < 252_000, "o caso de teste deveria reproduzir a diluicao de ~12%");
        Assert.Equal(34, norm.Extra["server_ops_raw"]);    // a contagem bruta fica registrada
    }

    [Fact]
    public void WithEmittedOpsNaoMexeNosTempos()
    {
        var bruto = Snap(Engine.Mongo, work: 8_550_920, dur: 0, ops: 34);
        var norm = bruto.WithEmittedOps(30);

        Assert.Equal(bruto.WorkMicros, norm.WorkMicros);
        Assert.Equal(bruto.DurabilityMicros, norm.DurabilityMicros);
    }

    /// A folga cresce com a janela: uma janela longa de 90 s tem dezenas de leituras alheias.
    [Theory]
    [InlineData(0.0, 1)]
    [InlineData(8.5, 6)]      // Q8 em 100k: ~4 observadas
    [InlineData(90.0, 46)]    // janela longa
    public void FolgaDoMongoCrescecomAJanela(double segundos, long esperada) =>
        Assert.Equal(esperada, CounterSnapshot.BackgroundOpsAllowance(Engine.Mongo, segundos));

    /// O PostgreSQL nao tem leitura alheia: o pg_stat_statements so ve backends de
    /// cliente. Folga zero em qualquer janela.
    [Theory]
    [InlineData(0.0)]
    [InlineData(8.5)]
    [InlineData(90.0)]
    public void FolgaDoPostgresEZero(double segundos) =>
        Assert.Equal(0, CounterSnapshot.BackgroundOpsAllowance(Engine.Postgres, segundos));

    /// A folga nao pode esconder um erro de verdade: o caso que o aviso existe para
    /// pegar (servidor contando 10x o emitido) continua reprovado.
    [Fact]
    public void FolgaProporcionalNaoEscondeErroGrosseiro()
    {
        long folga = CounterSnapshot.BackgroundOpsAllowance(Engine.Mongo, 8.5);
        Assert.NotNull(Snap(Engine.Mongo, work: 1000, ops: 300).ConsistencyWarning(30, folga));
        Assert.Null(Snap(Engine.Mongo, work: 1000, ops: 34).ConsistencyWarning(30, folga));
    }
}
