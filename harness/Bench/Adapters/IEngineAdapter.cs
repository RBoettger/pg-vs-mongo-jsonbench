namespace Bench;

/// Resultado de UMA execucao de consulta, na forma em que as duas engines podem
/// ser comparadas.
public readonly record struct QueryOutcome(long Count, string? Checksum);

/// Escopo dos contadores do Nivel A.
///
/// O pg_stat_statements registra TODO statement, inclusive os do proprio harness:
/// o `pg_stat_statements_reset()` que precede a fase medida aparece como uma
/// entrada, e as funcoes bench_* de medicao tambem. Sem filtrar, o tempo de
/// engine da celula incluiria a propria instrumentacao.
///
/// No MongoDB o serverStatus().opLatencies separa reads/writes/commands, entao o
/// escopo so escolhe qual bloco ler.
public enum CounterScope
{
    /// Somente os INSERT na tabela/colecao de documentos.
    Insert,
    /// Leituras: exclui instrumentacao, manutencao e controle de transacao.
    Query,
    /// Tudo, para o apendice.
    All
}

/// Contrato comum das duas engines.
///
/// Existe para garantir que o CAMINHO DE CODIGO DO CLIENTE seja o mesmo nas duas:
/// mesmo tamanho de lote, mesma granularidade de commit, mesmo harness de
/// cronometragem, mesmo contrato de consumo de resultado. Se cada engine tivesse
/// seu proprio laco de medicao, qualquer diferenca de implementacao entraria no
/// numero como se fosse diferenca de engine.
public interface IEngineAdapter : IDisposable
{
    Engine Engine { get; }

    /// Versao e build do servidor, para os metadados da rodada.
    string ServerVersion { get; }

    void Connect();

    // ---- esquema -------------------------------------------------------------

    /// Chaves dos indices, na ordem de criacao. As mesmas cinco nas duas engines.
    static readonly string[] IndexKeys = ["id", "status_created", "city", "tags", "skus"];

    /// Derruba e recria a tabela/colecao, SEM indices alem do de id quando a
    /// engine o cria sozinha.
    void CreateSchema();

    /// Cria UM indice e devolve quantos segundos levou. Um a um, para que o
    /// tempo de construcao possa ser comparado indice por indice.
    double CreateIndex(string key);

    /// Numero de entradas de cada indice. Se o GIN de SKUs e o multikey
    /// {"items.sku":1} divergirem por mais de alguns por cento, os dois lados
    /// indexaram coisas diferentes e a comparacao de consulta nao vale.
    IReadOnlyDictionary<string, long> IndexEntryCounts();

    // ---- cargas --------------------------------------------------------------

    /// Aloca statements, parametros e buffers UMA vez. Chamado fora da janela
    /// cronometrada: zero alocacao por lote mantem o GC fora da medicao.
    void PrepareInsert(int batchDocs);

    /// W1: um documento por round trip, com durabilidade por documento.
    void InsertOne(string json);

    /// W2: UM comando de rede carregando o lote inteiro, UM commit.
    /// O lote tem de ter exatamente batchDocs documentos, ou PrepareInsert e
    /// chamado de novo -- o lote final parcial e o unico caso.
    void InsertBatch(IReadOnlyList<string> batch);

    /// W3: caminho nativo de carga em massa de cada fornecedor. As mecanicas NAO
    /// sao equivalentes (COPY binario vs mongoimport), e por isso W3 e uma
    /// categoria separada e rotulada. Os dois leem o MESMO arquivo JSONL.
    void BulkLoad(string jsonlPath);

    long CountDocs();

    // ---- medicao -------------------------------------------------------------

    /// Zera os contadores. Chamado depois da carga de setup e antes da fase
    /// medida -- senao o delta da celula incluiria o setup, que roda sem
    /// instrumentacao por decisao de desenho.
    void ResetCounters();

    CounterSnapshot TakeCounters(CounterScope scope);

    /// Descarrega o pendente: CHECKPOINT no PG, fsync no Mongo. OBRIGATORIO
    /// antes de qualquer leitura de tamanho -- sem isso parte dos dados ainda
    /// esta em memoria e a comparacao de espaco em disco e ruido.
    void Flush();

    SizeSnapshot Sizes();

    /// Regime de armazenamento efetivo. null no MongoDB, onde o documento e
    /// sempre contiguo dentro do bloco comprimido do WiredTiger.
    ToastRegime? Toast();

    // ---- consultas -----------------------------------------------------------

    /// Executa a consulta e CONSOME o resultado conforme o contrato: as duas
    /// engines fazem o parse completo e extraem os mesmos campos, para que a
    /// materializacao no cliente nao seja uma assimetria.
    QueryOutcome RunQuery(QuerySpec q, QueryArgs args);

    /// Plano de execucao instrumentado, em JSON. Passagem SEPARADA, nunca
    /// intercalada com a cronometragem: instrumentar distorce o tempo.
    string Explain(QuerySpec q, QueryArgs args);

    /// Planos das execucoes REAIS feitas por `run` (um JSON por execucao), pelo mesmo
    /// caminho de codigo da medicao: auto_explain no PostgreSQL (o statement preparado
    /// pode usar plano generico, que um EXPLAIN avulso nao mostraria) e o profiler no
    /// MongoDB (mostra o plano vindo do cache de planos). So na passagem de planos.
    IReadOnlyList<string> CapturePlans(Action run);

    /// So nas medicoes de controle: confirma a escrita com ou sem esperar o disco.
    void SetDurable(bool duravel);

    /// Controles do Nivel B: varreduras que nao abrem o documento. Vazio se nao houver.
    IReadOnlyDictionary<string, string> ControlPlans();

    // ---- auditoria -----------------------------------------------------------

    /// Configuracao efetiva, em JSON. E este artefato que sustenta a afirmacao
    /// de que as duas configuracoes sao equivalentes -- sem ele, paridade e
    /// afirmacao, nao prova.
    string CaptureEffectiveConfig();
}
