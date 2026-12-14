using System.Text.Json;
using Xunit;
using Bench;

namespace Bench.Tests;

/// O nucleo da carga concorrente, sem banco: a operacao e uma funcao.
public class ConcurrentLoadTests
{
    [Fact]
    public void ContaExatamenteAsOperacoesDeTodosOsClientes()
    {
        long chamadas = 0;
        var w = ConcurrentLoad.RunWindow("T", 4, TimeSpan.FromMilliseconds(300), (c, i) =>
        {
            Interlocked.Increment(ref chamadas);
            Thread.Sleep(1);
            return true;
        });

        Assert.Equal(chamadas, w.Completed);
        Assert.True(w.Completed > 40, $"so {w.Completed} operacoes em 300 ms com 4 clientes");
        Assert.Equal(0, w.Failed);
        Assert.Equal(0, w.Mismatches);
    }

    [Fact]
    public void TodosOsClientesParticipam()
    {
        var vistos = new System.Collections.Concurrent.ConcurrentDictionary<int, long>();
        ConcurrentLoad.RunWindow("T", 8, TimeSpan.FromMilliseconds(250), (c, i) =>
        {
            vistos.AddOrUpdate(c, 1, (_, n) => n + 1);
            Thread.Sleep(1);
            return true;
        });

        Assert.Equal(Enumerable.Range(0, 8), vistos.Keys.OrderBy(x => x));
    }

    /// Cada cliente conta as proprias operacoes a partir de zero, sem saltos.
    [Fact]
    public void OIndiceDaOperacaoDeCadaClienteCrescePorUm()
    {
        var porCliente = new List<long>[3];
        for (int i = 0; i < 3; i++) porCliente[i] = [];

        ConcurrentLoad.RunWindow("T", 3, TimeSpan.FromMilliseconds(200), (c, i) =>
        {
            porCliente[c].Add(i);   // cada lista so e tocada pelo seu cliente
            Thread.Sleep(1);
            return true;
        });

        foreach (var lista in porCliente)
            Assert.Equal(Enumerable.Range(0, lista.Count).Select(x => (long)x), lista);
    }

    [Fact]
    public void RespeitaAProximidadeDaDuracao()
    {
        var w = ConcurrentLoad.RunWindow("T", 2, TimeSpan.FromMilliseconds(400), (c, i) =>
        {
            Thread.Sleep(5);
            return true;
        });

        Assert.InRange(w.Seconds, 0.38, 0.8);
    }

    /// A janela vai ate o ULTIMO termino: uma operacao longa iniciada antes do prazo
    /// termina depois dele, e a vazao tem de usar esse tempo, nao o prazo.
    [Fact]
    public void AJanelaVaiAteOUltimoTerminoEnaoSoAtePrazo()
    {
        var w = ConcurrentLoad.RunWindow("T", 1, TimeSpan.FromMilliseconds(100), (c, i) =>
        {
            Thread.Sleep(400);
            return true;
        });

        Assert.Equal(1, w.Completed);
        Assert.True(w.Seconds >= 0.38, $"janela de {w.Seconds:N2}s cortou a operacao em andamento");
        Assert.InRange(w.OpsPerSecond, 1.0, 3.0);   // 1 op em ~0,4 s, e nao 1 op em 0,1 s (= 10)
    }

    [Fact]
    public void ExcecaoContaComoFalhaEEncerraSoAqueleCliente()
    {
        var w = ConcurrentLoad.RunWindow("T", 3, TimeSpan.FromMilliseconds(250), (c, i) =>
        {
            if (c == 1 && i == 2) throw new InvalidOperationException("quebrou");
            Thread.Sleep(1);
            return true;
        });

        Assert.Equal(1, w.Failed);
        Assert.Contains("quebrou", w.FirstError);
        Assert.True(w.Completed > 10);   // os outros dois seguiram
    }

    [Fact]
    public void ResultadoDivergenteContaComoMismatch()
    {
        var w = ConcurrentLoad.RunWindow("T", 2, TimeSpan.FromMilliseconds(150), (c, i) =>
        {
            Thread.Sleep(1);
            return i % 2 == 0;   // metade confere
        });

        Assert.InRange(w.Mismatches, w.Completed / 2 - 3, w.Completed / 2 + 3);
        Assert.True(w.Mismatches > 0);
    }

    [Fact]
    public void LatenciaDoClienteVemDeTodasAsOperacoes()
    {
        var w = ConcurrentLoad.RunWindow("T", 2, TimeSpan.FromMilliseconds(200), (c, i) =>
        {
            Thread.Sleep(10);
            return true;
        });

        Assert.Equal(w.Completed, w.ClientLatency.N);
        Assert.InRange(w.ClientLatency.Mean, 9_000, 40_000);   // ~10 ms em microssegundos
    }

    [Fact]
    public void DocsPorSegundoMultiplicaPeloTamanhoDoLote()
    {
        var w = new ConcurrencyWindow
        { Workload = "W2", Clients = 4, Seconds = 2, Completed = 20, DocsPerOp = 1000 };

        Assert.Equal(10, w.OpsPerSecond);
        Assert.Equal(10_000, w.DocsPerSecond);
    }

    [Fact]
    public void ClienteInvalidoFalhaAlto() =>
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ConcurrentLoad.RunWindow("T", 0, TimeSpan.FromMilliseconds(10), (c, i) => true));

    /// 16 clientes e 8 tuplas: a escolha cobre todas as tuplas e espalha os clientes.
    [Fact]
    public void ATuplaEscolhidaCobreTodasEEspalhaOsClientes()
    {
        var tuplas = Enumerable.Range(0, 100).Select(i => ConcurrentLoad.PickTuple(3, i, 8)).Distinct();
        Assert.Equal(8, tuplas.Count());

        var naMesmaOperacao = Enumerable.Range(0, 16).Select(c => ConcurrentLoad.PickTuple(c, 0, 8)).Distinct();
        Assert.True(naMesmaOperacao.Count() >= 7, "os clientes pedem quase todos a mesma tupla ao mesmo tempo");
    }
}

public class DocIdsTests
{
    private static readonly Complexity[] Niveis = [Complexity.L1, Complexity.L2, Complexity.L3];

    /// A SUPOSICAO MAIS FRAGIL: o _id do documento real, em cada nivel, e achado e
    /// tem 24 caracteres. Se o gerador mudar o formato, e aqui que falha.
    [Theory]
    [InlineData(Complexity.L1)]
    [InlineData(Complexity.L2)]
    [InlineData(Complexity.L3)]
    public void OIdDoDocumentoRealEAchadoETem24Caracteres(Complexity nivel)
    {
        string json = new DocGen(nivel).Generate(12345);
        int pos = DocIds.FindIdPos(json);

        Assert.Equal(DocGen.IdOf(nivel, 12345), json.Substring(pos, DocIds.IdLength));
    }

    [Theory]
    [InlineData(Complexity.L1)]
    [InlineData(Complexity.L3)]
    public void OPatchTrocaSoOIdEOResultadoContinuaSendoJsonValido(Complexity nivel)
    {
        string baseJson = new DocGen(nivel).Generate(7);
        int pos = DocIds.FindIdPos(baseJson);
        string id = DocIds.ForOp(3, 1, 99);

        string novo = DocIds.Patch(baseJson, pos, id);

        Assert.Equal(baseJson.Length, novo.Length);
        using var doc = JsonDocument.Parse(novo);
        Assert.Equal(id, doc.RootElement.GetProperty("_id").GetString());

        // todo o resto e identico: fora dos 24 caracteres do _id nada mudou
        Assert.Equal(baseJson[..pos], novo[..pos]);
        Assert.Equal(baseJson[(pos + 24)..], novo[(pos + 24)..]);
    }

    [Fact]
    public void IdsDeOperacoesDiferentesSaoTodosDiferentes()
    {
        var ids = new HashSet<string>();
        for (int c = 0; c < 16; c++)
            for (int epoca = 0; epoca < 4; epoca++)
                for (long op = 0; op < 500; op++)
                    Assert.True(ids.Add(DocIds.ForOp(c, epoca, op)), "id repetido");

        Assert.Equal(16 * 4 * 500, ids.Count);
    }

    [Fact]
    public void TodoIdGeradoTem24Caracteres()
    {
        Assert.Equal(24, DocIds.ForOp(0, 0, 0).Length);
        Assert.Equal(24, DocIds.ForOp(255, 255, long.MaxValue).Length);
    }

    /// O prefixo "zz" nao e hexadecimal, entao nao colide com os ids do DocGen.
    [Theory]
    [InlineData(Complexity.L1)]
    [InlineData(Complexity.L3)]
    public void OIdDaOperacaoNuncaColideComOsDoDocGen(Complexity nivel)
    {
        string doOperacao = DocIds.ForOp(0, 0, 0);
        Assert.StartsWith("zz", doOperacao);

        for (long i = 0; i < 2000; i++)
            Assert.NotEqual(doOperacao[..2], DocGen.IdOf(nivel, i)[..2]);
    }

    [Fact]
    public void DocumentoSemIdFalhaAlto() =>
        Assert.Throws<InvalidOperationException>(() => DocIds.FindIdPos("{\"a\":1}"));

    [Fact]
    public void IdComTamanhoErradoFalhaAlto() =>
        Assert.Throws<ArgumentException>(() => DocIds.Patch("{\"_id\":\"" + new string('a', 24) + "\"}", 8, "curto"));
}

/// A fracao de CPU do cliente le a CPU do PROCESSO inteiro. Por isso roda na colecao
/// serial: com outros testes em paralelo, a CPU deles entraria na conta.
[Collection("alocacao-serial")]
public class HarnessCpuTests
{
    private static void Gira(double ms)
    {
        long t = System.Diagnostics.Stopwatch.GetTimestamp();
        while (System.Diagnostics.Stopwatch.GetElapsedTime(t).TotalMilliseconds < ms) { }
    }

    /// Uma thread girando e UM nucleo cheio. Medido contra os nucleos que ela PODE
    /// usar (min(clientes, nucleos) = 1), isso e ~100% -- contra todos os nucleos da
    /// maquina seria ~25% e o aviso de saturacao nunca dispararia. Foi o defeito da
    /// primeira versao: a Q1 com 1 cliente saturava o cliente e marcava 48%.
    [Fact]
    public void UmClienteGirandoCpuMarcaPertoDeCemPorCento()
    {
        var w = ConcurrentLoad.RunWindow("T", 1, TimeSpan.FromMilliseconds(500),
            (c, i) => { Gira(5); return true; });

        // O limite superior NAO e 1,0: a CPU lida e a do PROCESSO inteiro (GC, a thread
        // principal esperando na barreira, a runtime), entao passa de 1,0 de leve --
        // medido 1,21 em 2 de 20 execucoes. O que o teste defende e o limite INFERIOR:
        // medida contra todos os nucleos, a fracao cairia para ~0,25.
        Assert.InRange(w.HarnessCpuFraction, 0.70, 1.60);
    }

    [Fact]
    public void ClienteDormindoMarcaPertoDeZero()
    {
        var w = ConcurrentLoad.RunWindow("T", 1, TimeSpan.FromMilliseconds(400),
            (c, i) => { Thread.Sleep(5); return true; });

        Assert.InRange(w.HarnessCpuFraction, 0.0, 0.25);
    }
}

public class ConcurrencyWindowCleanTests
{
    private static ConcurrencyWindow W(long completed, long failed) => new()
    { Workload = "T", Clients = 4, Seconds = 1, Completed = completed, Failed = failed };

    [Fact] public void JanelaSemFalhaEComOperacoesELimpa() => Assert.True(W(10, 0).IsClean);

    /// A rodada em L3 com 16 clientes: todos falharam e nada completou. A conferencia de
    /// contagem do servidor nao pode rodar ai -- acusaria um problema de WAL que nao existe.
    [Fact] public void JanelaOndeNadaCompletouNaoELimpa() => Assert.False(W(0, 16).IsClean);

    [Fact] public void QualquerFalhaTornaAJanelaSuja() => Assert.False(W(500, 1).IsClean);

    [Fact] public void JanelaVaziaSemFalhaTambemNaoELimpa() => Assert.False(W(0, 0).IsClean);
}

/// O lote da etapa de concorrencia e limitado por BYTES em voo.
///
/// Medido: L3 com 16 clientes e o lote normal de 200 documentos (~13 MB) levou o
/// container do PostgreSQL a ser morto pelo OOM killer (limite de 4 GB, igual ao do
/// Mongo). Estes testes impedem que o lote volte a crescer sem que alguem veja.
public class ConcurrencyBatchTests
{
    [Theory]
    [InlineData(Complexity.L1, 50)]
    [InlineData(Complexity.L2, 50)]
    [InlineData(Complexity.L3, 50)]
    public void LoteDaConcorrenciaPorNivel(Complexity nivel, int esperado) =>
        Assert.Equal(esperado, Settings.ConcurrencyBatchDocs(ComplexitySpec.For(nivel)));

    [Theory]
    [InlineData(Complexity.L1)]
    [InlineData(Complexity.L2)]
    [InlineData(Complexity.L3)]
    public void OLoteConcorrenteNuncaPassaDoLoteDoGrupoPrincipal(Complexity nivel)
    {
        var spec = ComplexitySpec.For(nivel);
        Assert.InRange(Settings.ConcurrencyBatchDocs(spec), 1, spec.BatchDocs);
    }

    /// O invariante que importa: o PIOR caso de bytes em voo (todos os clientes com um
    /// lote de documentos no teto de tamanho) fica longe dos ~13 MB x 16 que estouraram.
    [Theory]
    [InlineData(Complexity.L1)]
    [InlineData(Complexity.L2)]
    [InlineData(Complexity.L3)]
    public void BytesEmVooNoPiorCasoFicamAbaixoDeCemMegabytes(Complexity nivel)
    {
        var spec = ComplexitySpec.For(nivel);
        long emVoo = (long)Settings.ConcurrencyBatchDocs(spec) * spec.MaxBytes * Settings.ConcurrencyClients.Max();

        Assert.True(emVoo < 100_000_000,
            $"{nivel}: {emVoo / 1_000_000} MB em voo com {Settings.ConcurrencyClients.Max()} clientes");
    }


    /// Cada lote tem de caber num comando do Mongo (maxMessageSizeBytes de 48 MB).
    [Theory]
    [InlineData(Complexity.L1)]
    [InlineData(Complexity.L3)]
    public void OLoteConcorrenteCabeNaMensagemDoMongo(Complexity nivel)
    {
        var spec = ComplexitySpec.For(nivel);
        Assert.True((long)Settings.ConcurrencyBatchDocs(spec) * spec.MaxBytes < 48_000_000);
    }
}
