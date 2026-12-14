using MongoDB.Bson;

namespace Bench;

/// O que a consulta devolve. Decide o contrato de consumo e como a Verify
/// compara as duas engines.
public enum QueryShape
{
    /// Devolve UM numero. O predicado e avaliado sobre todos os casamentos, mas
    /// nenhum documento e materializado nem transferido.
    Count,
    /// Devolve um numero limitado de documentos ou de colunas projetadas.
    Documents,
    /// Devolve as linhas de uma agregacao (poucas, por construcao).
    Aggregate
}

public abstract record MongoOp;

public sealed record MongoCount(BsonDocument Filter) : MongoOp;

public sealed record MongoFind(
    BsonDocument Filter,
    BsonDocument? Projection = null,
    BsonDocument? Sort = null,
    int? Limit = null) : MongoOp;

public sealed record MongoAggregate(BsonDocument[] Pipeline) : MongoOp;

public sealed record QuerySpec
{
    public required string Id { get; init; }
    public required string Description { get; init; }
    public required QueryShape Shape { get; init; }

    /// SQL do PostgreSQL, com parametros posicionais $1..$n.
    public required string Sql { get; init; }
    public required Func<QueryArgs, object[]> SqlArgs { get; init; }

    public required Func<QueryArgs, MongoOp> Mongo { get; init; }

    /// Plano esperado. A verificacao confere isto contra o EXPLAIN de cada lado:
    /// um seq scan ou COLLSCAN onde se esperava indice e bug de configuracao, nao
    /// resultado. String vazia significa "varredura completa esperada".
    public required string ExpectPg { get; init; }
    public required string ExpectMongo { get; init; }

    public string Why { get; init; } = "";
}

/// =============================================================================
///  Catalogo Q1..Q10. Mesma predicacao logica, mesmos valores de parametro.
///
///  CONTRATO DE TAMANHO DE RESULTADO -- decidido na implementacao, o plano nao
///  tratava disto, e sem tratar o catalogo nao mediria o que diz medir.
///
///  Varios predicados do catalogo sao pouco seletivos de proposito: a Q4 casa
///  ~25% dos documentos e a Q6 ~30%. Devolver os documentos inteiros seria, em
///  L3 com 500k, transferir 125.000 x 70 KB = ~8,8 GB por execucao -- e a medicao
///  passaria a ser de materializacao e de rede, nao de engine. Pior: seria
///  exatamente a assimetria que este projeto evita, porque Npgsql devolve texto
///  e MongoDB.Driver devolve BSON desserializado.
///
///  Entao cada consulta tem um contrato de tamanho declarado:
///
///    - Count       -> o predicado e avaliado por inteiro, nada e transferido.
///                     E a forma de medir o TRABALHO do predicado isolado.
///    - Documents   -> LIMIT explicito (100 na Q3, 1000 na Q9), com ORDER BY
///                     deterministico para a Verify poder comparar checksums.
///    - Aggregate   -> poucas linhas por construcao (6 status, 12 categorias).
///
///  Isto NAO esvazia o teste de detoast, que e o achado central do eixo de
///  complexidade: em L2/L3 o jsonb esta out-of-line, e para avaliar
///  `doc->>'channel'` na Q10 o PostgreSQL precisa remontar e descomprimir o
///  documento INTEIRO. O `count(*)` mantem a transferencia fora da medicao e
///  deixa o custo de detoast puro. A Q9 e o contraponto: 1000 documentos
///  materializados com projecao de 3 campos, onde o PG detoasta tudo e o Mongo
///  projeta do documento contiguo.
/// =============================================================================
public static class Queries
{
    public const string DocsTable = "docs";
    public const string DocsCollection = "docs";

    public static readonly QuerySpec[] All =
    [
        // ---------------------------------------------------------------------
        new QuerySpec
        {
            Id = "Q1",
            Description = "Lookup pontual por id",
            Shape = QueryShape.Documents,
            Sql = "SELECT doc FROM docs WHERE doc->>'_id' = $1",
            SqlArgs = a => [a.Id],
            Mongo = a => new MongoFind(new BsonDocument("_id", a.Id)),
            ExpectPg = "docs_id_uk",
            ExpectMongo = "_id_",
            Why = "O indice unico por expressao sobre doc->>'_id' e o equivalente " +
                  "exato do indice _id do Mongo. Um documento devolvido: e a " +
                  "medida de latencia mais limpa da bancada, e tambem onde o " +
                  "overhead de cliente mais pesa em relacao ao tempo de engine."
        },

        // ---------------------------------------------------------------------
        new QuerySpec
        {
            Id = "Q2",
            Description = "Igualdade em escalar aninhado (indexado)",
            Shape = QueryShape.Count,
            Sql = "SELECT count(*) FROM docs WHERE doc->'customer'->'address'->>'city' = $1",
            SqlArgs = a => [a.City],
            Mongo = a => new MongoCount(new BsonDocument("customer.address.city", a.City)),
            ExpectPg = "docs_city",
            ExpectMongo = "customer.address.city_1",
            Why = "O caminho customer.address.city existe nos TRES niveis: em L2/L3 " +
                  "o customer ganha addresses[], mas address (singular) e " +
                  "preservado, senao a Q2 mudaria de caminho entre niveis. " +
                  "Indexado dos dois lados, o valor esta DENTRO do indice: o " +
                  "filtro nao detoasta. E o contraponto indexado da Q10."
        },

        // ---------------------------------------------------------------------
        new QuerySpec
        {
            Id = "Q3",
            Description = "Composto + range + sort + limit (pagina de resultados)",
            Shape = QueryShape.Documents,
            Sql = $"""
                   SELECT doc FROM docs
                    WHERE doc->>'status' = $1
                      AND doc->>'created_at' >= $2
                      AND doc->>'created_at' <  $3
                    ORDER BY doc->>'created_at' DESC, doc->>'_id' DESC
                    LIMIT {Settings.Q3Limit}
                   """,
            SqlArgs = a => [a.Status, a.CreatedFrom, a.CreatedTo],
            Mongo = a => new MongoFind(
                Filter: new BsonDocument
                {
                    { "status", a.Status },
                    { "created_at", new BsonDocument { { "$gte", a.CreatedFrom }, { "$lt", a.CreatedTo } } }
                },
                Sort: new BsonDocument { { "created_at", -1 }, { "_id", -1 } },
                Limit: Settings.Q3Limit),
            ExpectPg = "docs_status_created",
            ExpectMongo = "status_1_created_at_1",
            Why = "created_at e string ISO-8601 UTC de comprimento fixo nos dois " +
                  "lados, e nesse formato a ordem lexicografica E a cronologica: " +
                  "o BETWEEN do PG e o $gte/$lt do Mongo sao semanticamente " +
                  "identicos, sem dar ao Mongo um indice de tipo nativo que o " +
                  "jsonb nao tem. O desempate por _id torna o ORDER BY total, " +
                  "para a Verify poder comparar checksums entre as engines."
        },

        // ---------------------------------------------------------------------
        new QuerySpec
        {
            Id = "Q4",
            Description = "Containment em array de strings (multikey)",
            Shape = QueryShape.Count,
            Sql = "SELECT count(*) FROM docs WHERE doc->'tags' @> $1::jsonb",
            // o operador @> de jsonb espera um ARRAY como argumento
            SqlArgs = a => [$"[\"{a.Tag}\"]"],
            Mongo = a => new MongoCount(new BsonDocument("tags", a.Tag)),
            ExpectPg = "docs_tags_gin",
            ExpectMongo = "tags_1",
            Why = "tags e array plano de strings, entao o GIN jsonb_path_ops cria " +
                  "UMA entrada por elemento: a mesma cardinalidade do multikey do " +
                  "Mongo (~12 entradas por documento em L3). Sao 3-5 tags do " +
                  "vocabulario QUENTE em todos os niveis -- e isso que mantem a " +
                  "seletividade da Q4 constante ao longo do eixo de complexidade."
        },

        // ---------------------------------------------------------------------
        new QuerySpec
        {
            Id = "Q5",
            Description = "Igualdade em array de subdocumentos (multikey)",
            Shape = QueryShape.Count,
            Sql = "SELECT count(*) FROM docs WHERE doc_skus(doc) @> ARRAY[$1]",
            SqlArgs = a => [a.Sku],
            Mongo = a => new MongoCount(new BsonDocument("items.sku", a.Sku)),
            ExpectPg = "docs_skus_gin",
            ExpectMongo = "items.sku_1",
            Why = "doc_skus(doc) existe para IGUALAR CARDINALIDADE, nao por " +
                  "conveniencia: um GIN jsonb_path_ops sobre doc->'items' criaria " +
                  "uma entrada por valor-folha, e items[] em L3 tem ~1.760 folhas " +
                  "por documento -- 880 milhoes de entradas em 500k, contra ~30 do " +
                  "{\"items.sku\":1} do Mongo. Essa assimetria de ~58x seria criada " +
                  "pela escolha de indice, nao pelas engines. Com a funcao " +
                  "IMMUTABLE o indice guarda o array ja computado e a funcao nao " +
                  "e reavaliada no filtro."
        },

        // ---------------------------------------------------------------------
        new QuerySpec
        {
            Id = "Q6",
            Description = "Existencia de campo opcional (sem indice nos dois lados)",
            Shape = QueryShape.Count,
            Sql = "SELECT count(*) FROM docs WHERE doc ? 'coupon'",
            SqlArgs = _ => [],
            Mongo = _ => new MongoCount(
                new BsonDocument("coupon", new BsonDocument("$exists", true))),
            ExpectPg = "",
            ExpectMongo = "",
            Why = "Sem indice nos dois lados no cenario primario: um GIN jsonb_ops " +
                  "sobre o documento inteiro indexa muito mais que um indice " +
                  "esparso {coupon:1}, e a comparacao direta seria desleal. A " +
                  "variante indexada so existe em L1 -- as 2.531 folhas por " +
                  "documento de L3 dariam ~1,27 bilhao de entradas em 500k. " +
                  "~30% dos documentos tem coupon, nos tres niveis."
        },

        // ---------------------------------------------------------------------
        new QuerySpec
        {
            Id = "Q7",
            Description = "Agregacao: group by + count + sum",
            Shape = QueryShape.Aggregate,
            Sql = """
                  SELECT doc->>'status'                  AS status,
                         count(*)                        AS n,
                         sum((doc->>'total_cents')::bigint) AS total
                    FROM docs
                   GROUP BY 1
                   ORDER BY 1
                  """,
            SqlArgs = _ => [],
            Mongo = _ => new MongoAggregate(
            [
                new BsonDocument("$group", new BsonDocument
                {
                    { "_id", "$status" },
                    { "n", new BsonDocument("$sum", 1) },
                    { "total", new BsonDocument("$sum", "$total_cents") }
                }),
                new BsonDocument("$sort", new BsonDocument("_id", 1))
            ]),
            ExpectPg = "",
            ExpectMongo = "",
            Why = "6 grupos, entao nenhum dos dois derrama para disco e a medicao e " +
                  "do custo de varrer e agregar, nao de spilling. total_cents e " +
                  "INTEIRO nos dois lados, evitando a assimetria entre o double do " +
                  "BSON e o numeric do jsonb numa soma de 500k valores."
        },

        // ---------------------------------------------------------------------
        new QuerySpec
        {
            Id = "Q8",
            Description = "Desnormalizacao de array + agregacao",
            Shape = QueryShape.Aggregate,
            Sql = """
                  SELECT e->>'category'              AS category,
                         count(*)                    AS n,
                         sum((e->>'qty')::bigint)    AS qty
                    FROM docs, jsonb_array_elements(doc->'items') AS e
                   GROUP BY 1
                   ORDER BY 1
                  """,
            SqlArgs = _ => [],
            Mongo = _ => new MongoAggregate(
            [
                new BsonDocument("$unwind", "$items"),
                new BsonDocument("$group", new BsonDocument
                {
                    { "_id", "$items.category" },
                    { "n", new BsonDocument("$sum", 1) },
                    { "qty", new BsonDocument("$sum", "$items.qty") }
                }),
                new BsonDocument("$sort", new BsonDocument("_id", 1))
            ]),
            ExpectPg = "",
            ExpectMongo = "",
            Why = "Agrupa por items[].category (12 valores) e NAO por sku, de " +
                  "proposito. Por sku, L3 com 500k daria ~2,5 milhoes de grupos: as " +
                  "duas engines derramariam para disco e a consulta mediria " +
                  "spilling, levando minutos por execucao. Com 12 grupos a " +
                  "medicao e do custo de DESNORMALIZAR o array, que e o que a Q8 " +
                  "existe para medir -- e esse custo cresce com o nivel por " +
                  "construcao (6, 25 e 30 itens por documento)."
        },

        // ---------------------------------------------------------------------
        new QuerySpec
        {
            Id = "Q9",
            Description = "Projecao de subconjunto de campos (custo de detoast)",
            Shape = QueryShape.Documents,
            Sql = $"""
                   SELECT doc->>'_id'                        AS id,
                          doc->'customer'->>'name'           AS customer_name,
                          doc->>'status'                     AS status,
                          doc->>'total_cents'                AS total_cents
                     FROM docs
                    ORDER BY doc->>'_id'
                    LIMIT {Settings.Q9Limit}
                   """,
            SqlArgs = _ => [],
            Mongo = _ => new MongoFind(
                Filter: [],
                Projection: new BsonDocument
                {
                    { "_id", 1 }, { "customer.name", 1 },
                    { "status", 1 }, { "total_cents", 1 }
                },
                Sort: new BsonDocument("_id", 1),
                Limit: Settings.Q9Limit),
            ExpectPg = "docs_id_uk",
            ExpectMongo = "_id_",
            Why = "UMA DAS FIGURAS CENTRAIS do eixo de complexidade. Os dois lados " +
                  "percorrem o indice de id e materializam os mesmos 1000 " +
                  "documentos, projetando 4 campos. Mas no PostgreSQL extrair " +
                  "QUALQUER campo de um jsonb out-of-line forca remontar e " +
                  "descomprimir o documento inteiro -- nao existe acesso por " +
                  "caminho em jsonb vindo do TOAST. O Mongo tambem descomprime o " +
                  "bloco, mas o documento esta contiguo. O contraste Q9 x nivel " +
                  "mede exatamente essa diferenca arquitetural. ORDER BY pelo id " +
                  "torna o conjunto deterministico, para a Verify comparar."
        },

        // ---------------------------------------------------------------------
        new QuerySpec
        {
            Id = "Q10",
            Description = "Varredura completa com predicado nao indexado",
            Shape = QueryShape.Count,
            Sql = "SELECT count(*) FROM docs WHERE doc->>'channel' = $1",
            SqlArgs = a => [a.Channel],
            Mongo = a => new MongoCount(new BsonDocument("channel", a.Channel)),
            ExpectPg = "",
            ExpectMongo = "COLLSCAN",
            Why = "A OUTRA figura central. Sem indice, o PostgreSQL detoasta 500k " +
                  "documentos para avaliar doc->>'channel' -- em L3 sao ~33 GB " +
                  "descomprimidos atravessando a engine. O count(*) mantem a " +
                  "transferencia fora da medicao, deixando o custo de detoast " +
                  "puro. Os blocos lidos da tabela TOAST aparecem nos numeros de " +
                  "BUFFERS do EXPLAIN, entao a atribuicao e direta e nao " +
                  "especulativa."
        }
    ];

    public static QuerySpec ById(string id) =>
        All.FirstOrDefault(q => q.Id == id)
        ?? throw new ArgumentException($"consulta desconhecida: {id}", nameof(id));

    /// Conferencia de completude do catalogo: as 10 consultas, cada uma com par
    /// nos dois lados. Chamado pelo teste e pelo runner.
    public static string? CatalogWarning()
    {
        if (All.Length != 10)
            return $"o catalogo tem {All.Length} consultas, esperado 10";

        var dups = All.GroupBy(q => q.Id).Where(g => g.Count() > 1).Select(g => g.Key).ToArray();
        if (dups.Length > 0)
            return $"ids repetidos no catalogo: {string.Join(", ", dups)}";

        foreach (var q in All)
        {
            if (string.IsNullOrWhiteSpace(q.Sql)) return $"{q.Id} sem SQL";
            if (string.IsNullOrWhiteSpace(q.Why)) return $"{q.Id} sem justificativa";
        }
        return null;
    }
}
