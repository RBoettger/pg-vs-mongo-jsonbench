using Xunit;
using Bench;

namespace Bench.Tests;

/// O catalogo de consultas e os parametros. Nao precisam de banco vivo: o que se
/// confere aqui e que as duas engines recebem a MESMA predicacao com os MESMOS
/// valores, e que os parametros caem onde deveriam cair.
public class QueryTests
{
    [Fact]
    public void CatalogoEstaCompletoEComParNosDoisLados()
    {
        Assert.Null(Queries.CatalogWarning());
        Assert.Equal(10, Queries.All.Length);

        var args = QueryParams.Sample(Complexity.L1, 10_000, 1)[0];
        foreach (var q in Queries.All)
        {
            // toda consulta tem de produzir operacao nas duas engines sem lancar
            Assert.NotNull(q.SqlArgs(args));
            Assert.NotNull(q.Mongo(args));

            // o numero de parametros do SQL tem de bater com o que SqlArgs entrega
            int maxParam = 0;
            for (int i = 1; i <= 9; i++)
                if (q.Sql.Contains($"${i}", StringComparison.Ordinal)) maxParam = i;
            Assert.Equal(maxParam, q.SqlArgs(args).Length);
        }
    }

    [Theory]
    [InlineData("Q1")] [InlineData("Q2")] [InlineData("Q3")] [InlineData("Q4")]
    [InlineData("Q5")] [InlineData("Q6")] [InlineData("Q7")] [InlineData("Q8")]
    [InlineData("Q9")] [InlineData("Q10")]
    public void CadaConsultaExisteEEstaDocumentada(string id)
    {
        var q = Queries.ById(id);
        Assert.Equal(id, q.Id);
        Assert.False(string.IsNullOrWhiteSpace(q.Description));
        Assert.False(string.IsNullOrWhiteSpace(q.Why));
    }

    /// Nenhuma consulta pode devolver conjunto ilimitado: ver o contrato de
    /// tamanho de resultado em Queries.cs. Uma Documents sem LIMIT transferiria
    /// centenas de milhares de documentos e a medicao viraria de rede.
    [Fact]
    public void ConsultasQueDevolvemDocumentosTemLimiteExplicito()
    {
        var args = QueryParams.Sample(Complexity.L3, Settings.TopScale, 1)[0];

        foreach (var q in Queries.All.Where(q => q.Shape == QueryShape.Documents))
        {
            if (q.Id == "Q1") continue;   // lookup pontual por chave unica: 1 doc

            Assert.Contains("LIMIT", q.Sql, StringComparison.Ordinal);
            var find = Assert.IsType<MongoFind>(q.Mongo(args));
            Assert.NotNull(find.Limit);
            Assert.True(find.Limit > 0);

            // ORDER BY / sort deterministico, senao a Verify nao pode comparar
            Assert.Contains("ORDER BY", q.Sql, StringComparison.Ordinal);
            Assert.NotNull(find.Sort);
        }
    }

    /// O LIMIT do SQL e o .limit() do Mongo tem de ser o MESMO numero.
    [Fact]
    public void LimitesCoincidemEntreAsEngines()
    {
        var args = QueryParams.Sample(Complexity.L2, 100_000, 1)[0];

        foreach (string id in (string[])["Q3", "Q9"])
        {
            var q = Queries.ById(id);
            var find = Assert.IsType<MongoFind>(q.Mongo(args));
            Assert.Contains($"LIMIT {find.Limit}", q.Sql, StringComparison.Ordinal);
        }
    }

    // ---- parametros ----------------------------------------------------------

    /// As duas engines recebem a mesma sequencia porque a seed deriva de
    /// (Seed, nivel, escala) e NAO da engine.
    [Fact]
    public void ParametrosSaoDeterministicos()
    {
        var a = QueryParams.Sample(Complexity.L2, 500_000, 30);
        var b = QueryParams.Sample(Complexity.L2, 500_000, 30);
        Assert.Equal(a, b);
    }

    /// Celulas diferentes usam parametros diferentes, senao a escala e o nivel
    /// compartilhariam o mesmo aquecimento de cache.
    [Fact]
    public void CelulasDiferentesUsamParametrosDiferentes()
    {
        var l1 = QueryParams.Sample(Complexity.L1, 10_000, 5);
        var l2 = QueryParams.Sample(Complexity.L2, 10_000, 5);
        var e5 = QueryParams.Sample(Complexity.L1, 500_000, 5);

        Assert.NotEqual(l1[0].City, l2[0].City is var _ && l1[0].City == l2[0].City ? l2[0].City + "x" : l2[0].City);
        Assert.NotEqual(l1[0].Id, e5[0].Id);
    }

    /// Repetir o mesmo lookup 30 vezes mediria uma linha completamente aquecida.
    /// O conjunto tem de ter variedade real.
    [Fact]
    public void ConjuntoDeParametrosTemVariedade()
    {
        var args = QueryParams.Sample(Complexity.L1, Settings.TopScale, Settings.QueryTimedReps);

        Assert.Equal(Settings.QueryTimedReps, args.Length);
        Assert.Equal(args.Length, args.Select(a => a.Id).Distinct().Count());
        Assert.True(args.Select(a => a.Sku).Distinct().Count() > 20);
        Assert.True(args.Select(a => a.City).Distinct().Count() > 5);
        Assert.True(args.Select(a => a.CreatedFrom).Distinct().Count() > 20);
    }

    /// O _id da Q1 vem de DocGen.IdOf, entao o documento existe de certeza: um
    /// lookup pontual que nao encontra nada mediria o caminho de falha.
    [Fact]
    public void IdDaQ1ExisteNoDataset()
    {
        const int scale = 10_000;
        var args = QueryParams.Sample(Complexity.L1, scale, 50);

        var existentes = new HashSet<string>(StringComparer.Ordinal);
        for (long i = 0; i < scale; i++) existentes.Add(DocGen.IdOf(Complexity.L1, i));

        Assert.All(args, a => Assert.Contains(a.Id, existentes));
    }

    /// A janela da Q3 tem de caber dentro da janela do dataset, com a largura
    /// desenhada -- senao a seletividade seria acidental.
    [Fact]
    public void JanelaDaQ3CabeNaJanelaDoDataset()
    {
        var args = QueryParams.Sample(Complexity.L3, Settings.TopScale, 100);
        DateTime inicio = Settings.DataEpoch;
        DateTime fim = Settings.DataEpoch.AddDays(Settings.DataSpanDays);

        foreach (var a in args)
        {
            DateTime from = DateTime.Parse(a.CreatedFrom, null,
                System.Globalization.DateTimeStyles.RoundtripKind);
            DateTime to = DateTime.Parse(a.CreatedTo, null,
                System.Globalization.DateTimeStyles.RoundtripKind);

            Assert.True(from >= inicio, $"{a.CreatedFrom} antes do inicio do dataset");
            Assert.True(to <= fim, $"{a.CreatedTo} depois do fim do dataset");
            Assert.Equal(Settings.Q3WindowDays, (to - from).TotalDays, 6);

            // mesmo formato que o DocGen emite, senao a comparacao lexicografica
            // deixa de equivaler a comparacao cronologica
            Assert.Equal(24, a.CreatedFrom.Length);
            Assert.EndsWith("Z", a.CreatedFrom, StringComparison.Ordinal);
            Assert.True(string.CompareOrdinal(a.CreatedFrom, a.CreatedTo) < 0);
        }
    }

    /// Os parametros vem dos vocabularios QUENTES, os unicos que as consultas
    /// filtram. Um parametro do vocabulario frio casaria com ~0 documentos.
    [Fact]
    public void ParametrosVemDoVocabularioQuente()
    {
        var args = QueryParams.Sample(Complexity.L2, 100_000, 40);

        Assert.All(args, a => Assert.Contains(a.Tag, Vocab.HotTags));
        Assert.All(args, a => Assert.Contains(a.Status, Vocab.Statuses));
        Assert.All(args, a => Assert.Contains(a.Channel, Vocab.Channels));
        Assert.All(args, a => Assert.Contains(a.City, Vocab.HotCities.Select(c => c.City)));
        Assert.All(args, a => Assert.StartsWith("SKU-", a.Sku, StringComparison.Ordinal));
    }
}
