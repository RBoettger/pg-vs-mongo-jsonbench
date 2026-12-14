namespace Bench;

/// Portao de correcao: as duas engines tem de devolver O MESMO resultado antes
/// de qualquer comparacao de desempenho.
///
/// Isto pega deriva semantica acidental, que e a falha mais perigosa da bancada
/// porque nao da erro em lugar nenhum. Exemplo concreto: um indice de expressao
/// do PG nao usado por incompatibilidade de tipo faria a consulta devolver menos
/// linhas e rodar mais rapido -- e o resultado apareceria como "o PostgreSQL e
/// mais lento que o Mongo nesta consulta" ou, pior, como vitoria.
public static class Verify
{
    public sealed record Divergence(
        string QueryId,
        long PostgresCount,
        long MongoCount,
        string? PostgresChecksum,
        string? MongoChecksum)
    {
        public string Describe() =>
            PostgresCount != MongoCount
                ? $"{QueryId}: o PostgreSQL devolveu {PostgresCount:N0} e o MongoDB " +
                  $"{MongoCount:N0} -- predicacao diferente, nao desempenho diferente"
                : $"{QueryId}: as duas devolveram {PostgresCount:N0} linhas, mas com " +
                  $"conteudo diferente (checksum {PostgresChecksum?[..12]} vs " +
                  $"{MongoChecksum?[..12]}) -- mesma contagem, documentos diferentes";
    }

    /// Compara uma consulta entre as duas engines. Devolve null se sao iguais.
    public static Divergence? Compare(string queryId, QueryOutcome pg, QueryOutcome mongo)
    {
        if (pg.Count != mongo.Count ||
            !string.Equals(pg.Checksum, mongo.Checksum, StringComparison.Ordinal))
            return new Divergence(queryId, pg.Count, mongo.Count, pg.Checksum, mongo.Checksum);

        return null;
    }

    /// Equivalencia de indice. Se o GIN de SKUs e o multikey {"items.sku":1}
    /// divergirem muito, indexei coisas diferentes dos dois lados e a comparacao
    /// de consulta nao vale.
    ///
    /// A tolerancia e de 2%: as contagens vem de caminhos diferentes (uma soma de
    /// cardinality() no PG, o indexDetails do Mongo), entao divergencia pequena e
    /// de metodo de contagem; divergencia grande e de desenho.
    public static string? CompareIndexEntries(
        IReadOnlyDictionary<string, long> pg,
        IReadOnlyDictionary<string, long> mongo)
    {
        var problems = new List<string>();

        foreach (var (key, pgCount) in pg)
        {
            if (!mongo.TryGetValue(key, out long mCount))
            {
                problems.Add($"{key}: existe no PostgreSQL mas nao no MongoDB");
                continue;
            }

            if (pgCount == 0 && mCount == 0) continue;

            double ratio = mCount > 0 ? pgCount / (double)mCount : double.PositiveInfinity;
            if (ratio is < 0.98 or > 1.02)
                problems.Add(
                    $"{key}: {pgCount:N0} entradas no PostgreSQL contra {mCount:N0} no " +
                    $"MongoDB ({ratio:N2}x) -- os dois indices nao indexam a mesma coisa");
        }

        return problems.Count == 0 ? null : string.Join("; ", problems);
    }

    /// Uso de indice. Um seq scan ou COLLSCAN onde se esperava indice e bug de
    /// configuracao, nao resultado -- e o relatorio nao pode apresentar como
    /// desempenho o que e erro de esquema.
    ///
    /// ExpectPg/ExpectMongo vazio significa "varredura completa esperada", e aí
    /// o que seria erro e aparecer um indice.
    public static string? CheckPlan(QuerySpec q, Engine engine, string explainJson)
    {
        string expected = engine == Engine.Postgres ? q.ExpectPg : q.ExpectMongo;

        if (expected.Length == 0)
        {
            // varredura esperada: confere que NAO apareceu indice nenhum
            bool usedIndex = engine == Engine.Postgres
                ? explainJson.Contains("Index Scan", StringComparison.Ordinal) ||
                  explainJson.Contains("Bitmap Index Scan", StringComparison.Ordinal)
                : explainJson.Contains("IXSCAN", StringComparison.Ordinal);

            return usedIndex
                ? $"{q.Id} em {engine}: esperava varredura completa, mas o plano usa " +
                  "indice. O catalogo e o esquema discordam."
                : null;
        }

        return explainJson.Contains(expected, StringComparison.Ordinal)
            ? null
            : $"{q.Id} em {engine}: o plano nao usa o indice esperado '{expected}'. " +
              "Seq scan ou COLLSCAN inesperado e bug de configuracao, nao resultado.";
    }
}
