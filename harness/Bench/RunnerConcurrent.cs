namespace Bench;

/// Grupo G5: carga com N clientes simultaneos.
///
/// O desenho segue o do G4: base nova, carga de setup sem instrumentacao, e uma
/// janela medida por workload, com contadores zerados e fotografados em volta dela.
/// O que muda e que a janela e de TEMPO FIXO com N clientes, e que a metrica
/// principal passa a ser a vazao (operacoes completadas por segundo).
public static partial class Runner
{
    /// Um adaptador POR CLIENTE: a conexao do Npgsql nao e thread-safe, e dividir uma
    /// conexao entre threads serializaria tudo e mediria a fila do cliente.
    private static List<IEngineAdapter> OpenClients(Engine engine, int n, int? batchDocs)
    {
        var list = new List<IEngineAdapter>(n);
        try
        {
            for (int i = 0; i < n; i++)
            {
                var a = Open(engine);
                list.Add(a);
                if (batchDocs is int b) a.PrepareInsert(b);
            }
            return list;
        }
        catch
        {
            foreach (var a in list) a.Dispose();
            throw;
        }
    }

    /// Mede UMA janela: zera, fotografa, roda os clientes, fotografa de novo, e
    /// valida o que da para validar sem confiar no proprio numero.
    private static ConcurrencyWindow Measure(
        Engine engine, IEngineAdapter db, CounterScope scope, string workload, int clients,
        Func<int, long, bool> op, int docsPerOp,
        Dictionary<string, ConcurrencyWindow> windows,
        Dictionary<string, CgroupSnapshot> windowCgroups,
        Dictionary<string, CounterSnapshot> counters,
        Dictionary<string, Stats> timings,
        List<string> warnings)
    {
        db.ResetCounters();
        var a0 = db.TakeCounters(scope);
        var c0 = Cgroups.Take();

        var win = ConcurrentLoad.RunWindow(workload, clients,
            TimeSpan.FromSeconds(Settings.ConcurrencySeconds(workload)), op, docsPerOp);

        var a1 = db.TakeCounters(scope);
        var c1 = Cgroups.Take();
        var cg = c1.Since(c0);

        // A contagem do servidor tem de bater com o que os clientes completaram. E a
        // prova de que o Nivel A mede esta janela, e nao outra coisa.
        var delta = a1.Since(a0).WithDurabilityCapped();
        long folga = CounterSnapshot.BackgroundOpsAllowance(engine, win.Seconds);
        //
        // Numa janela SUJA (falha ou nenhuma operacao) a conferencia nao se aplica: ela
        // acusaria "cronometro de WAL desligado" por causa de duas esperas de uma
        // operacao que falhou no meio, e esconderia a causa real (o erro do cliente).
        if (win.IsClean)
        {
            string? consistencia = delta.ConsistencyWarning(win.Completed, folga);
            if (consistencia is not null) warnings.Add($"{workload}: {consistencia}");
            else delta = delta.WithEmittedOps(win.Completed);
        }

        if (win.Completed == 0)
            warnings.Add($"{workload}: nenhuma operacao completou na janela de " +
                         $"{Settings.ConcurrencySeconds(workload)} s");

        if (win.Failed > 0)
            warnings.Add($"{workload}: {win.Failed} cliente(s) falharam; primeiro erro: {win.FirstError}");

        if (win.Mismatches > 0)
            warnings.Add($"{workload}: {win.Mismatches} resultado(s) sob concorrencia diferem do " +
                         "sequencial para os mesmos parametros: problema de correcao");

        // INSTRUMENTO, nao resultado: se o cliente satura os proprios nucleos, o que
        // se mediu foi o harness. Nao muda a fronteira da medicao (so os SGBDs).
        if (win.HarnessCpuFraction > Settings.HarnessSaturationThreshold)
            warnings.Add($"{workload}: o cliente usou {win.HarnessCpuFraction:P0} da propria CPU; " +
                         "a vazao pode ser a do harness, nao a do banco");

        // O estrangulamento NAO vira aviso aqui: com N clientes o teto de 4 CPUs do banco
        // e justamente o recurso disputado, e e o que limita a vazao. Fica como metrica
        // por janela (throttle_fraction) e o relatorio mostra.

        windows[workload] = win;
        windowCgroups[workload] = cg;
        counters[workload] = delta;
        timings[workload] = win.ClientLatency;
        return win;
    }

    private static long ConcurrentReads(
        CellSpec spec, IEngineAdapter db,
        Dictionary<string, ConcurrencyWindow> windows,
        Dictionary<string, CgroupSnapshot> windowCgroups,
        Dictionary<string, CounterSnapshot> counters,
        Dictionary<string, Stats> timings,
        List<string> warnings)
    {
        long total = 0;
        var clients = OpenClients(spec.Engine, spec.Clients, null);

        try
        {
            foreach (string wid in Settings.ConcurrencyReadWorkloads)
            {
                var q = Queries.ById(wid);
                var tuples = QueryParams.Sample(spec.Level, spec.Scale, Settings.ConcurrencyQueryTuples);

                // A VERDADE: o resultado de cada tupla, obtido sequencialmente. Cada
                // operacao concorrente tem de devolver exatamente isto. Serve tambem de
                // aquecimento do cache para essas tuplas.
                var esperado = new QueryOutcome[tuples.Length];
                for (int t = 0; t < tuples.Length; t++) esperado[t] = db.RunQuery(q, tuples[t]);

                bool Op(int c, long i)
                {
                    int t = ConcurrentLoad.PickTuple(c, i, tuples.Length);
                    var o = clients[c].RunQuery(q, tuples[t]);
                    return o.Count == esperado[t].Count && o.Checksum == esperado[t].Checksum;
                }

                // aquecimento da propria janela (conexoes, JIT, plano): descartado
                ConcurrentLoad.RunWindow(wid + "-aquecimento", spec.Clients,
                    TimeSpan.FromSeconds(Settings.ConcurrencyWarmSeconds), Op);

                total += Measure(spec.Engine, db, CounterScope.Query, wid, spec.Clients, Op, 1,
                    windows, windowCgroups, counters, timings, warnings).Completed;
            }
        }
        finally
        {
            foreach (var a in clients) a.Dispose();
        }

        return total;
    }

    private static (long Ops, long Docs) ConcurrentWrites(
        CellSpec spec, IEngineAdapter db, DocGen gen, ComplexitySpec cspec,
        Dictionary<string, ConcurrencyWindow> windows,
        Dictionary<string, CgroupSnapshot> windowCgroups,
        Dictionary<string, CounterSnapshot> counters,
        Dictionary<string, Stats> timings,
        List<string> warnings)
    {
        // Lote da etapa de concorrencia: limitado por bytes em voo (ver Settings), igual para as duas engines.
        int batchDocs = Settings.ConcurrencyBatchDocs(cspec);

        // Corpos gerados UMA vez, fora de qualquer janela, com indices acima da base:
        // so o _id muda por operacao. Ver DocIds.
        var corpos = new string[Settings.ConcurrencyBodies];
        for (int b = 0; b < corpos.Length; b++) corpos[b] = gen.Generate(spec.Scale + b);
        int idPos = DocIds.FindIdPos(corpos[0]);

        long ops = 0, docs = 0;
        var clients = OpenClients(spec.Engine, spec.Clients, batchDocs);
        var listas = Enumerable.Range(0, spec.Clients).Select(_ => new List<string>(batchDocs)).ToArray();

        // A epoca separa os _id de cada janela (aquecimento e medida), para que uma
        // janela nunca colida com a anterior.
        Func<int, long, bool> Unitario(int epoca) => (c, i) =>
        {
            string doc = DocIds.Patch(corpos[(int)((c * 131L + i) % corpos.Length)],
                idPos, DocIds.ForOp(c, epoca, i));
            clients[c].InsertOne(doc);
            return true;
        };

        Func<int, long, bool> Lote(int epoca) => (c, i) =>
        {
            var lista = listas[c];
            lista.Clear();
            for (int j = 0; j < batchDocs; j++)
            {
                long n = i * batchDocs + j;
                lista.Add(DocIds.Patch(corpos[(int)((c * 131L + n) % corpos.Length)],
                    idPos, DocIds.ForOp(c, epoca, n)));
            }
            clients[c].InsertBatch(lista);
            return true;
        };

        try
        {
            var aq1 = ConcurrentLoad.RunWindow("W1-aquecimento", spec.Clients,
                TimeSpan.FromSeconds(Settings.ConcurrencyWarmSeconds), Unitario(0));
            docs += aq1.Completed;

            var w1 = Measure(spec.Engine, db, CounterScope.Insert, "W1", spec.Clients, Unitario(1), 1,
                windows, windowCgroups, counters, timings, warnings);
            ops += w1.Completed;
            docs += w1.Completed;

            var aq2 = ConcurrentLoad.RunWindow("W2-aquecimento", spec.Clients,
                TimeSpan.FromSeconds(Settings.ConcurrencyWarmSeconds), Lote(2));
            docs += aq2.Completed * batchDocs;

            var w2 = Measure(spec.Engine, db, CounterScope.Insert, "W2", spec.Clients, Lote(3), batchDocs,
                windows, windowCgroups, counters, timings, warnings);
            ops += w2.Completed;
            docs += w2.Completed * batchDocs;
        }
        finally
        {
            foreach (var a in clients) a.Dispose();
        }

        return (ops, docs);
    }
}
