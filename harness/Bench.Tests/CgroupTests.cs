using Xunit;
using Bench;

namespace Bench.Tests;

/// A descoberta do cgroup do container do SGBD, contra arvores de diretorio
/// falsas com os layouts que existem de verdade.
///
/// Existe porque o Nivel C inteiro saiu "nao medido" na primeira rodada real: o
/// diretorio do container nao era achado e nada avisava. A descoberta era a parte
/// frágil, e nao tinha um teste.
public sealed class CgroupTests : IDisposable
{
    private const string Id = "afd971e66a7e0f7ce95e87af54c61dd2d837defce01880e535ecc266dbe4c09c";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cgtest-" + Guid.NewGuid().ToString("N"));

    public CgroupTests() => Directory.CreateDirectory(_root);

    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    /// Compara caminhos normalizados: o teste monta "docker/<id>" com "/" e o
    /// codigo devolve com o separador da plataforma. No Linux, onde a bancada roda,
    /// sao iguais; no Windows, onde os testes tambem rodam, nao -- e o que se quer
    /// comparar e QUAL diretorio, nao como o separador foi escrito.
    private static void AssertMesmoCaminho(string esperado, string? obtido)
    {
        Assert.NotNull(obtido);
        Assert.Equal(Path.GetFullPath(esperado), Path.GetFullPath(obtido));
    }

    private string Cria(string relativo, bool comCpuStat = true)
    {
        string dir = Path.Combine(_root, relativo);
        Directory.CreateDirectory(dir);
        if (comCpuStat) File.WriteAllText(Path.Combine(dir, "cpu.stat"), "usage_usec 1\n");
        return dir;
    }

    /// O layout medido no Docker Desktop com cgroup: host (cgroupfs).
    [Fact]
    public void AchaDockerBarraId() =>
        AssertMesmoCaminho(Cria("docker/" + Id), Cgroups.FindScope(_root, Id));

    /// O layout do driver systemd.
    [Fact]
    public void AchaSystemSliceDockerScope() =>
        AssertMesmoCaminho(Cria($"system.slice/docker-{Id}.scope"), Cgroups.FindScope(_root, Id));

    /// Fora dos caminhos conhecidos, a busca rasa pelo id.
    [Fact]
    public void AchaEmCaminhoDesconhecidoPelaBuscaRasa() =>
        AssertMesmoCaminho(Cria($"outro/aninhado/ctr-{Id}.scope"), Cgroups.FindScope(_root, Id));

    /// Um diretorio com o nome certo mas sem cpu.stat nao e um cgroup de verdade.
    [Fact]
    public void DiretorioSemCpuStatNaoConta()
    {
        Cria("docker/" + Id, comCpuStat: false);
        Assert.Null(Cgroups.FindScope(_root, Id));
    }

    /// Outro container nao pode ser confundido com o do banco.
    [Fact]
    public void NaoPegaOCgroupDeOutroContainer()
    {
        Cria("docker/" + new string('b', 64));
        Assert.Null(Cgroups.FindScope(_root, Id));
    }

    [Fact]
    public void RaizSemNadaDevolveNull() => Assert.Null(Cgroups.FindScope(_root, Id));

    /// O que a primeira rodada real encontrou: so a hierarquia do systemd da distro
    /// do usuario, sem nenhum container. Tem de dar null (e o Runner avisa).
    [Fact]
    public void HierarquiaSoDoSystemdNaoTemOContainer()
    {
        Cria("init.scope");
        Cria("system.slice");
        Cria("user.slice");
        Assert.Null(Cgroups.FindScope(_root, Id));
    }
}
