namespace Bench;

/// NIVEL A -- tempo interno de execucao, a metrica primaria.
///
/// Snapshot dos contadores que vivem DENTRO do processo do servidor. O delta em
/// volta da fase medida e o resultado; como o container e recriado por celula, os
/// contadores nascem zerados e nao ha residuo de execucao anterior.
///
/// DECOMPOSICAO SIMETRICA -- a correcao central do desenho de medicao.
///
/// A versao original do plano dizia que o tempo de engine por lote no PostgreSQL
/// era `INSERT` + `COMMIT` do pg_stat_statements. Isso esta ERRADO, e o erro
/// favorecia o PostgreSQL: num COMMIT explicito o ProcessUtility apenas marca o
/// estado da transacao como TBLOCK_END, e o CommitTransaction() -> XLogFlush() --
/// o fsync -- roda em finish_xact_command(), DEPOIS que o hook do
/// pg_stat_statements parou o cronometro. O custo de durabilidade do PG nao
/// aparece em NENHUMA entrada do pg_stat_statements: e tempo morto entre
/// statements. No MongoDB a espera de journal do j:true ocorre DENTRO do comando
/// de insert e ja esta em opLatencies.writes.
///
/// Entao cada lado e decomposto em trabalho + espera de durabilidade, de
/// contadores nativos, e os dois sao reportados junto da soma:
///
///                     | PostgreSQL 18                  | MongoDB 8
///   ------------------|--------------------------------|---------------------------
///   WorkMicros        | pg_stat_statements exec_time   | Total - Durability
///   DurabilityMicros  | pg_stat_io object='wal'        | wiredTiger.log sync
///   TotalMicros       | Work + Durability              | opLatencies.latency
///
/// O lado do Mongo tem conferencia cruzada embutida: se a espera de journal for
/// maior que a latencia total, a leitura dos contadores esta errada e isso aparece
/// antes de virar resultado (ver ConsistencyWarning).
///
/// Tudo em MICROSSEGUNDOS, a unidade do opLatencies do MongoDB. O
/// pg_stat_statements reporta em milissegundos como `double precision`, ou seja
/// com resolucao de sub-microssegundo; a conversao nao perde precisao.
public sealed record CounterSnapshot
{
    public required Engine Engine { get; init; }

    /// Trabalho de engine: execucao do comando sem a espera de durabilidade.
    public double WorkMicros { get; init; }

    /// Planejamento. So o PostgreSQL tem; no Mongo o cache de plano nao expõe
    /// tempo acumulado de planejamento de forma comparavel, entao fica em zero e
    /// isso vai declarado no relatorio em vez de somado a esmo.
    public double PlanMicros { get; init; }

    /// Espera de fsync do WAL / de sync do journal.
    public double DurabilityMicros { get; init; }

    /// Operacoes contadas pelo proprio servidor. CONFERENCIA OBRIGATORIA: tem de
    /// bater com o numero de operacoes que o harness emitiu. Se nao bater, a
    /// medicao do Nivel A esta errada e nada mais importa.
    public long Ops { get; init; }

    /// fsyncs de WAL / syncs de journal.
    public long DurabilityOps { get; init; }

    /// Bytes e registros de WAL / de journal.
    public long LogBytes { get; init; }
    public long LogRecords { get; init; }

    /// Blocos lidos do disco vs servidos do cache. No PG vem do
    /// pg_stat_statements (shared_blks_read/_hit); no Mongo, do cache do
    /// WiredTiger (paginas lidas vs requisicoes).
    public long BlocksRead { get; init; }
    public long BlocksHit { get; init; }

    /// Contadores especificos de cada engine, para o apendice e o diagnostico.
    /// Nao entram em nenhuma comparacao direta.
    public Dictionary<string, double> Extra { get; init; } = [];

    public double TotalMicros => WorkMicros + DurabilityMicros;

    /// Micros por operacao, a forma em que a metrica e reportada.
    public double WorkPerOp => Ops > 0 ? WorkMicros / Ops : 0;
    public double DurabilityPerOp => Ops > 0 ? DurabilityMicros / Ops : 0;
    public double TotalPerOp => Ops > 0 ? TotalMicros / Ops : 0;

    /// Delta entre dois snapshots. O snapshot inicial e tomado depois do
    /// `Reset()` que segue a carga de setup -- senao o delta da celula incluiria
    /// a carga de setup, que roda sem instrumentacao por decisao de desenho.
    public CounterSnapshot Since(CounterSnapshot start)
    {
        if (start.Engine != Engine)
            throw new InvalidOperationException(
                $"delta entre engines diferentes: {start.Engine} e {Engine}");

        var extra = new Dictionary<string, double>(Extra.Count);
        foreach (var (k, v) in Extra)
            extra[k] = v - start.Extra.GetValueOrDefault(k);

        return new CounterSnapshot
        {
            Engine = Engine,
            WorkMicros = WorkMicros - start.WorkMicros,
            PlanMicros = PlanMicros - start.PlanMicros,
            DurabilityMicros = DurabilityMicros - start.DurabilityMicros,
            Ops = Ops - start.Ops,
            DurabilityOps = DurabilityOps - start.DurabilityOps,
            LogBytes = LogBytes - start.LogBytes,
            LogRecords = LogRecords - start.LogRecords,
            BlocksRead = BlocksRead - start.BlocksRead,
            BlocksHit = BlocksHit - start.BlocksHit,
            Extra = extra
        };
    }

    /// Folga de operacoes ALHEIAS esperada numa janela de medicao. O MongoDB faz
    /// leituras internas por conta propria (medido em repouso: ~0,4/s) e o
    /// opLatencies.reads as conta junto com as nossas; o PostgreSQL nao tem esse
    /// problema (o pg_stat_statements so ve statements de backends de cliente).
    /// Proporcional a duracao: uma consulta de 3 s repetida 30 vezes e uma janela de
    /// 90 s, e uma folga fixa a reprovaria sem que nada estivesse errado.
    public static long BackgroundOpsAllowance(Engine engine, double windowSeconds) =>
        engine == Engine.Mongo
            ? (long)Math.Ceiling(windowSeconds * Settings.MongoBackgroundReadsPerSecond) + 1
            : 0;

    /// Troca o denominador do "por operacao" pelo numero de operacoes que o harness
    /// EMITIU, guardando a contagem bruta do servidor em Extra["server_ops_raw"].
    ///
    /// Por que importa: as leituras internas do MongoDB entram no Ops do servidor,
    /// e diluem a media. Q8 em 100k: (30 x 285 ms + 4 x 0,23 ms) / 34 = 251 ms em vez
    /// de 285 ms, -12% -- e o viés cresce com a duracao da janela (em 500k a janela da
    /// Q8 passa de 40 s, ~17 operacoes alheias, e a media cairia ~1/3). O numerador quase nao
    /// muda (as alheias custam centenas de us); so o denominador estava errado.
    ///
    /// So deve ser chamado DEPOIS de a conferencia de contagem passar: se a contagem
    /// do servidor diverge de verdade, o numero bruto e o que a conferencia acusa.
    public CounterSnapshot WithEmittedOps(long emitted)
    {
        var extra = new Dictionary<string, double>(Extra) { ["server_ops_raw"] = Ops };
        return this with { Ops = emitted, Extra = extra };
    }

    /// Limita a durabilidade ao total, para que o trabalho derivado nunca fique
    /// negativo. Aplicado DEPOIS do delta -- o min de dois acumulados nao e o min
    /// dos deltas -- e so faz algo quando o trabalho derivado deu negativo.
    ///
    /// Existe por causa do MongoDB: o contador de sync do WiredTiger e GLOBAL entre
    /// as threads (inclui o flusher de journal em segundo plano e as trocas de
    /// arquivo de journal), entao ele superestima a espera atribuivel as nossas
    /// escritas -- e por uma margem que NAO e estavel. Medido em duas execucoes da
    /// MESMA celula: sync/latencia de 57% e depois 116% em L1; 103% e depois 208%
    /// em L3. O TOTAL (opLatencies) e exato; a divisao nao e mensuravel com os
    /// contadores nativos, e o relatorio NAO a apresenta para o Mongo. No
    /// PostgreSQL a atribuicao e exata (pg_stat_io separa por tipo de backend) e
    /// este metodo nao faz nada.
    ///
    /// Aqui so se impede o trabalho derivado de ficar negativo, e o quanto foi
    /// cortado fica em Extra["durability_capped_us"], para diagnostico. Nao ha
    /// aviso por tamanho de corte: como o excesso varia de 3% a 108% entre
    /// repeticoes da mesma celula, nenhum limiar separaria "normal" de "anormal".
    public CounterSnapshot WithDurabilityCapped()
    {
        if (WorkMicros >= 0) return this;

        var extra = new Dictionary<string, double>(Extra)
        {
            ["durability_capped_us"] = -WorkMicros
        };

        return this with
        {
            WorkMicros = 0,
            DurabilityMicros = DurabilityMicros + WorkMicros,   // = o total
            Extra = extra
        };
    }

    /// Soma de deltas. Existe porque no G4 o acumulador do servidor e zerado a cada
    /// consulta (o delta de cada uma e tomado entre um reset e o seguinte), entao o
    /// total da celula so existe como soma dos deltas por consulta.
    public static CounterSnapshot Sum(IEnumerable<CounterSnapshot> parts)
    {
        Engine? engine = null;
        double work = 0, plan = 0, dur = 0;
        long ops = 0, durOps = 0, logBytes = 0, logRecs = 0, blkRead = 0, blkHit = 0;
        var extra = new Dictionary<string, double>();

        foreach (var p in parts)
        {
            engine ??= p.Engine;
            if (p.Engine != engine)
                throw new InvalidOperationException(
                    $"soma entre engines diferentes: {engine} e {p.Engine}");

            work += p.WorkMicros; plan += p.PlanMicros; dur += p.DurabilityMicros;
            ops += p.Ops; durOps += p.DurabilityOps;
            logBytes += p.LogBytes; logRecs += p.LogRecords;
            blkRead += p.BlocksRead; blkHit += p.BlocksHit;
            foreach (var (k, v) in p.Extra)
                extra[k] = extra.GetValueOrDefault(k) + v;
        }

        if (engine is null)
            throw new InvalidOperationException("soma de zero snapshots");

        return new CounterSnapshot
        {
            Engine = engine.Value,
            WorkMicros = work, PlanMicros = plan, DurabilityMicros = dur,
            Ops = ops, DurabilityOps = durOps,
            LogBytes = logBytes, LogRecords = logRecs,
            BlocksRead = blkRead, BlocksHit = blkHit,
            Extra = extra
        };
    }

    /// Problemas que invalidam a leitura, em texto, ou null se esta consistente.
    ///
    /// No MongoDB o WorkMicros e derivado (Total - Durability), entao um valor
    /// negativo significa que a espera de journal medida excede a latencia total
    /// do comando -- impossivel, e portanto erro de leitura ou de atribuicao.
    /// Acontece de verdade se o WiredTiger sincronizar o journal por conta do
    /// flush periodico de 100 ms em vez do j:true do nosso insert: nesse caso os
    /// dois contadores tem escopos diferentes e a decomposicao nao vale.
    /// opsAllowance: folga ABSOLUTA de operacoes, para quem tem instrumentacao que
    /// cai no mesmo bucket do que se mede. Hoje as duas engines contam exato (o
    /// serverStatus do Mongo cai em `commands`, nao em reads/writes), entao o Runner
    /// passa 0 e fica so a tolerancia minima de 1%.
    public string? ConsistencyWarning(long expectedOps, long opsAllowance = 0)
    {
        var problems = new List<string>();

        if (WorkMicros < 0)
            problems.Add(
                $"trabalho de engine negativo ({WorkMicros:N0} us): a espera de " +
                "durabilidade excede a latencia total, entao os dois contadores " +
                "nao tem o mesmo escopo");

        if (DurabilityMicros < 0)
            problems.Add($"espera de durabilidade negativa ({DurabilityMicros:N0} us)");


        // Contagem SEM tempo: o servidor registrou esperas de durabilidade mas o
        // cronometro de I/O esta desligado. Foi assim que o PG 18 apareceu na
        // primeira medicao real -- 13 fsyncs contados, 0.0 ms de tempo, porque o
        // track_wal_io_timing estava off. Sem este aviso a celula seguia como
        // valida, com "0.0 de durabilidade" -- que se le como "o PostgreSQL nao
        // paga fsync", o oposto da verdade, e favorece o PostgreSQL.
        if (DurabilityOps > 0 && DurabilityMicros == 0)
            problems.Add(
                $"o servidor contou {DurabilityOps:N0} esperas de durabilidade mas o " +
                "tempo somado e zero: o cronometro de I/O de WAL esta desligado " +
                "(PostgreSQL: track_wal_io_timing), e a decomposicao " +
                "trabalho + durabilidade nao vale");

        if (expectedOps > 0)
        {
            // Tolerancia de 1%: o pg_stat_statements normaliza por queryid e o
            // lote final parcial tem queryid proprio, entao a soma pode divergir
            // por arredondamento de agregacao -- mas nao por mais que isso.
            double ratio = Ops / (double)expectedOps;
            long slack = Math.Max(opsAllowance, (long)Math.Ceiling(expectedOps * 0.01));
            if (Math.Abs(Ops - expectedOps) > slack)
                problems.Add(
                    $"o servidor contou {Ops:N0} operacoes, o harness emitiu " +
                    $"{expectedOps:N0} ({ratio:P1}): a instrumentacao do Nivel A " +
                    "nao esta medindo a carga que foi executada");
        }

        return problems.Count == 0 ? null : string.Join("; ", problems);
    }

    public static CounterSnapshot Empty(Engine e) => new() { Engine = e };
}

/// Tamanho em disco, por objeto. Lido SEMPRE depois de descarregar o pendente
/// (CHECKPOINT no PG, fsync no Mongo) -- sem isso parte dos dados ainda esta em
/// memoria e a comparacao e ruido.
public sealed record SizeSnapshot
{
    public required Engine Engine { get; init; }

    /// Dados, sem indices. No PG e pg_table_size (inclui TOAST); no Mongo e o
    /// storageSize do collStats (ja comprimido).
    public long DataBytes { get; init; }

    /// Tamanho logico descomprimido. No Mongo e collStats.size; no PG e derivado
    /// da amostra de octet_length(doc::text) de bench_toast_stats().
    public long LogicalBytes { get; init; }

    public long IndexBytes { get; init; }
    public long TotalBytes { get; init; }

    /// Por indice, para conferir equivalencia um a um entre as engines.
    public Dictionary<string, long> PerIndex { get; init; } = [];

    /// Objetos especificos: TOAST no PG, por exemplo.
    public Dictionary<string, long> PerObject { get; init; } = [];

    /// Pegada REAL do volume (du -sb), preenchida pelo orquestrador. Inclui WAL,
    /// journal e tudo que pg_table_size e storageSize nao contam -- e o numero que
    /// responde "quanto disco isso custa de verdade".
    public long VolumeBytes { get; init; }

    public double BytesPerDoc(long docs) => docs > 0 ? TotalBytes / (double)docs : 0;

    public double CompressionRatio =>
        DataBytes > 0 && LogicalBytes > 0 ? LogicalBytes / (double)DataBytes : 0;
}

/// Regime de armazenamento efetivo de um nivel no PostgreSQL. Verificado, nao
/// presumido: se um nivel nao caiu no regime que ele existe para exercitar, os
/// tres niveis nao medem tres coisas diferentes e o eixo de complexidade perde o
/// sentido. Sem equivalente no MongoDB, onde o documento e sempre contiguo dentro
/// do bloco comprimido do WiredTiger.
public sealed record ToastRegime
{
    public long Docs { get; init; }
    public double StoredAvgBytes { get; init; }
    public double LogicalAvgBytes { get; init; }
    public double CompressionRatio { get; init; }
    public long ToastChunks { get; init; }
    public double ChunksPerDoc { get; init; }

    /// Chunks de TOAST por documento esperados em cada nivel.
    ///
    /// CALIBRADO POR MEDICAO (PostgreSQL 18, lz4, 10k e 100k documentos), nao por
    /// estimativa. O modelo anterior supunha que JSON comprime 3-5x, o que deixaria
    /// L1 inline (0 chunks); o servidor real mostrou outra coisa -- o lz4 comprime
    /// este JSON 1,32x em L1, 1,52x em L2 e 1,71x em L3, porque a razao cresce com o
    /// tamanho do documento (mais contexto repetido para achar). Medido:
    ///
    ///   nivel | logico | armazenado | razao | chunks/doc
    ///   (medido em 2026-12-11, documentos de 3 / 5 / 8 KB, 10k docs)
    ///   L1    |  3 535 |      2 669 | 1,32x |  2,00
    ///   L2    |  5 974 |      3 922 | 1,52x |  2,32
    ///   L3    |  9 532 |      5 564 | 1,71x |  3,01
    ///
    /// (chunk de TOAST = 1 996 B; chunks = ceil(armazenado / 1 996).)
    ///
    /// O requisito original e que o MENOR nivel tenha >= 2 KB justamente para ser
    /// atingido pelo limiar de TOAST. Entao L1 tem de estar FORA da linha (>= 1
    /// chunk): um L1 inline seria o defeito, nao o desenho. O eixo de complexidade
    /// e, portanto, a INTENSIDADE de TOAST (2 -> 2,3 -> 3 chunks), nao a presenca
    /// ou ausencia dele. A faixa e uma guarda de regressao: se sair dela, o gerador
    /// mudou ou a compressao nao e a que se pensa.
    public static (double MinChunks, double MaxChunks) Expected(Complexity level) => level switch
    {
        Complexity.L1 => (1.7, 2.15),
        Complexity.L2 => (2.17, 2.7),
        Complexity.L3 => (2.75, 3.4),
        _ => (0, 0)
    };

    /// Razao de compressao (logico / armazenado) esperada, medida como acima.
    public static (double Min, double Max) ExpectedRatio(Complexity level) => level switch
    {
        Complexity.L1 => (1.1, 1.45),
        Complexity.L2 => (1.4, 1.62),
        Complexity.L3 => (1.62, 2.0),
        _ => (1.0, 8.0)
    };

    public string? RegimeWarning(Complexity level)
    {
        var (lo, hi) = Expected(level);

        if (ChunksPerDoc < lo || ChunksPerDoc > hi)
            return $"{level} fora do regime calibrado: {ChunksPerDoc:N2} chunks de TOAST " +
                   $"por documento, esperado entre {lo:N1} e {hi:N1}. " +
                   (level == Complexity.L1 && ChunksPerDoc < lo
                       ? "L1 tem de estar FORA da linha (o requisito e que o menor nivel " +
                         "seja atingido pelo limiar de TOAST); se ficou inline, o " +
                         "documento encolheu ou a compressao mudou."
                       : "O gerador mudou ou a compressao nao e a que se pensa: conferir " +
                         "antes de aceitar qualquer medicao deste nivel, porque os tres " +
                         "niveis podem ter deixado de medir tres cargas de TOAST " +
                         "diferentes.");

        // A razao do lz4 CRESCE com o tamanho do documento (1,3x -> 2,1x -> 3,2x).
        // Fora da faixa do nivel, ou o conteudo nao e o que se pensa, ou a
        // compressao nao esta ativa.
        var (rLo, rHi) = ExpectedRatio(level);
        if (CompressionRatio > 0 && (CompressionRatio < rLo || CompressionRatio > rHi))
            return $"{level}: razao de compressao de {CompressionRatio:N2}x, fora da " +
                   $"faixa calibrada de {rLo:N1}-{rHi:N1}x. Conferir se " +
                   "default_toast_compression=lz4 esta em vigor.";

        return null;
    }
}

/// Conferencia cruzada Nivel A (servidor) x Nivel D (cliente).
///
/// O tempo medido DENTRO do servidor e o tempo medido no cliente descrevem a mesma
/// execucao, entao o cliente nunca e menor que o servidor, e -- para consultas de
/// resultado minusculo (Count e Aggregate) -- a diferenca e so driver, socket e
/// parse de uma linha: bem abaixo de alguns milissegundos.
///
/// Se o servidor diz 194 us e o cliente mediu 30 ms, o contador do servidor NAO
/// esta registrando a execucao. Foi o caso do $collStats.latencyStats do MongoDB nas
/// agregacoes (154 us contra 30 ms), e sem esta conferencia o resultado seria
/// publicado como "o Mongo e 2000x mais rapido numa varredura".
///
/// Nao se aplica a Documents: la o cliente paga materializar e fazer o parse de ate
/// 1 000 documentos, e uma diferenca grande e legitima.
public static class LevelCrossCheck
{
    /// Diferenca cliente - servidor acima da qual, numa consulta de resultado
    /// minusculo, ha algo errado. Folgada: o ruido legitimo e de centenas de us.
    public const double MaxPlausibleGapMicros = 2_000;

    public static string? Warning(QueryShape shape, double serverMicros, double clientMicros)
    {
        if (shape == QueryShape.Documents) return null;
        if (serverMicros <= 0 || clientMicros <= 0) return null;

        double gap = clientMicros - serverMicros;
        if (gap > MaxPlausibleGapMicros && serverMicros < 0.5 * clientMicros)
            return $"o servidor registrou {serverMicros:N0} us por execucao mas o cliente " +
                   $"mediu {clientMicros:N0} us, numa consulta de resultado minusculo: " +
                   "a diferenca (" + $"{gap:N0} us" + ") e grande demais para ser driver e rede. " +
                   "O contador de tempo do servidor provavelmente nao esta registrando a " +
                   "execucao desta consulta";

        return null;
    }
}
