using System.Text.Json;
using Xunit;
using Bench;

namespace Bench.Tests;

/// O invariante de seletividade e a premissa do eixo de complexidade: as consultas
/// Q1-Q10 sao as mesmas nos tres niveis, logo os campos que elas filtram precisam
/// ter a MESMA distribuicao nos tres. Se a seletividade variar com o nivel, a
/// figura "tempo de engine x nivel de complexidade" mistura duas variaveis e nao
/// mede o que diz medir. Cada teste aqui corresponde a um item da secao de
/// verificacao do plano.
public class InvariantTests
{
    /// Amostra para o perfil estatistico. Os tres niveis usam fluxos de aleatorio
    /// independentes (a seed mistura o nivel), entao os perfis coincidem apenas
    /// dentro do erro de amostragem -- e N e escolhido para que esse erro seja
    /// pequeno em relacao ao desvio que se quer detectar.
    private const int NProfile = 4_000;

    /// Amostra para unicidade de _id, que nao precisa de estatistica.
    private const int NUnique = 2_000;

    /// Tolerancia derivada, nao arbitrada. Para uma proporcao, o erro padrao e
    /// sqrt(p(1-p)/N), maximo em p=0,5: 0,5/sqrt(N). Com N=4000 isso da 0,0079,
    /// e quatro erros padrao sao ~0,032. A amplitude esperada entre tres estimativas
    /// independentes e ~1,7 erro padrao (~0,013), entao a tolerancia tem folga de
    /// ~2,4x contra ruido e ainda pega qualquer deriva de desenho real -- como a
    /// versao inicial deste gerador, em que as tags iam de 3-5 em L1 a 8-16 em L3 e
    /// a Q4 media seletividades diferentes em cada nivel.
    private static readonly double Tol = 4 * 0.5 / Math.Sqrt(NProfile);

    /// Para uma MEDIA de contagem, o erro padrao e sd/sqrt(N), e o desvio vem do
    /// proprio sorteio: HotTags e uniforme em {3,4,5} (sd 0,816) e HotItems em
    /// {4..8} (sd 1,414). Quatro erros padrao, pelo mesmo raciocinio de Tol.
    private static double TolMedia(double sd) => 4 * sd / Math.Sqrt(NProfile);

    private sealed record Perfil(
        double HotTagsPorDoc,
        double HotSkusPorDoc,
        double TaxaDeCoupon,
        Dictionary<string, double> Status,
        Dictionary<string, double> Cidades,
        Dictionary<string, double> Canais,
        int SkusDistintos);

    // ---- presenca de campo ---------------------------------------------------

    /// Os campos que as consultas filtram tem de existir em TODO documento dos tres
    /// niveis. Um campo ausente em L3 faria a Q2 retornar menos linhas la e o
    /// resultado pareceria "o PostgreSQL ficou mais rapido em L3".
    [Theory]
    [InlineData(Complexity.L1)]
    [InlineData(Complexity.L2)]
    [InlineData(Complexity.L3)]
    public void CamposConsultadosExistemEmTodoDocumento(Complexity level)
    {
        var gen = new DocGen(level);

        for (long i = 0; i < 200; i++)
        {
            using var jd = JsonDocument.Parse(gen.Generate(i));
            var r = jd.RootElement;

            Assert.True(r.TryGetProperty("_id", out _), $"{level} doc {i}: sem _id");
            Assert.True(r.TryGetProperty("status", out _), $"{level} doc {i}: sem status");
            Assert.True(r.TryGetProperty("created_at", out _), $"{level} doc {i}: sem created_at");
            Assert.True(r.TryGetProperty("channel", out _), $"{level} doc {i}: sem channel");
            Assert.True(r.TryGetProperty("tags", out var tags), $"{level} doc {i}: sem tags");
            Assert.True(r.TryGetProperty("items", out var items), $"{level} doc {i}: sem items");
            Assert.True(r.TryGetProperty("total_cents", out var total), $"{level} doc {i}: sem total_cents");

            // Q2 percorre customer.address.city. O caminho e o mesmo nos tres niveis:
            // em L2/L3 o customer ganha addresses[], mas address e PRESERVADO.
            Assert.True(r.TryGetProperty("customer", out var c), $"{level} doc {i}: sem customer");
            Assert.True(c.TryGetProperty("address", out var addr), $"{level} doc {i}: sem customer.address");
            Assert.True(addr.TryGetProperty("city", out var city), $"{level} doc {i}: sem customer.address.city");
            Assert.False(string.IsNullOrEmpty(city.GetString()));

            // Q5 e Q8 percorrem items[].sku
            Assert.NotEmpty(items.EnumerateArray());
            foreach (var it in items.EnumerateArray())
                Assert.True(it.TryGetProperty("sku", out _), $"{level} doc {i}: item sem sku");

            Assert.NotEmpty(tags.EnumerateArray());

            // total_cents inteiro, nao decimal: evita a assimetria entre o double do
            // BSON e o numeric do jsonb.
            Assert.Equal(JsonValueKind.Number, total.ValueKind);
            Assert.DoesNotContain(".", total.GetRawText());
            Assert.True(total.TryGetInt64(out _));
        }
    }

    // ---- invariante de seletividade -----------------------------------------

    /// O coracao do desenho. Os tres perfis tem de coincidir dentro da tolerancia
    /// de amostragem; o volume extra de L2/L3 vem de vocabulario FRIO e disjunto,
    /// que nenhuma consulta filtra.
    [Fact]
    public void SeletividadeEIdenticaNosTresNiveis()
    {
        var p1 = Medir(Complexity.L1);
        var p2 = Medir(Complexity.L2);
        var p3 = Medir(Complexity.L3);

        // Q4: containment em array de tags
        Comparar("tags quentes por doc", p1.HotTagsPorDoc, p2.HotTagsPorDoc, p3.HotTagsPorDoc, TolMedia(0.816));

        // Q5: igualdade em items[].sku
        Comparar("skus quentes por doc", p1.HotSkusPorDoc, p2.HotSkusPorDoc, p3.HotSkusPorDoc, TolMedia(1.414));

        // Q6: existencia de campo opcional
        Comparar("taxa de coupon", p1.TaxaDeCoupon, p2.TaxaDeCoupon, p3.TaxaDeCoupon, Tol);

        // Q3 e Q7: distribuicao de status
        CompararDistribuicao("status", p1.Status, p2.Status, p3.Status);

        // Q2: igualdade em escalar aninhado
        CompararDistribuicao("cidade", p1.Cidades, p2.Cidades, p3.Cidades);

        // Q10: full scan com predicado nao indexado
        CompararDistribuicao("canal", p1.Canais, p2.Canais, p3.Canais);
    }

    /// O espaco de SKU quente e fechado e identico nos tres niveis: e ele que fixa a
    /// seletividade da Q5. Os SKUs de enchimento usam prefixo disjunto (SKUX-) e
    /// portanto nunca colidem com um parametro de consulta.
    [Fact]
    public void EspacoDeSkuQuenteEFechadoEDisjunto()
    {
        foreach (Complexity level in (Complexity[])[Complexity.L1, Complexity.L2, Complexity.L3])
        {
            var gen = new DocGen(level);
            var quentes = new HashSet<string>(StringComparer.Ordinal);
            var frios = new HashSet<string>(StringComparer.Ordinal);

            for (long i = 0; i < 400; i++)
            {
                using var jd = JsonDocument.Parse(gen.Generate(i));
                foreach (var it in jd.RootElement.GetProperty("items").EnumerateArray())
                {
                    string sku = it.GetProperty("sku").GetString()!;
                    if (sku.StartsWith("SKU-", StringComparison.Ordinal)) quentes.Add(sku);
                    else if (sku.StartsWith("SKUX-", StringComparison.Ordinal)) frios.Add(sku);
                    else Assert.Fail($"{level}: sku com prefixo inesperado '{sku}'");
                }
            }

            Assert.True(quentes.Count <= Settings.HotSkuSpace,
                $"{level}: {quentes.Count} skus quentes distintos, acima do espaco de {Settings.HotSkuSpace}");
            Assert.True(quentes.Count > 500, $"{level}: so {quentes.Count} skus quentes distintos");
            Assert.Empty(quentes.Intersect(frios, StringComparer.Ordinal));

            // L1 nao tem enchimento; L2 e L3 tem
            if (level == Complexity.L1) Assert.Empty(frios);
            else Assert.NotEmpty(frios);
        }
    }

    /// Justificativa de desenho para guardar created_at como string: em ISO-8601 UTC
    /// a ordem lexicografica E a cronologica, entao o BETWEEN do PostgreSQL e o
    /// $gte/$lt do Mongo sao semanticamente identicos, sem dar ao Mongo um tipo
    /// nativo de data que o jsonb nao tem. Se esta propriedade cair, a Q3 compara
    /// coisas diferentes.
    [Theory]
    [InlineData(Complexity.L1)]
    [InlineData(Complexity.L2)]
    [InlineData(Complexity.L3)]
    public void OrdemLexicograficaDeCreatedAtEACronologica(Complexity level)
    {
        var gen = new DocGen(level);
        var datas = new List<string>(200);

        for (long i = 0; i < 200; i++)
        {
            using var jd = JsonDocument.Parse(gen.Generate(i));
            datas.Add(jd.RootElement.GetProperty("created_at").GetString()!);
        }

        var porTexto = datas.OrderBy(s => s, StringComparer.Ordinal).ToList();
        var porInstante = datas
            .OrderBy(s => DateTime.Parse(s, null, System.Globalization.DateTimeStyles.RoundtripKind))
            .ThenBy(s => s, StringComparer.Ordinal)
            .ToList();

        Assert.Equal(porInstante, porTexto);

        // comprimento fixo: sem isso a comparacao lexicografica quebraria
        Assert.All(datas, d => Assert.Equal(24, d.Length));
        Assert.All(datas, d => Assert.EndsWith("Z", d, StringComparison.Ordinal));
    }

    /// O _id e a mesma string nos dois SGBDs e tem de ser unico: e o par exato do
    /// indice _id do Mongo e do indice unico por expressao do PostgreSQL. Hex puro
    /// tambem garante insercao aleatoria no indice nos dois lados, sem a vantagem de
    /// insercao sequencial para nenhum.
    [Theory]
    [InlineData(Complexity.L1)]
    [InlineData(Complexity.L2)]
    [InlineData(Complexity.L3)]
    public void IdEUnicoEHexDeComprimentoFixo(Complexity level)
    {
        var vistos = new HashSet<string>(StringComparer.Ordinal);
        var gen = new DocGen(level);

        for (long i = 0; i < NUnique; i++)
        {
            using var jd = JsonDocument.Parse(gen.Generate(i));
            string id = jd.RootElement.GetProperty("_id").GetString()!;

            Assert.Equal(24, id.Length);
            Assert.True(id.All(Uri.IsHexDigit), $"_id nao e hex: '{id}'");
            Assert.True(vistos.Add(id), $"{level}: _id repetido '{id}' no indice {i}");
            Assert.Equal(id, DocGen.IdOf(level, i));
        }
    }

    // ---- auxiliares ----------------------------------------------------------

    private static Perfil Medir(Complexity level)
    {
        var gen = new DocGen(level);
        var status = new Dictionary<string, int>(StringComparer.Ordinal);
        var cidades = new Dictionary<string, int>(StringComparer.Ordinal);
        var canais = new Dictionary<string, int>(StringComparer.Ordinal);
        var skus = new HashSet<string>(StringComparer.Ordinal);
        long hotTags = 0, hotSkus = 0, coupons = 0;

        for (long i = 0; i < NProfile; i++)
        {
            using var jd = JsonDocument.Parse(gen.Generate(i));
            var r = jd.RootElement;

            Inc(status, r.GetProperty("status").GetString()!);
            Inc(canais, r.GetProperty("channel").GetString()!);
            Inc(cidades, r.GetProperty("customer").GetProperty("address").GetProperty("city").GetString()!);

            if (r.TryGetProperty("coupon", out _)) coupons++;

            foreach (var t in r.GetProperty("tags").EnumerateArray())
                if (Vocab.HotTags.Contains(t.GetString()!, StringComparer.Ordinal)) hotTags++;

            foreach (var it in r.GetProperty("items").EnumerateArray())
            {
                string sku = it.GetProperty("sku").GetString()!;
                if (sku.StartsWith("SKU-", StringComparison.Ordinal)) { hotSkus++; skus.Add(sku); }
            }
        }

        return new Perfil(
            hotTags / (double)NProfile,
            hotSkus / (double)NProfile,
            coupons / (double)NProfile,
            Normalizar(status),
            Normalizar(cidades),
            Normalizar(canais),
            skus.Count);
    }

    private static void Inc(Dictionary<string, int> d, string k) => d[k] = d.GetValueOrDefault(k) + 1;

    private static Dictionary<string, double> Normalizar(Dictionary<string, int> d)
    {
        double total = d.Values.Sum();
        return d.ToDictionary(kv => kv.Key, kv => kv.Value / total, StringComparer.Ordinal);
    }

    private static void Comparar(string nome, double a, double b, double c, double tol)
    {
        double max = Math.Max(a, Math.Max(b, c));
        double min = Math.Min(a, Math.Min(b, c));
        Assert.True(max - min <= tol,
            $"{nome}: L1={a:F3} L2={b:F3} L3={c:F3} - amplitude {max - min:F3} acima da tolerancia {tol:F3}");
    }

    private static void CompararDistribuicao(
        string nome,
        Dictionary<string, double> a,
        Dictionary<string, double> b,
        Dictionary<string, double> c)
    {
        // o vocabulario tem de ser o mesmo: um valor que so aparece num nivel
        // significaria que aquele nivel tem um dominio diferente
        Assert.Equal(a.Keys.OrderBy(k => k, StringComparer.Ordinal), b.Keys.OrderBy(k => k, StringComparer.Ordinal));
        Assert.Equal(a.Keys.OrderBy(k => k, StringComparer.Ordinal), c.Keys.OrderBy(k => k, StringComparer.Ordinal));

        foreach (string k in a.Keys)
            Comparar($"{nome}='{k}'", a[k], b[k], c[k], Tol);
    }
}
