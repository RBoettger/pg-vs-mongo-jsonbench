using System.Globalization;

namespace Bench;

/// Valores de parametro de uma execucao de consulta. Os MESMOS valores vao para
/// as duas engines, para que a seletividade seja identica e nao uma coincidencia.
public sealed record QueryArgs
{
    /// Q1. Vem de DocGen.IdOf, entao existe de certeza -- um lookup pontual que
    /// nao encontra nada mediria o caminho de falha, nao o de acerto.
    public required string Id { get; init; }

    /// Q2. 1 de 16 cidades quentes: ~6,25% dos documentos.
    public required string City { get; init; }

    /// Q3 e Q9. Distribuicao enviesada de 6 valores.
    public required string Status { get; init; }

    /// Q3. Janela de 30 dias dentro dos 730 do dataset: ~4,1%, que com o status
    /// da ~1,2% dos documentos.
    public required string CreatedFrom { get; init; }
    public required string CreatedTo { get; init; }

    /// Q4. 1 de 16 tags quentes, com 3-5 por documento: ~25% dos documentos.
    public required string Tag { get; init; }

    /// Q5. 1 de 2000 SKUs quentes, com 4-8 itens quentes por documento: ~0,3%.
    public required string Sku { get; init; }

    /// Q10. 1 de 6 canais: ~16,7%.
    public required string Channel { get; init; }
}

/// Amostragem deterministica dos parametros de consulta.
///
/// Uma celula usa um CONJUNTO FIXO de tuplas, nao uma so: repetir o mesmo lookup
/// pontual 30 vezes mediria uma linha completamente aquecida em cache, que e um
/// caso degenerado. Com 30 tuplas distintas, a repeticao i usa args[i], as duas
/// engines recebem exatamente a mesma sequencia, e a seletividade media e a
/// desenhada.
///
/// A seed deriva de (Seed, nivel, escala) -- nao da engine. E isso que garante
/// que PostgreSQL e MongoDB recebam a mesma sequencia na mesma celula.
public static class QueryParams
{
    public static QueryArgs[] Sample(Complexity level, int scale, int count)
    {
        ulong seed = Mix(Mix(Mix((ulong)Settings.Seed) ^ (ulong)(int)level) ^ (ulong)scale);
        var rng = new Rng(seed);

        var all = new QueryArgs[count];
        for (int i = 0; i < count; i++)
        {
            var (city, _) = rng.Pick(Vocab.HotCities);

            int startDay = rng.Range(0, Settings.DataSpanDays - Settings.Q3WindowDays);
            DateTime from = Settings.DataEpoch.AddDays(startDay);
            DateTime to = from.AddDays(Settings.Q3WindowDays);

            all[i] = new QueryArgs
            {
                // indice qualquer dentro da escala: todo documento 0..scale-1 existe
                Id = DocGen.IdOf(level, rng.Next(scale)),
                City = city,
                Status = Vocab.Statuses[rng.PickWeighted(Vocab.StatusWeights)],
                CreatedFrom = Iso(from),
                CreatedTo = Iso(to),
                Tag = rng.Pick(Vocab.HotTags),
                Sku = Vocab.HotSku(rng.Next(Settings.HotSkuSpace)),
                Channel = rng.Pick(Vocab.Channels)
            };
        }
        return all;
    }

    /// Mesmo formato que o DocGen emite em created_at. A ordem lexicografica
    /// deste formato E a cronologica, e e por isso que o BETWEEN do PostgreSQL e
    /// o $gte/$lt do MongoDB sao semanticamente identicos sobre string.
    private static string Iso(DateTime t) =>
        t.ToString("yyyy-MM-ddTHH:mm:ss.fff", CultureInfo.InvariantCulture) + "Z";

    private static ulong Mix(ulong z)
    {
        z += 0x9E3779B97F4A7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }
}
