namespace Bench;

public enum Engine { Postgres, Mongo }

/// Niveis de complexidade do documento. Cada um foi dimensionado para cair num
/// regime de armazenamento diferente do PostgreSQL. Ver docs/metodologia.md.
public enum Complexity { L1, L2, L3 }

/// Grupos de carga de trabalho. Cada grupo recebe uma base recriada do zero
/// (docker compose down -v), conforme o protocolo de recriacao.
public enum WorkloadGroup
{
    /// W1: insert unitario (latencia), contra base pre-carregada com N documentos.
    G1_InsertSingle,
    /// W2: insert em lote (throughput) com todos os indices ja criados.
    G2a_BatchIndexesFirst,
    /// W2: insert em lote com apenas o indice de id, depois construcao dos demais.
    G2b_BatchIndexesAfter,
    /// W3: carga nativa em massa (COPY binario vs mongoimport).
    G3_BulkNative,
    /// Q1..Q10 contra base pre-carregada com N documentos e todos os indices.
    G4_Reads,
    /// G5: Q1, Q4 e Q10 com N clientes SIMULTANEOS. Janela de tempo fixo por consulta.
    G5_ConcurrentReads,
    /// G5: insert unitario (W1) e em lote (W2) com N clientes simultaneos.
    G5_ConcurrentWrites
}

/// Perfil de durabilidade. O projeto roda em Durable; Relaxed existe como extensao.
public enum DurabilityProfile
{
    /// PG synchronous_commit=on + Mongo writeConcern {w:1, j:true}.
    Durable,
    /// PG synchronous_commit=off + Mongo writeConcern {w:1, j:false}.
    Relaxed
}

/// Parametros estruturais de um nivel de complexidade.
/// Intervalos sao inclusivos. Um intervalo (0,0) significa campo ausente no nivel.
///
/// INVARIANTE DE SELETIVIDADE: os campos que as consultas filtram tem distribuicao
/// IDENTICA nos tres niveis. O volume extra de L2/L3 vem de campos e vocabularios
/// DISJUNTOS, que nenhuma consulta toca. Sem isso, uma tag qualquer casaria com ~25%
/// dos documentos em L1 e ~75% em L3, e a Q4 mediria coisas diferentes em cada nivel
/// — destruindo a comparabilidade ao longo do eixo de complexidade.
public sealed record ComplexitySpec
{
    public required Complexity Level { get; init; }

    /// Piso de bytes POR DOCUMENTO (nao media). O gerador dimensiona `notes` para que
    /// todo documento cruze este valor. O limiar de TOAST do PostgreSQL sao 2032
    /// bytes, entao o piso do L1 precisa folga acima disso.
    public required int MinBytes { get; init; }

    /// Documentos por lote em W2. Escolhido por orcamento de BYTES, nao de contagem:
    /// um lote precisa ficar abaixo do maxMessageSizeBytes de 48 MB do MongoDB, ou o
    /// driver divide o lote em silencio e a paridade de "um comando de rede" morre.
    public required int BatchDocs { get; init; }

    /// Teto ANALITICO de bytes por documento, derivado do gerador e nao medido.
    ///
    /// O gerador sorteia um alvo em [MinBytes, MinBytes * (1 + SizeJitter)] e para
    /// de encher quando cruza esse alvo, o que faz o documento passar um pouco do
    /// teto -- nas medicoes, ~2,5%. Os 10% de folga cobrem isso com margem.
    ///
    /// Serve ao limite de mensagem do MongoDB: o pior caso de um lote e
    /// BatchDocs x MaxBytes, e se esse produto passar do maxMessageSizeBytes o
    /// driver divide o lote em silencio e a paridade de "um comando de rede por
    /// lote" morre sem aviso. Um teto medido numa amostra de 500 documentos nao
    /// serviria: a cauda de 500k documentos vai mais longe que a de 500.
    public int MaxBytes => (int)(MinBytes * (1 + SizeJitter) * 1.10);

    /// Enchimento: itens com SKU do espaco FRIO, que nenhuma consulta filtra.
    public required (int Min, int Max) PadItems { get; init; }
    /// Enchimento: tags do vocabulario FRIO, que nenhuma consulta filtra.
    public required (int Min, int Max) PadTags { get; init; }

    public required (int Min, int Max) MetadataKeys { get; init; }
    public required int NotesBytes { get; init; }

    /// Variacao de tamanho acima do piso, como fracao: 0,20 significa documentos
    /// entre MinBytes e MinBytes*1,20. Existe porque um piso rigido sem variacao
    /// produz documentos de tamanho praticamente constante (desvio de 1 byte em L1,
    /// medido), o que nao ocorre em dado real e tornaria o empacotamento de pagina
    /// do PostgreSQL artificialmente uniforme. Os dois SGBDs recebem os mesmos
    /// documentos de todo modo, entao variacao adiciona realismo sem custo de justica.
    public required double SizeJitter { get; init; }

    public required (int Min, int Max) ItemTags { get; init; }
    public required (int Min, int Max) ItemDiscounts { get; init; }
    public required (int Min, int Max) ItemAttributes { get; init; }
    public required (int Min, int Max) ItemVariants { get; init; }
    public required (int Min, int Max) VariantPriceHistory { get; init; }

    public required (int Min, int Max) HistoryEvents { get; init; }
    public required (int Min, int Max) AuditEntries { get; init; }
    public required (int Min, int Max) AuditChanges { get; init; }
    public required (int Min, int Max) CustomerAddresses { get; init; }
    public required (int Min, int Max) CustomerContacts { get; init; }
    public required (int Min, int Max) TrackingEvents { get; init; }

    /// `history[].payload{}` com objeto `trace{}` aninhado dentro (so L3).
    public required bool HistoryPayload { get; init; }
    /// `customer.billing_address{}` e `customer.preferences{}` aninhado.
    public required bool RichCustomer { get; init; }
    /// `items[].warehouse.location{}`.
    public required bool ItemWarehouse { get; init; }
    /// Algumas chaves de `metadata` recebem objeto aninhado em vez de escalar.
    public required bool NestedMetadata { get; init; }

    /// Total de itens no documento, para documentacao e conferencia.
    public (int Min, int Max) TotalItems =>
        (Settings.HotItems.Min + PadItems.Min, Settings.HotItems.Max + PadItems.Max);

    /// Total de tags no documento, para documentacao e conferencia.
    public (int Min, int Max) TotalTags =>
        (Settings.HotTags.Min + PadTags.Min, Settings.HotTags.Max + PadTags.Max);

    public static readonly ComplexitySpec L1 = new()
    {
        Level = Complexity.L1,
        MinBytes = 3_000,
        BatchDocs = 50,               // como no artigo: 50 docs, um commit por lote
        PadItems = (0, 0),            // total 4-8 itens
        PadTags = (0, 0),             // total 3-5 tags
        MetadataKeys = (34, 46),
        NotesBytes = 400,
        SizeJitter = 0.20,
        ItemTags = (1, 2),
        ItemDiscounts = (0, 0),
        ItemAttributes = (0, 0),
        ItemVariants = (0, 0),
        VariantPriceHistory = (0, 0),
        HistoryEvents = (0, 0),
        AuditEntries = (0, 0),
        AuditChanges = (0, 0),
        CustomerAddresses = (0, 0),
        CustomerContacts = (0, 0),
        TrackingEvents = (0, 0),
        HistoryPayload = false,
        RichCustomer = false,
        ItemWarehouse = false,
        NestedMetadata = false,
    };

    public static readonly ComplexitySpec L2 = new()
    {
        Level = Complexity.L2,
        MinBytes = 5_000,
        BatchDocs = 50,
        PadItems = (0, 1),
        PadTags = (1, 2),
        MetadataKeys = (14, 20),
        NotesBytes = 600,
        SizeJitter = 0.20,
        ItemTags = (1, 3),
        ItemDiscounts = (1, 1),
        ItemAttributes = (2, 3),
        ItemVariants = (0, 0),
        VariantPriceHistory = (0, 0),
        HistoryEvents = (3, 5),
        AuditEntries = (0, 0),
        AuditChanges = (0, 0),
        CustomerAddresses = (1, 2),
        CustomerContacts = (2, 3),
        TrackingEvents = (2, 4),
        HistoryPayload = false,
        RichCustomer = true,
        ItemWarehouse = true,
        NestedMetadata = false,
    };

    public static readonly ComplexitySpec L3 = new()
    {
        Level = Complexity.L3,
        MinBytes = 8_000,
        BatchDocs = 50,
        PadItems = (0, 1),
        PadTags = (1, 3),
        MetadataKeys = (12, 16),
        NotesBytes = 600,
        SizeJitter = 0.20,
        ItemTags = (2, 3),
        ItemDiscounts = (1, 1),
        ItemAttributes = (2, 3),
        ItemVariants = (1, 1),
        VariantPriceHistory = (2, 2),
        HistoryEvents = (3, 4),
        AuditEntries = (1, 1),
        AuditChanges = (1, 2),
        CustomerAddresses = (2, 3),
        CustomerContacts = (2, 3),
        TrackingEvents = (2, 4),
        HistoryPayload = true,
        RichCustomer = true,
        ItemWarehouse = true,
        NestedMetadata = true,
    };

    public static ComplexitySpec For(Complexity c) => c switch
    {
        Complexity.L1 => L1,
        Complexity.L2 => L2,
        Complexity.L3 => L3,
        _ => throw new ArgumentOutOfRangeException(nameof(c))
    };

    public static readonly ComplexitySpec[] All = [L1, L2, L3];
}

public static class Settings
{
    /// Lote da carga de SETUP (sem instrumentacao), que prepara a base para G1, G4 e
    /// G5. Nao e medido, entao usa lote grande para ser rapido; o lote MEDIDO do G2a e
    /// ComplexitySpec.BatchDocs (50, como no artigo).
    public const int SetupBatchDocs = 1_000;

    // ---- Matriz do experimento ----------------------------------------------

    /// Escalas da matriz. O 1M foi RETIRADO por decisao do usuario (2026-12-10): o
    /// custo de execucao das celulas de 1M, principalmente as varreduras de L3, era
    /// proibitivo para varias passagens. A matriz e 3 niveis x 3 escalas.
    public static readonly int[] Scales = [10_000, 100_000, 500_000];

    /// Maior escala: a das tabelas e figuras que olham "o caso grande". Tudo que
    /// antes estava fixo em 1M no relatorio le daqui, para a escala maxima mudar num
    /// ponto so.
    public static int TopScale => Scales[^1];

    /// 10_000 -> "10k", 500_000 -> "500k", 1_000_000 -> "1M".
    public static string ScaleLabel(int scale) =>
        scale >= 1_000_000 && scale % 1_000_000 == 0 ? $"{scale / 1_000_000}M" : $"{scale / 1000}k";

    public static readonly Engine[] Engines = [Engine.Postgres, Engine.Mongo];

    public static readonly WorkloadGroup[] Groups =
    [
        WorkloadGroup.G1_InsertSingle,
        WorkloadGroup.G2a_BatchIndexesFirst,
        WorkloadGroup.G2b_BatchIndexesAfter,
        WorkloadGroup.G3_BulkNative,
        WorkloadGroup.G4_Reads
    ];

    // ---- Invariante de seletividade -----------------------------------------
    // Constantes nos TRES niveis. E o que mantem Q4 e Q5 comparaveis ao longo do
    // eixo de complexidade.

    /// Itens com SKU do espaco QUENTE, o unico que a Q5 filtra.
    public static readonly (int Min, int Max) HotItems = (4, 8);

    /// Tags do vocabulario QUENTE, o unico que a Q4 filtra.
    public static readonly (int Min, int Max) HotTags = (3, 5);

    /// Tamanho do espaco de SKU quente. Define a seletividade da Q5:
    /// ~6 itens quentes por documento / 2000 SKUs = ~0,3% dos documentos por SKU.
    public const int HotSkuSpace = 2_000;

    // ---- Geracao de dados ----------------------------------------------------

    /// Seed global. Documento N de um nivel e funcao de (Seed, Level, N) apenas,
    /// o que garante a propriedade de prefixo aninhado entre escalas e permite
    /// geracao resumivel e paralela.
    public const long Seed = 20_261_209L;

    /// Janela temporal do dataset. created_at e uniforme nesta janela, e o
    /// QueryParams amostra o range da Q3 DENTRO dela -- se as duas definicoes
    /// divergissem, a Q3 teria seletividade acidental em vez de desenhada.
    public static readonly DateTime DataEpoch = new(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// Duracao da janela, em dias. 730 = dois anos.
    public const int DataSpanDays = 730;

    /// Largura da janela da Q3, em dias. 30 de 730 = ~4,1% dos documentos, que
    /// combinado com o status da ~1,2% -- seletivo o bastante para o indice
    /// composto (status, created_at) ser escolhido, e largo o bastante para o
    /// ORDER BY ... LIMIT 100 ter de ordenar algo de verdade.
    public const int Q3WindowDays = 30;

    /// Documentos retornados pela Q3 (pagina de resultados) e pela Q9 (projecao).
    public const int Q3Limit = 100;

    /// Leituras que o MongoDB faz SOZINHO e que o opLatencies.reads conta: medido
    /// em repouso, ~6 por 15 s (0,4/s, ~230 us cada). Arredondado para cima. Usado
    /// so para dimensionar a folga da conferencia de contagem, proporcional a
    /// duracao da janela -- uma janela de 90 s tem ~36 leituras alheias.
    public const double MongoBackgroundReadsPerSecond = 0.5;
    public const int Q9Limit = 1_000;

    /// Conteudo restrito a ASCII: 1 caractere == 1 byte em UTF-8. Torna o piso de
    /// tamanho exato e elimina ambiguidade de codificacao entre as duas engines.
    public const bool AsciiOnly = true;

    // ---- Medicao -------------------------------------------------------------

    /// Repeticoes de aquecimento descartadas antes de cronometrar cada consulta.
    public const int QueryWarmupReps = 5;

    /// Repeticoes cronometradas por consulta.
    public const int QueryTimedReps = 30;

    /// Amostra fixa de inserts unitarios em W1. Com durabilidade por documento cada
    /// insert custa um fsync, entao nao da para inserir N documentos um a um.
    public const int SingleInsertSamples = 20_000;

    /// Teto de tempo para W1, para o caso de o fsync ser mais lento que o previsto.
    public const int SingleInsertTimeCapSeconds = 180;

    /// Consultas que recebem variante de cache frio (restart do container).
    public static readonly string[] ColdCacheQueries = ["Q1", "Q3", "Q4", "Q10"];

    /// Escalas em que a variante de cache frio e executada. Restart custa ~10 s, e
    /// rodar em todas as escalas e consultas seria mais tempo de restart que de medicao.
    public static readonly int[] ColdCacheScales = [500_000];

    /// Pausa entre celulas, para o notebook dissipar calor antes da proxima medicao.
    public const int CooldownSecondsBetweenCells = 20;

    // ---- Concorrencia (G5) ---------------------------------------------------
    // Com cliente unico, vazao de LEITURA e so o inverso da latencia. Com N clientes
    // simultaneos ela passa a ser uma medida de verdade, e o fsync por commit passa a
    // ser compartilhado (commit em grupo), o que testa a explicacao de que a vantagem
    // do Mongo nas escritas unitarias vem da durabilidade.

    /// Clientes simultaneos. O container do banco tem 4 CPUs e o do harness 2, entao
    /// 16 clientes disputam CPU: o estrangulamento e registrado por janela.
    public static readonly int[] ConcurrencyClients = [1, 4, 16];

    /// So L1 e L3: os extremos. Os tres niveis multiplicariam o tempo sem acrescentar
    /// um regime novo (L2 fica entre os dois).
    public static readonly Complexity[] ConcurrencyLevels = [Complexity.L1, Complexity.L3];

    /// Uma escala so. 100k cabe no cache em L1 e nao cabe em L3: os dois regimes.
    public const int ConcurrencyScale = 100_000;

    /// Q2 (igualdade indexada), Q4 (containment indexado) e Q10 (varredura): custo de
    /// servidor crescente. A Q1 (lookup por id) FICOU DE FORA de proposito: o servidor
    /// leva ~70-110 us e o cliente gasta ~0,5 ms de CPU por operacao, entao com 4
    /// clientes o harness satura a CPU e a vazao medida e a do harness, nao a do banco.
    public static readonly string[] ConcurrencyReadWorkloads = ["Q2", "Q4", "Q10"];

    /// Tuplas de parametros por consulta. Poucas, de proposito: cada uma e verificada
    /// sequencialmente ANTES da janela, e o resultado sob concorrencia tem de bater.
    public const int ConcurrencyQueryTuples = 8;

    /// Corpos de documento gerados fora da janela e reaproveitados com _id novo.
    /// Ver DocIds: gerar um documento de L3 na janela mediria o cliente, nao o banco.
    public const int ConcurrencyBodies = 512;

    /// Orcamento de BYTES por lote na etapa de concorrencia (~3,5 MB).
    ///
    /// MEDIDO, com os documentos maiores de um desenho anterior: com um lote de L3 de 200
    /// documentos de ~70 KB (~13 MB) e 16 clientes,
    /// o container do PostgreSQL foi MORTO pelo OOM killer do kernel (limite de 4 GB, o
    /// mesmo do Mongo). A memoria anonima pulou de 0,3 GB para 2,57 GB em 2 segundos: ~140
    /// MB transitorios por backend (parametros, parse para jsonb, compressao de TOAST), mais
    /// ~0,6 GB de shared_buffers em memoria compartilhada. O Mongo sobreviveu.
    ///
    /// Em vez de aumentar o limite de um dos bancos (quebraria a paridade 4 GB / 4 GB),
    /// limita-se a quantidade de bytes em voo, IGUAL para as duas engines. O W2 do grupo
    /// principal (cliente unico) continua com o lote de ComplexitySpec.BatchDocs.
    public const int ConcurrencyBatchBudgetBytes = 3_500_000;

    /// Documentos por lote do W2 concorrente: o menor entre o lote do nivel e o orcamento.
    /// Com o lote de 50 documentos dos tres niveis o orcamento nao corta nada (o maior lote,
    /// o de L3, tem ~0,5 MiB), entao a etapa de concorrencia usa o mesmo lote do grupo
    /// principal. O teto continua armado para o caso de os documentos voltarem a crescer.
    public static int ConcurrencyBatchDocs(ComplexitySpec spec) =>
        Math.Max(1, Math.Min(spec.BatchDocs, ConcurrencyBatchBudgetBytes / spec.MinBytes));


    public const int ConcurrencyWarmSeconds = 3;

    /// Acima disto o cliente pode ser o gargalo, e a vazao medida nao e a do banco.
    public const double HarnessSaturationThreshold = 0.80;

    /// Duracao da janela por workload. A varredura (Q10) leva segundos por execucao,
    /// entao precisa de mais tempo para completar um numero util de operacoes.
    public static int ConcurrencySeconds(string workload) => workload switch
    {
        "Q2" => 10,
        "Q4" => 10,
        "Q10" => 30,
        "W1" => 15,
        "W2" => 20,
        _ => throw new ArgumentException($"workload sem duracao definida: {workload}")
    };

    // ---- Perfis e paridade ---------------------------------------------------

    public const DurabilityProfile Durability = DurabilityProfile.Durable;

    // ---- Extensoes PREVISTAS, NAO IMPLEMENTADAS -------------------------------
    // ATENCAO: nenhuma das constantes abaixo e lida por codigo algum (verificado:
    // zero usos fora desta definicao). Sao nomes reservados para trabalho futuro, e
    // ligar uma delas NAO faz nada. Uma versao anterior destes comentarios e da
    // documentacao dizia "implementadas, desligadas por padrao"; estava errado.

    /// max_parallel_workers_per_gather > 0 no PG. Desligado por padrao porque o
    /// MongoDB nao tem paralelismo intra-consulta e o default 2 daria ao PG ate
    /// 3 processos num seq scan contra 1 do Mongo.
    public const bool EnableParallelQuery = false;

    /// WiredTiger com block_compressor=none, para isolar o efeito da compressao.
    public const bool EnableWtNoCompression = false;

    /// created_at como tipo nativo (BSON Date vs indice de expressao com cast),
    /// em vez de string ISO-8601 nos dois lados.
    public const bool EnableNativeDateVariant = false;

    /// Base recriada antes de CADA consulta, em vez de uma vez por bloco de leitura.
    /// Dobra o tempo de execucao; consulta nao muta estado, entao a base e
    /// bit-identica ao longo do bloco de todo modo.
    public const bool StrictRecreatePerQuery = false;

    /// Cargas de update ($set em campo aninhado, $push em array).
    public const bool EnableUpdateWorkloads = false;

    /// Variante indexada da Q6 (GIN jsonb_ops sobre doc vs indice esparso {coupon:1}).
    public const bool EnableQ6IndexedVariant = false;
}
