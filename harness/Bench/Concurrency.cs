using System.Diagnostics;
using System.Text.Json.Serialization;

namespace Bench;

/// Resultado de UMA janela de carga concorrente de UM workload.
///
/// A vazao e operacoes COMPLETADAS dividido pela duracao real da janela (do disparo
/// ate o ultimo cliente terminar). Os clientes param de INICIAR operacoes no prazo,
/// mas as em andamento terminam, e e por isso que se mede ate o ultimo termino:
/// numa varredura de segundos, cortar no prazo inflaria a vazao.
public sealed record ConcurrencyWindow
{
    public required string Workload { get; init; }
    public required int Clients { get; init; }
    public double Seconds { get; init; }
    public long Completed { get; init; }

    /// Operacoes que lancaram excecao. Um cliente que falha PARA: nao se mascara com
    /// retentativa, porque isso esconderia o erro dentro de um numero de vazao.
    public long Failed { get; init; }

    /// Operacoes cujo resultado difere do obtido sequencialmente para os mesmos
    /// parametros. Zero ou a celula tem um problema de correcao sob concorrencia.
    public long Mismatches { get; init; }

    /// Documentos por operacao (1 numa leitura ou insert unitario; o lote no W2).
    public int DocsPerOp { get; init; } = 1;

    /// Fracao da CPU do PROPRIO harness usada na janela, relativa aos nucleos que ele
    /// PODE usar: min(clientes, nucleos). Um cliente so nunca passa de 1 nucleo, e
    /// medir contra os 2 deixaria uma thread a 100% do seu nucleo marcando 50%.
    /// NAO e resultado: e um instrumento de validacao. Se o cliente satura, a vazao
    /// medida e a do cliente, nao a do banco.
    public double HarnessCpuFraction { get; init; }

    public string? FirstError { get; init; }

    /// Nivel D, por operacao. Instrumento, nao resultado.
    public Stats ClientLatency { get; init; }

    /// Janela sem falha e com operacoes completadas. Numa janela suja a contagem do
    /// servidor nao e comparavel: uma operacao que falhou pode ter executado so em parte.
    [JsonIgnore] public bool IsClean => Failed == 0 && Completed > 0;

    [JsonIgnore] public double OpsPerSecond => Seconds > 0 ? Completed / Seconds : 0;
    [JsonIgnore] public double DocsPerSecond => OpsPerSecond * DocsPerOp;
}

/// Executa N clientes simultaneos por uma duracao fixa. Nao conhece banco nenhum:
/// recebe a operacao como funcao, o que a deixa testavel sem servidor.
public static class ConcurrentLoad
{
    /// op(cliente, indiceDaOperacaoDoCliente) devolve true se o resultado confere
    /// com o esperado. Uma excecao conta como falha e encerra aquele cliente.
    public static ConcurrencyWindow RunWindow(
        string workload, int clients, TimeSpan duration,
        Func<int, long, bool> op, int docsPerOp = 1)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(clients, 1);
        ArgumentNullException.ThrowIfNull(op);

        long completed = 0, failed = 0, mismatches = 0;
        string? firstError = null;
        long deadline = long.MaxValue;
        var micros = new List<double>[clients];
        var threads = new Thread[clients];

        // +1: a thread chamadora. Todos os clientes partem juntos, e o prazo so e
        // calculado depois que a ultima thread esta pronta -- criar thread leva
        // milissegundos e nao pode entrar na janela.
        using var barrier = new Barrier(clients + 1);

        for (int c = 0; c < clients; c++)
        {
            int client = c;
            var mine = micros[c] = new List<double>(1024);

            threads[c] = new Thread(() =>
            {
                barrier.SignalAndWait();
                long i = 0;

                while (Stopwatch.GetTimestamp() < Volatile.Read(ref deadline))
                {
                    long t = Stopwatch.GetTimestamp();
                    try
                    {
                        bool ok = op(client, i++);
                        mine.Add(Stopwatch.GetElapsedTime(t).TotalMicroseconds);
                        Interlocked.Increment(ref completed);
                        if (!ok) Interlocked.Increment(ref mismatches);
                    }
                    catch (Exception ex)
                    {
                        Interlocked.Increment(ref failed);
                        Interlocked.CompareExchange(ref firstError,
                            $"{ex.GetType().Name}: {ex.Message}", null);
                        break;
                    }
                }
            })
            { IsBackground = true, Name = $"cliente-{c}" };

            threads[c].Start();
        }

        using var before = Process.GetCurrentProcess();
        double cpu0 = before.TotalProcessorTime.TotalSeconds;

        long t0 = Stopwatch.GetTimestamp();
        Volatile.Write(ref deadline, t0 + (long)(duration.TotalSeconds * Stopwatch.Frequency));
        barrier.SignalAndWait();

        foreach (var th in threads) th.Join();
        double seconds = Stopwatch.GetElapsedTime(t0).TotalSeconds;

        using var after = Process.GetCurrentProcess();
        double cpu = after.TotalProcessorTime.TotalSeconds - cpu0;

        var all = new List<double>(micros.Sum(m => m.Count));
        foreach (var m in micros) all.AddRange(m);

        return new ConcurrencyWindow
        {
            Workload = workload,
            Clients = clients,
            Seconds = seconds,
            Completed = completed,
            Failed = failed,
            Mismatches = mismatches,
            DocsPerOp = docsPerOp,
            // ProcessorCount respeita o limite de CPU do cgroup (cpus: 4.0 -> 4)
            HarnessCpuFraction = seconds > 0
                ? cpu / (seconds * Math.Min(clients, Environment.ProcessorCount)) : 0,
            FirstError = firstError,
            ClientLatency = all.Count > 0 ? Stats.From([.. all]) : Stats.Empty
        };
    }

    /// Qual tupla de parametros a operacao i do cliente c usa. Determinstica, e
    /// espalhada: com 16 clientes e 8 tuplas, dois clientes nao pedem a mesma tupla
    /// no mesmo instante a menos que o acaso queira -- senao a janela mediria a
    /// disputa por uma unica linha, e nao o banco.
    public static int PickTuple(int client, long op, int tuples) =>
        (int)((client * 7L + op) % tuples);
}

/// _id unico por operacao, sem regenerar o documento.
///
/// Gerar um documento de L3 custa ~5,5 ms no cliente. Com 16 clientes e 2 CPUs no
/// harness, a vazao medida seria a da GERACAO, nao a do banco. Entao os corpos sao
/// gerados uma vez, antes da janela, e so o _id de 24 caracteres e trocado por
/// operacao.
///
/// Efeito declarado: a compressao do PostgreSQL e por valor, entao nao muda; a do
/// WiredTiger e por bloco, e corpos repetidos poderiam comprimir um pouco melhor.
/// Com 512 corpos distintos rotacionados entre clientes, vizinhos num bloco quase
/// nunca sao iguais, e em L3 um documento ja passa de um bloco.
public static class DocIds
{
    public const int IdLength = 24;
    private const string Needle = "\"_id\":\"";

    /// Posicao do primeiro caractere do _id, procurada no documento em vez de
    /// presumida: se o gerador mudar o formato, falha aqui e alto.
    public static int FindIdPos(string json)
    {
        int p = json.IndexOf(Needle, StringComparison.Ordinal);
        if (p < 0)
            throw new InvalidOperationException("documento sem \"_id\":\" no formato esperado");

        int start = p + Needle.Length;
        if (start + IdLength >= json.Length || json[start + IdLength] != '"')
            throw new InvalidOperationException($"o _id nao tem {IdLength} caracteres");

        return start;
    }

    /// 24 caracteres: "zz" + cliente (2) + epoca (2) + operacao (18). O prefixo "zz"
    /// nao e hexadecimal, entao NUNCA colide com os _id do DocGen (16 + 8 digitos
    /// hex), e a epoca separa a janela de aquecimento da medida.
    public static string ForOp(int client, int epoch, long op)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(client);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(client, 0xFF);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(epoch, 0xFF);
        return $"zz{client:x2}{epoch:x2}{op:x18}";
    }

    public static string Patch(string json, int idPos, string id)
    {
        if (id.Length != IdLength)
            throw new ArgumentException($"o _id tem de ter {IdLength} caracteres", nameof(id));

        return string.Create(json.Length, (json, idPos, id), static (span, s) =>
        {
            s.json.AsSpan().CopyTo(span);
            s.id.AsSpan().CopyTo(span[s.idPos..]);
        });
    }
}
