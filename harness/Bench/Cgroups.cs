using System.Globalization;

namespace Bench;

/// NIVEL C -- consumo de recursos do container do SGBD.
///
/// Contadores de cgroup v2, que contabilizam SO o processo do SGBD: nada do
/// harness, nada do resto da maquina. Sao as metricas mais robustas da bancada,
/// porque CPU-segundos e bytes de I/O sao imunes ao throttling termico do
/// notebook -- se o relogio cai, o tempo de parede sobe mas o trabalho realizado
/// nao muda.
///
/// POR QUE O HARNESS LE ISTO, E NAO O ORQUESTRADOR.
/// Seria mais simples o run-all.sh tirar o snapshot antes e depois de chamar o
/// harness. Mas isso englobaria a CARGA DE SETUP, que roda sem instrumentacao por
/// decisao de desenho e move N documentos. O delta precisa cercar exatamente a
/// fase medida, e so quem esta dentro dela sabe quando ela comeca e termina.
///
/// Por isso o container do harness recebe /sys/fs/cgroup montado somente-leitura
/// e a variavel BENCH_DB_CGROUP com o caminho do escopo do container do SGBD, que
/// o orquestrador descobre com `docker inspect`.
///
/// Se o caminho nao existir, o snapshot vem com Available=false e o runner
/// registra isso em vez de falhar: o Nivel C e valioso mas nao e necessario para
/// a correcao do Nivel A.
public sealed record CgroupSnapshot
{
    public bool Available { get; init; }
    public string? Unavailable { get; init; }

    /// CPU consumida pelo container, em microssegundos.
    public long CpuUsageUsec { get; init; }
    public long CpuUserUsec { get; init; }
    public long CpuSystemUsec { get; init; }

    /// THROTTLING DO CGROUP -- nao confundir com throttling termico.
    /// Com `cpus: 4.0` o cgroup limita a cota de CPU, e um container que bate no
    /// teto fica parado. Esse tempo parado apareceria como latencia e seria lido
    /// como lentidao da engine. Capturar deixa o artefato visivel: se uma engine
    /// e estrangulada mais que a outra, o numero nao e comparavel.
    public long CpuNrPeriods { get; init; }
    public long CpuNrThrottled { get; init; }
    public long CpuThrottledUsec { get; init; }

    /// Bytes efetivamente lidos e escritos no dispositivo, somando todos os
    /// discos. E a fonte da amplificacao de escrita: bytes escritos / bytes de dados.
    public long IoReadBytes { get; init; }
    public long IoWriteBytes { get; init; }
    public long IoReadOps { get; init; }
    public long IoWriteOps { get; init; }

    public long MemoryCurrent { get; init; }
    public long MemoryPeak { get; init; }

    /// Falta de pagina maior = leitura de disco por paginacao. Num container com
    /// limite de memoria, valor alto significa que a engine esta sendo apertada.
    public long MemMajorFaults { get; init; }

    public CgroupSnapshot Since(CgroupSnapshot start)
    {
        if (!Available || !start.Available)
            return new CgroupSnapshot
            {
                Available = false,
                Unavailable = Unavailable ?? start.Unavailable ?? "snapshot indisponivel"
            };

        return new CgroupSnapshot
        {
            Available = true,
            CpuUsageUsec = CpuUsageUsec - start.CpuUsageUsec,
            CpuUserUsec = CpuUserUsec - start.CpuUserUsec,
            CpuSystemUsec = CpuSystemUsec - start.CpuSystemUsec,
            CpuNrPeriods = CpuNrPeriods - start.CpuNrPeriods,
            CpuNrThrottled = CpuNrThrottled - start.CpuNrThrottled,
            CpuThrottledUsec = CpuThrottledUsec - start.CpuThrottledUsec,
            IoReadBytes = IoReadBytes - start.IoReadBytes,
            IoWriteBytes = IoWriteBytes - start.IoWriteBytes,
            IoReadOps = IoReadOps - start.IoReadOps,
            IoWriteOps = IoWriteOps - start.IoWriteOps,
            // memory.peak e marca d'agua do processo, nao acumulador: o delta nao
            // faz sentido. Fica o valor absoluto do fim da fase.
            MemoryCurrent = MemoryCurrent,
            MemoryPeak = MemoryPeak,
            MemMajorFaults = MemMajorFaults - start.MemMajorFaults
        };
    }

    /// CPU-segundos por mil documentos: a metrica de eficiencia computacional,
    /// independente de hardware.
    public double CpuSecondsPerThousand(long docs) =>
        docs > 0 ? CpuUsageUsec / 1e6 / (docs / 1000.0) : 0;

    /// Bytes escritos por documento.
    public double WriteBytesPerDoc(long docs) => docs > 0 ? IoWriteBytes / (double)docs : 0;

    /// Amplificacao de escrita: quanto o disco escreveu para cada byte de dado.
    public double WriteAmplification(long dataBytes) =>
        dataBytes > 0 ? IoWriteBytes / (double)dataBytes : 0;

    /// Fracao dos periodos de cota em que o container ficou estrangulado. Acima de
    /// uns poucos por cento, o numero de tempo da celula nao e confiavel.
    public double ThrottleFraction =>
        CpuNrPeriods > 0 ? CpuNrThrottled / (double)CpuNrPeriods : 0;

    public string? ThrottleWarning() =>
        Available && ThrottleFraction > 0.02
            ? $"o container do SGBD foi estrangulado pelo cgroup em " +
              $"{ThrottleFraction:P1} dos periodos de cota ({CpuThrottledUsec / 1e6:N1} s " +
              "parado): parte da latencia medida e limite de CPU, nao a engine"
            : null;
}

public static class Cgroups
{
    /// A raiz dos cgroups. O compose roda o harness com `cgroup: host`, entao o
    /// /sys/fs/cgroup DENTRO do container e a hierarquia do host, onde o container
    /// do banco aparece como docker/<id>.
    private static string Root =>
        Environment.GetEnvironmentVariable("BENCH_CGROUP_ROOT") is { Length: > 0 } r
            ? r : "/sys/fs/cgroup";

    /// Caminho do escopo do cgroup do container do SGBD, DESCOBERTO a partir do id
    /// do container. Vazio desliga o Nivel C.
    ///
    /// POR QUE DESCOBRIR EM VEZ DE CALCULAR. O orquestrador nao tem como montar o
    /// caminho: no Docker Desktop com WSL2 os containers rodam no namespace da
    /// distro `docker-desktop`, e o /sys/fs/cgroup da distro do usuario (systemd:
    /// init.scope, system.slice, user.slice) NAO os contem -- nem por bind mount,
    /// porque a fonte do bind e mapeada para a distro do usuario. Rodar o harness
    /// com `cgroup: host` resolve: ele enxerga a hierarquia do host, e so falta
    /// achar o diretorio nela.
    ///
    /// E o layout varia com o driver de cgroup: `docker/&lt;id&gt;` com cgroupfs,
    /// `system.slice/docker-&lt;id&gt;.scope` com systemd. Procurar pelo id cobre os
    /// dois sem precisar detectar o driver.
    public static string? ScopePath
    {
        get
        {
            // override explicito, para quem ja sabe o caminho
            if (Environment.GetEnvironmentVariable("BENCH_DB_CGROUP") is { Length: > 0 } direct)
                return direct;

            string? id = Environment.GetEnvironmentVariable("BENCH_DB_CONTAINER_ID");
            if (id is not { Length: >= 12 } || !Directory.Exists(Root)) return null;

            // cacheia: a busca roda uma vez por processo, nao por snapshot
            return _found ??= FindScope(Root, id);
        }
    }

    private static string? _found;

    internal static string? FindScope(string root, string id)
    {
        // os caminhos conhecidos primeiro, que e o caso comum
        foreach (string candidate in new[]
        {
            Path.Combine(root, "docker", id),
            Path.Combine(root, "system.slice", $"docker-{id}.scope"),
            Path.Combine(root, "kubepods", id)
        })
            if (File.Exists(Path.Combine(candidate, "cpu.stat"))) return candidate;

        // busca rasa: profundidade 4 cobre os layouts que existem, e uma busca
        // profunda num /sys/fs/cgroup grande custaria mais que o snapshot
        try
        {
            foreach (string dir in Directory.EnumerateDirectories(root, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                MaxRecursionDepth = 4,
                IgnoreInaccessible = true
            }))
            {
                string name = Path.GetFileName(dir);
                if (name.Contains(id, StringComparison.Ordinal) &&
                    File.Exists(Path.Combine(dir, "cpu.stat")))
                    return dir;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[cgroup] busca falhou em {root}: {ex.Message}");
        }

        return null;
    }

    public static CgroupSnapshot Take()
    {
        string? root = ScopePath;

        if (root is null)
            return new CgroupSnapshot
            {
                Unavailable = Environment.GetEnvironmentVariable("BENCH_DB_CONTAINER_ID") is { Length: > 0 }
                    ? $"cgroup do container nao encontrado em {Root}: Nivel C desligado. " +
                      "Conferir se o compose monta /sys/fs/cgroup no servico bench."
                    : "BENCH_DB_CONTAINER_ID nao definida: Nivel C desligado"
            };

        if (!Directory.Exists(root))
            return new CgroupSnapshot
            {
                Unavailable = $"caminho de cgroup inexistente: {root}"
            };

        try
        {
            var cpu = ReadKeyed(Path.Combine(root, "cpu.stat"));
            var mem = ReadKeyed(Path.Combine(root, "memory.stat"));
            var io = ReadIoStat(Path.Combine(root, "io.stat"));

            return new CgroupSnapshot
            {
                Available = true,
                CpuUsageUsec = cpu.GetValueOrDefault("usage_usec"),
                CpuUserUsec = cpu.GetValueOrDefault("user_usec"),
                CpuSystemUsec = cpu.GetValueOrDefault("system_usec"),
                CpuNrPeriods = cpu.GetValueOrDefault("nr_periods"),
                CpuNrThrottled = cpu.GetValueOrDefault("nr_throttled"),
                CpuThrottledUsec = cpu.GetValueOrDefault("throttled_usec"),
                IoReadBytes = io.GetValueOrDefault("rbytes"),
                IoWriteBytes = io.GetValueOrDefault("wbytes"),
                IoReadOps = io.GetValueOrDefault("rios"),
                IoWriteOps = io.GetValueOrDefault("wios"),
                MemoryCurrent = ReadScalar(Path.Combine(root, "memory.current")),
                MemoryPeak = ReadScalar(Path.Combine(root, "memory.peak")),
                MemMajorFaults = mem.GetValueOrDefault("pgmajfault")
            };
        }
        catch (Exception ex)
        {
            return new CgroupSnapshot { Unavailable = $"erro lendo cgroup: {ex.Message}" };
        }
    }

    /// Arquivos "chave valor" por linha: cpu.stat, memory.stat.
    private static Dictionary<string, long> ReadKeyed(string path)
    {
        var d = new Dictionary<string, long>(StringComparer.Ordinal);
        if (!File.Exists(path)) return d;

        foreach (string line in File.ReadLines(path))
        {
            int sp = line.IndexOf(' ');
            if (sp <= 0) continue;
            if (long.TryParse(line.AsSpan(sp + 1), NumberStyles.Integer,
                              CultureInfo.InvariantCulture, out long v))
                d[line[..sp]] = v;
        }
        return d;
    }

    /// io.stat: uma linha por dispositivo, com pares chave=valor.
    ///   "254:0 rbytes=1234 wbytes=5678 rios=12 wios=34 dbytes=0 dios=0"
    /// Soma todos os dispositivos: o volume pode estar em mais de um, e o que
    /// interessa e o total de I/O do container.
    private static Dictionary<string, long> ReadIoStat(string path)
    {
        var total = new Dictionary<string, long>(StringComparer.Ordinal);
        if (!File.Exists(path)) return total;

        foreach (string line in File.ReadLines(path))
        {
            foreach (string field in line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = field.IndexOf('=');
                if (eq <= 0) continue;
                if (long.TryParse(field.AsSpan(eq + 1), NumberStyles.Integer,
                                  CultureInfo.InvariantCulture, out long v))
                {
                    string k = field[..eq];
                    total[k] = total.GetValueOrDefault(k) + v;
                }
            }
        }
        return total;
    }

    private static long ReadScalar(string path)
    {
        if (!File.Exists(path)) return 0;
        string s = File.ReadAllText(path).Trim();
        // memory.max e afins podem conter "max"
        return long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out long v)
            ? v : 0;
    }
}
