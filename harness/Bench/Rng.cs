namespace Bench;

/// PRNG determinista proprio (xoshiro256** com seeding splitmix64).
///
/// Nao uso System.Random porque o algoritmo do construtor com seed e um detalhe de
/// implementacao do runtime: um benchmark reproduzivel nao pode depender disso. Com
/// este gerador, o documento N de um nivel e identico em qualquer maquina, qualquer
/// versao do .NET, hoje e em dois anos.
public struct Rng
{
    private ulong _s0, _s1, _s2, _s3;

    public Rng(ulong seed)
    {
        ulong x = seed;
        _s0 = SplitMix(ref x);
        _s1 = SplitMix(ref x);
        _s2 = SplitMix(ref x);
        _s3 = SplitMix(ref x);
    }

    private static ulong SplitMix(ref ulong x)
    {
        x += 0x9E3779B97F4A7C15UL;
        ulong z = x;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    private static ulong Mix(ulong z)
    {
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    /// Seed de um documento: funcao apenas de (seed global, nivel, indice).
    /// Nao depende de ordem de iteracao, o que garante a propriedade de prefixo
    /// aninhado entre escalas e permite geracao resumivel e paralela.
    public static ulong DocSeed(Complexity level, long index)
    {
        ulong h = 0xCBF29CE484222325UL;
        h = Mix(h ^ unchecked((ulong)Settings.Seed));
        h = Mix(h ^ (ulong)(int)level);
        h = Mix(h ^ unchecked((ulong)index));
        return h;
    }

    public static Rng ForDoc(Complexity level, long index) => new(DocSeed(level, index));

    private static ulong Rotl(ulong x, int k) => (x << k) | (x >> (64 - k));

    public ulong NextUInt64()
    {
        ulong result = Rotl(_s1 * 5, 7) * 9;
        ulong t = _s1 << 17;
        _s2 ^= _s0;
        _s3 ^= _s1;
        _s1 ^= _s2;
        _s0 ^= _s3;
        _s2 ^= t;
        _s3 = Rotl(_s3, 45);
        return result;
    }

    /// Inteiro em [0, bound). Usa modulo: o vies e irrelevante para geracao de dados
    /// e preserva determinismo.
    public int Next(int bound) => bound <= 1 ? 0 : (int)(NextUInt64() % (ulong)bound);

    /// Inteiro em [min, max], inclusivo nas duas pontas.
    public int Range(int min, int max) => max <= min ? min : min + Next(max - min + 1);

    public int Range((int Min, int Max) r) => Range(r.Min, r.Max);

    public double NextDouble() => (NextUInt64() >> 11) * (1.0 / (1UL << 53));

    public T Pick<T>(T[] a) => a[Next(a.Length)];

    public bool Chance(double p) => NextDouble() < p;

    /// Escolha ponderada. `weights` nao precisa somar 1.
    public int PickWeighted(double[] weights)
    {
        double total = 0;
        foreach (double w in weights) total += w;
        double r = NextDouble() * total;
        double acc = 0;
        for (int i = 0; i < weights.Length; i++)
        {
            acc += weights[i];
            if (r < acc) return i;
        }
        return weights.Length - 1;
    }

    /// `count` indices distintos de [0, space), sem repeticao, em ordem crescente.
    /// Ordem crescente para que arrays gerados sejam deterministas e, no caso de
    /// chaves, saiam ja ordenados.
    public int[] DistinctSorted(int count, int space)
    {
        if (count >= space)
        {
            int[] all = new int[space];
            for (int i = 0; i < space; i++) all[i] = i;
            return all;
        }
        var set = new SortedSet<int>();
        int guard = 0;
        while (set.Count < count && guard++ < count * 64) set.Add(Next(space));
        return [.. set];
    }
}
