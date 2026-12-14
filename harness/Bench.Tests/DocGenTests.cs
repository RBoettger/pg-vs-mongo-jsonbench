using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;
using Bench;

namespace Bench.Tests;

/// Propriedades do gerador que, se quebrarem, invalidam a bancada inteira: os dois
/// SGBDs deixariam de receber bytes identicos, ou um nivel deixaria de cair no
/// regime de armazenamento que ele existe para exercitar.
public class DocGenTests
{
    private const int N = 500;

    public static TheoryData<Complexity> Levels =>
        new(Complexity.L1, Complexity.L2, Complexity.L3);

    // ---- determinismo --------------------------------------------------------

    /// O PostgreSQL e o MongoDB recebem o mesmo documento porque o gerador e
    /// chamado duas vezes com o mesmo indice, uma por engine. Se esta propriedade
    /// cair, as duas engines medem cargas diferentes e nada mais importa.
    [Theory]
    [MemberData(nameof(Levels))]
    public void MesmoIndiceProduzBytesIdenticos(Complexity level)
    {
        var a = new DocGen(level);
        var b = new DocGen(level);

        foreach (long i in (long[])[0, 1, 7, 999, 12_345, 999_999])
            Assert.Equal(a.Generate(i), b.Generate(i));
    }

    /// Instancias diferentes de DocGen nao compartilham estado: gerar fora de ordem
    /// tem de dar o mesmo resultado que gerar em ordem. O runner gera por lote e
    /// retoma celulas no meio, entao isso e requisito de resumabilidade.
    [Theory]
    [MemberData(nameof(Levels))]
    public void GeracaoNaoDependeDaOrdem(Complexity level)
    {
        var sequencial = new DocGen(level);
        string[] emOrdem = new string[50];
        for (long i = 0; i < 50; i++) emOrdem[i] = sequencial.Generate(i);

        var salteado = new DocGen(level);
        foreach (long i in (long[])[37, 2, 49, 0, 18])
            Assert.Equal(emOrdem[i], salteado.Generate(i));
    }

    /// Escalas aninhadas: os documentos 1..10k sao os mesmos em 10k, 100k e 500k.
    /// Sem isso a escala nao e a unica variavel entre celulas do mesmo nivel.
    [Theory]
    [MemberData(nameof(Levels))]
    public void EscalasSaoAninhadas(Complexity level)
    {
        var gen = new DocGen(level);
        string d = gen.Generate(9_999);

        // o indice 9.999 existe em todas as escalas e tem de ser o mesmo documento
        Assert.All(Settings.Scales, escala => Assert.True(escala > 9_999));
        Assert.Equal(d, new DocGen(level).Generate(9_999));
    }

    /// Travao do fluxo gerado. Qualquer mudanca no gerador muda este hash de
    /// proposito: uma falha aqui significa "os resultados anteriores nao sao mais
    /// comparaveis com os novos", e a decisao de atualizar o valor e consciente.
    [Theory]
    [InlineData(Complexity.L1, "fd0e7571d0b1f1a242e5d8cb5e55f3c051abe2281dbf4d1017b462f160a6114a")]
    [InlineData(Complexity.L2, "039e32313548a1285a770cb99df25fe9e73bef7f48e7cf473545a0f322297105")]
    [InlineData(Complexity.L3, "aa086c901b5401ad328045ab1b10badcbb52bb490395340136913a8af5d2791b")]
    public void Sha256DoFluxoEstaTravado(Complexity level, string esperado)
    {
        var gen = new DocGen(level);
        using var sha = SHA256.Create();

        for (long i = 0; i < N; i++)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(gen.Generate(i));
            sha.TransformBlock(bytes, 0, bytes.Length, null, 0);
        }
        sha.TransformFinalBlock([], 0, 0);

        Assert.Equal(esperado, Convert.ToHexString(sha.Hash!).ToLowerInvariant());
    }

    // ---- piso de tamanho -----------------------------------------------------

    /// Piso por documento, nao media. Se um terco dos documentos de L1 ficasse
    /// abaixo de 2032 B, esse terco cairia no regime sem compressao e o nivel
    /// deixaria de medir um regime de armazenamento unico.
    [Theory]
    [MemberData(nameof(Levels))]
    public void TodoDocumentoRespeitaOPiso(Complexity level)
    {
        var gen = new DocGen(level);
        int piso = gen.Spec.MinBytes;

        for (long i = 0; i < N; i++)
        {
            int len = gen.Generate(i).Length;
            Assert.True(len >= piso,
                $"documento {i} de {level} tem {len} bytes, abaixo do piso {piso}");
        }
    }

    /// O limiar de TOAST do PostgreSQL sao 2032 bytes. O menor nivel tem de passar
    /// dele com folga antes de qualquer compressao.
    [Fact]
    public void MenorNivelPassaDoLimiarDeToast()
    {
        Assert.True(ComplexitySpec.L1.MinBytes > 2032,
            $"L1 tem piso {ComplexitySpec.L1.MinBytes}, nao passa do limiar de 2032 B");
    }

    /// Os tres niveis tem de estar separados por quase uma ordem de magnitude; se
    /// as distribuicoes se tocarem, nao sao tres regimes distintos.
    [Fact]
    public void NiveisNaoSeSobrepoem()
    {
        var (l1, l2, l3) = (Medir(Complexity.L1), Medir(Complexity.L2), Medir(Complexity.L3));

        Assert.True(l1.max < l2.min, $"L1 chega a {l1.max} e L2 comeca em {l2.min}");
        Assert.True(l2.max < l3.min, $"L2 chega a {l2.max} e L3 comeca em {l3.min}");
    }

    /// Variancia de tamanho realista. Documentos de tamanho constante empacotariam
    /// as paginas do PostgreSQL de forma artificialmente uniforme.
    [Theory]
    [MemberData(nameof(Levels))]
    public void TamanhoTemVarianciaRealista(Complexity level)
    {
        var (min, max, mean, _) = Medir(level);
        double amplitude = (max - min) / mean;

        Assert.True(amplitude > 0.10, $"{level}: amplitude de apenas {amplitude:P1}");
        Assert.True(amplitude < 0.60, $"{level}: amplitude de {amplitude:P1}, alta demais");
    }

    // ---- orcamento de lote ---------------------------------------------------

    /// O MongoDB limita a mensagem a 48 MB. Um lote acima disso seria dividido pelo
    /// driver em silencio, e a paridade de "um comando de rede por lote" morreria
    /// sem aviso. O projeto se impoe 16 MiB, com 3x de folga.
    [Theory]
    [MemberData(nameof(Levels))]
    public void LoteCabeEmUmaMensagem(Complexity level)
    {
        var gen = new DocGen(level);
        var (_, max, _, _) = Medir(level);
        long pior = (long)max * gen.Spec.BatchDocs;

        Assert.True(pior < 16L * 1024 * 1024,
            $"{level}: lote de {gen.Spec.BatchDocs} docs chega a {pior / 1024.0 / 1024:N1} MiB");
    }

    // ---- forma do JSON -------------------------------------------------------

    /// O jsonb normaliza e deduplica chaves; o BSON preserva ordem e duplicatas.
    /// Emitir em ordem alfabetica e sem duplicatas neutraliza a diferenca na origem,
    /// e e o que permite afirmar que os dados sao semanticamente identicos.
    [Theory]
    [MemberData(nameof(Levels))]
    public void ChavesEmOrdemAlfabeticaESemDuplicatas(Complexity level)
    {
        var gen = new DocGen(level);
        for (long i = 0; i < 40; i++)
        {
            using var jd = JsonDocument.Parse(gen.Generate(i));
            ConferirObjeto(jd.RootElement, "$", i, level);
        }
    }

    /// ASCII puro. Acento viraria 2 bytes em UTF-8 e o tamanho em disco deixaria de
    /// bater com o comprimento da string, baguncando o orcamento de bytes.
    [Theory]
    [MemberData(nameof(Levels))]
    public void ConteudoEAsciiPuro(Complexity level)
    {
        var gen = new DocGen(level);
        for (long i = 0; i < 40; i++)
        {
            string doc = gen.Generate(i);
            int ruim = doc.AsSpan().IndexOfAnyExceptInRange((char)0x20, (char)0x7E);
            Assert.True(ruim < 0,
                $"{level} doc {i}: caractere fora de ASCII imprimivel na posicao {ruim}");
            Assert.Equal(doc.Length, Encoding.UTF8.GetByteCount(doc));
        }
    }

    /// A profundidade tem de crescer com o nivel: e o que faz L3 custar mais para
    /// remontar o jsonb, e e metade da definicao de "complexidade" aqui.
    [Fact]
    public void ProfundidadeCresceComONivel()
    {
        int p1 = Profundidade(Complexity.L1);
        int p2 = Profundidade(Complexity.L2);
        int p3 = Profundidade(Complexity.L3);

        Assert.True(p1 >= 3, $"L1 tem profundidade {p1}");
        Assert.True(p2 > p1, $"L2 ({p2}) nao e mais profundo que L1 ({p1})");
        Assert.True(p3 > p2, $"L3 ({p3}) nao e mais profundo que L2 ({p2})");
    }

    /// O documento tem de ter campos opcionais, senao nao e semiestruturado e a Q6
    /// (existencia de campo) nao mede nada.
    [Theory]
    [MemberData(nameof(Levels))]
    public void CamposOpcionaisVariamEntreDocumentos(Complexity level)
    {
        var gen = new DocGen(level);
        var contagem = new Dictionary<string, int>(StringComparer.Ordinal);

        for (long i = 0; i < 400; i++)
        {
            using var jd = JsonDocument.Parse(gen.Generate(i));
            foreach (var p in jd.RootElement.EnumerateObject())
                contagem[p.Name] = contagem.GetValueOrDefault(p.Name) + 1;
        }

        Assert.Contains("coupon", contagem.Keys);
        Assert.InRange(contagem["coupon"] / 400.0, 0.20, 0.40);
        Assert.InRange(contagem["gift_message"] / 400.0, 0.20, 0.40);
        Assert.Equal(400, contagem["status"]);      // obrigatorio em todos
    }

    // ---- auxiliares ----------------------------------------------------------

    private static (int min, int max, double mean, double[] sizes) Medir(Complexity level)
    {
        var gen = new DocGen(level);
        double[] sizes = new double[N];
        for (long i = 0; i < N; i++) sizes[i] = gen.Generate(i).Length;
        return ((int)sizes.Min(), (int)sizes.Max(), sizes.Average(), sizes);
    }

    private static void ConferirObjeto(JsonElement e, string caminho, long i, Complexity level)
    {
        if (e.ValueKind == JsonValueKind.Object)
        {
            string? anterior = null;
            foreach (var p in e.EnumerateObject())
            {
                if (anterior is not null)
                {
                    int cmp = string.CompareOrdinal(anterior, p.Name);
                    Assert.True(cmp < 0,
                        cmp == 0
                            ? $"{level} doc {i}: chave duplicada '{p.Name}' em {caminho}"
                            : $"{level} doc {i}: '{anterior}' antes de '{p.Name}' em {caminho}");
                }
                anterior = p.Name;
                ConferirObjeto(p.Value, $"{caminho}.{p.Name}", i, level);
            }
        }
        else if (e.ValueKind == JsonValueKind.Array)
        {
            int n = 0;
            foreach (var item in e.EnumerateArray())
                ConferirObjeto(item, $"{caminho}[{n++}]", i, level);
        }
    }

    private static int Profundidade(Complexity level)
    {
        var gen = new DocGen(level);
        int max = 0;
        for (long i = 0; i < 20; i++)
        {
            using var jd = JsonDocument.Parse(gen.Generate(i));
            max = Math.Max(max, Prof(jd.RootElement));
        }
        return max;
    }

    private static int Prof(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Object => 1 + e.EnumerateObject().Select(p => Prof(p.Value)).DefaultIfEmpty(0).Max(),
        JsonValueKind.Array => e.EnumerateArray().Select(Prof).DefaultIfEmpty(0).Max(),
        _ => 0
    };
}

public class MaxBytesTests
{
    /// O MaxBytes e ANALITICO, derivado do jitter do gerador, e nao medido numa
    /// amostra. A verificacao de limite de mensagem do MongoDB depende dele: se o
    /// teto nao for real, o driver pode dividir um lote em silencio e a paridade
    /// de "um comando de rede por lote" morre sem aviso.
    [Theory]
    [InlineData(Complexity.L1)]
    [InlineData(Complexity.L2)]
    [InlineData(Complexity.L3)]
    public void MaxBytesEUmTetoDeVerdade(Complexity level)
    {
        var spec = ComplexitySpec.For(level);
        var gen = new DocGen(level);

        int maior = 0;
        for (int i = 0; i < 3_000; i++)
        {
            int n = System.Text.Encoding.UTF8.GetByteCount(gen.Generate(i));
            if (n > maior) maior = n;
            Assert.True(n <= spec.MaxBytes,
                $"{level} documento {i}: {n} B passou do teto analitico de {spec.MaxBytes} B");
        }

        // E um teto, mas nao absurdamente folgado: se o maior documento ficasse
        // muito abaixo, o orcamento de lote estaria desperdicando espaco de
        // mensagem e os lotes poderiam ser maiores.
        Assert.InRange(maior / (double)spec.MaxBytes, 0.80, 1.00);
    }

    /// O pior caso de lote tem de caber numa mensagem do MongoDB com folga, e e
    /// esta conta que o MongoAdapter.CheckBatchLimits() refaz contra o limite que
    /// o servidor declara.
    [Theory]
    [InlineData(Complexity.L1)]
    [InlineData(Complexity.L2)]
    [InlineData(Complexity.L3)]
    public void PiorCasoDeLoteCabeNaMensagem(Complexity level)
    {
        var spec = ComplexitySpec.For(level);
        const int maxMessageSizeBytes = 48_000_000;

        double pior = (double)spec.BatchDocs * spec.MaxBytes;
        Assert.True(pior * 1.2 < maxMessageSizeBytes,
            $"{level}: pior caso de lote sao {pior / 1024 / 1024:N1} MiB, " +
            $"perto demais do limite de {maxMessageSizeBytes / 1024 / 1024} MiB");

        Assert.True(spec.BatchDocs <= 100_000, $"{level}: passa do maxWriteBatchSize");
    }
}
