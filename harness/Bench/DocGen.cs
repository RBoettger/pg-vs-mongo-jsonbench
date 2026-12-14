using System.Text;

namespace Bench;

/// Gerador determinista de documentos semiestruturados.
///
/// Garantias, todas cobertas por teste em Bench.Tests:
///  1. Determinismo: Generate(i) depende apenas de (Settings.Seed, nivel, i). Nao
///     depende de ordem de iteracao, entao os documentos 1..10k sao os mesmos de
///     1..500k (propriedade de prefixo aninhado entre escalas).
///  2. Chaves em ordem alfabetica e sem duplicatas, em todos os niveis de aninhamento.
///     Neutraliza na origem a diferenca entre BSON (preserva ordem) e jsonb (normaliza).
///  3. ASCII puro: 1 caractere == 1 byte em UTF-8, nenhum escape necessario.
///  4. Piso de tamanho POR DOCUMENTO, nao media: `notes` e dimensionado para que todo
///     documento cruze ComplexitySpec.MinBytes.
///  5. Seletividade constante entre niveis: os campos filtrados pelas consultas tem
///     distribuicao identica em L1, L2 e L3.
public sealed class DocGen
{
    private readonly ComplexitySpec _spec;
    private readonly StringBuilder _out;
    private readonly StringBuilder _tail = new(4096);

    public DocGen(Complexity level)
    {
        _spec = ComplexitySpec.For(level);
        _out = new StringBuilder(_spec.MinBytes + (_spec.MinBytes >> 1));
    }

    public ComplexitySpec Spec => _spec;

    /// O _id do documento `index`, sem gerar o documento. Funcao pura de (nivel, index):
    /// 16 digitos hex do hash + 8 do indice, o que garante unicidade sem depender de
    /// probabilidade. Usado para amostrar parametros da Q1 sem materializar 64 KB.
    public static string IdOf(Complexity level, long index)
        => $"{Rng.DocSeed(level, index):x16}{(uint)index:x8}";

    public string Generate(long index)
    {
        var rng = Rng.ForDoc(_spec.Level, index);
        _out.Clear();
        _tail.Clear();

        // ---- cabeca: chaves de "_id" ate "metadata" --------------------------
        _out.Append('{');

        Key(_out, "_id"); S(_out, IdOf(_spec.Level, index));

        if (_spec.AuditEntries.Max > 0) { Key(_out, "audit"); Audit(_out, ref rng); }

        Key(_out, "channel"); S(_out, rng.Pick(Vocab.Channels));

        bool hasCoupon = rng.Chance(0.30);
        if (hasCoupon)
        {
            Key(_out, "coupon");
            _out.Append('{');
            Key(_out, "code"); S(_out, rng.Pick(Vocab.CouponCodes));
            Key(_out, "discount_cents"); N(_out, rng.Range(500, 9_900));
            Key(_out, "kind"); S(_out, rng.Pick(Vocab.CouponKinds));
            _out.Append('}');
        }

        DateTime created = Settings.DataEpoch
            .AddMinutes(rng.Range(0, Settings.DataSpanDays * 24 * 60));
        Key(_out, "created_at"); S(_out, Iso(created));

        Key(_out, "customer"); Customer(_out, ref rng, index);

        if (rng.Chance(0.30))
        {
            Key(_out, "gift_message");
            S(_out, rng.Pick(Vocab.NotesFragments));
        }

        string status = Vocab.Statuses[rng.PickWeighted(Vocab.StatusWeights)];

        if (_spec.HistoryEvents.Max > 0)
        {
            Key(_out, "history"); History(_out, ref rng, created, status);
        }

        Key(_out, "items");
        long itemsCents = Items(_out, ref rng);

        Key(_out, "metadata"); Metadata(_out, ref rng);

        // ---- cauda: chaves de "shipping" ate "total_cents" -------------------
        // Construida a parte porque o tamanho dela entra no calculo do piso.
        // O "," inicial e o que faz Comma() nao duplicar separador na concatenacao.
        _tail.Append(',');
        int shipCents = rng.Range(0, 4_500);
        Key(_tail, "shipping"); Shipping(_tail, ref rng, created);
        Key(_tail, "status"); S(_tail, status);
        Key(_tail, "tags"); Tags(_tail, ref rng);
        Key(_tail, "total_cents"); N(_tail, itemsCents + shipCents);
        _tail.Append('}');

        // ---- notes: dimensionado para garantir o piso por documento ----------
        // Custo fixo de ,"notes":"" = 11 caracteres.
        const int NotesOverhead = 11;
        int target = _spec.MinBytes + (int)(_spec.MinBytes * _spec.SizeJitter * rng.NextDouble());
        int notesLen = Math.Max(
            _spec.NotesBytes,
            target - (_out.Length + NotesOverhead + _tail.Length));

        Notes(_out, ref rng, notesLen);
        _out.Append(_tail);

        return _out.ToString();
    }

    // ---- blocos do documento -------------------------------------------------

    private void Customer(StringBuilder sb, ref Rng rng, long index)
    {
        var (city, state) = rng.Pick(Vocab.HotCities);

        sb.Append('{');

        Key(sb, "address"); Address(sb, ref rng, city, state, kind: null);

        if (_spec.CustomerAddresses.Max > 0)
        {
            Key(sb, "addresses");
            sb.Append('[');
            int n = rng.Range(_spec.CustomerAddresses);
            for (int i = 0; i < n; i++)
            {
                var (c2, s2) = rng.Pick(Vocab.HotCities);
                Address(sb, ref rng, c2, s2, rng.Pick(Vocab.AddressKinds));
            }
            sb.Append(']');
        }

        if (_spec.RichCustomer)
        {
            var (cb, sbst) = rng.Pick(Vocab.HotCities);
            Key(sb, "billing_address"); Address(sb, ref rng, cb, sbst, kind: null);
        }

        if (_spec.CustomerContacts.Max > 0)
        {
            Key(sb, "contacts");
            sb.Append('[');
            int n = rng.Range(_spec.CustomerContacts);
            for (int i = 0; i < n; i++)
            {
                sb.Append('{');
                Key(sb, "kind"); S(sb, rng.Pick(Vocab.ContactKinds));
                Key(sb, "value"); S(sb, $"ct_{rng.NextUInt64():x12}");
                Key(sb, "verified"); B(sb, rng.Chance(0.75));
                sb.Append('}');
                Comma(sb);
            }
            TrimTrailingComma(sb);
            sb.Append(']');
        }

        // L1 guarda o contato como escalares planos; L2/L3 promovem para contacts[].
        // A progressao de forma e o que o eixo de complexidade existe para medir, e
        // nenhuma consulta do catalogo le estes campos.
        if (_spec.CustomerContacts.Max == 0)
        {
            Key(sb, "email"); S(sb, $"cliente{(uint)(index % 250_000):D8}@exemplo.com.br");
        }

        Key(sb, "id"); S(sb, $"cust_{(uint)(index % 250_000):D10}");
        Key(sb, "name"); S(sb, $"{rng.Pick(Vocab.FirstNames)} {rng.Pick(Vocab.Surnames)} {rng.Pick(Vocab.Surnames)}");

        if (_spec.CustomerContacts.Max == 0)
        {
            Key(sb, "phone"); S(sb, $"+55{rng.Range(11, 99)}9{rng.Range(10_000_000, 99_999_999)}");
        }

        if (_spec.RichCustomer)
        {
            Key(sb, "preferences");
            sb.Append('{');
            Key(sb, "language"); S(sb, rng.Pick(Vocab.Locales));
            Key(sb, "notifications");
            sb.Append('{');
            Key(sb, "email");
            sb.Append('{');
            Key(sb, "digest"); S(sb, rng.Pick(["daily", "weekly", "never"]));
            Key(sb, "enabled"); B(sb, rng.Chance(0.6));
            sb.Append('}');
            Key(sb, "push");
            sb.Append('{');
            Key(sb, "enabled"); B(sb, rng.Chance(0.4));
            Key(sb, "quiet_hours"); S(sb, rng.Pick(["22-07", "23-06", "00-08", "none"]));
            sb.Append('}');
            sb.Append('}');
            sb.Append('}');
        }

        Key(sb, "tier"); S(sb, rng.Pick(Vocab.Tiers));

        sb.Append('}');
    }

    private static void Address(StringBuilder sb, ref Rng rng, string city, string state, string? kind)
    {
        Comma(sb);
        sb.Append('{');
        Key(sb, "city"); S(sb, city);
        Key(sb, "country"); S(sb, "BR");
        if (kind is not null) { Key(sb, "kind"); S(sb, kind); }
        Key(sb, "state"); S(sb, state);
        Key(sb, "zip"); S(sb, $"{rng.Range(10_000, 99_999):D5}-{rng.Range(0, 999):D3}");
        sb.Append('}');
    }

    /// Retorna a soma de qty * unit_price_cents, para total_cents.
    private long Items(StringBuilder sb, ref Rng rng)
    {
        sb.Append('[');
        long cents = 0;

        // QUENTES: contagem e espaco de SKU identicos nos tres niveis. E o que
        // mantem a seletividade da Q5 constante ao longo do eixo de complexidade.
        int hot = rng.Range(Settings.HotItems);
        for (int i = 0; i < hot; i++)
            cents += Item(sb, ref rng, Vocab.HotSku(rng.Next(Settings.HotSkuSpace)));

        // FRIOS: so enchimento. Espaco de SKU disjunto, nenhuma consulta filtra.
        int pad = rng.Range(_spec.PadItems);
        for (int i = 0; i < pad; i++)
            cents += Item(sb, ref rng, Vocab.ColdSku(rng.Next(5_000_000)));

        sb.Append(']');
        return cents;
    }

    private long Item(StringBuilder sb, ref Rng rng, string sku)
    {
        Comma(sb);
        sb.Append('{');

        if (_spec.ItemAttributes.Max > 0)
        {
            Key(sb, "attributes");
            sb.Append('{');
            int[] keys = rng.DistinctSorted(rng.Range(_spec.ItemAttributes), Vocab.AttributeKeys.Length);
            foreach (int k in keys)
            {
                Key(sb, Vocab.AttributeKeys[k]);
                S(sb, rng.Pick(Vocab.AttributeValues));
            }
            sb.Append('}');
        }

        Key(sb, "category"); S(sb, rng.Pick(Vocab.ItemCategories));

        if (_spec.ItemDiscounts.Max > 0)
        {
            Key(sb, "discounts");
            sb.Append('[');
            int n = rng.Range(_spec.ItemDiscounts);
            for (int i = 0; i < n; i++)
            {
                Comma(sb);
                sb.Append('{');
                Key(sb, "cents"); N(sb, rng.Range(100, 3_000));
                Key(sb, "kind"); S(sb, rng.Pick(["cupom", "volume", "campanha", "fidelidade"]));
                sb.Append('}');
            }
            sb.Append(']');
        }

        int qty = rng.Range(1, 4);
        int unit = rng.Range(990, 199_900);

        Key(sb, "name");
        S(sb, $"{rng.Pick(Vocab.ProductNouns)} {rng.Pick(Vocab.ProductQualifiers)} {rng.Range(100, 999)}");
        Key(sb, "qty"); N(sb, qty);
        Key(sb, "sku"); S(sb, sku);

        Key(sb, "tags");
        sb.Append('[');
        int[] cats = rng.DistinctSorted(rng.Range(_spec.ItemTags), Vocab.ItemCategories.Length);
        foreach (int c in cats) S(sb, Vocab.ItemCategories[c]);
        sb.Append(']');

        Key(sb, "unit_price_cents"); N(sb, unit);

        if (_spec.ItemVariants.Max > 0)
        {
            Key(sb, "variants");
            sb.Append('[');
            int nv = rng.Range(_spec.ItemVariants);
            for (int v = 0; v < nv; v++)
            {
                Comma(sb);
                sb.Append('{');
                Key(sb, "code"); S(sb, $"V-{rng.Range(100, 999)}-{rng.Pick(["GR", "BL", "RD", "WH"])}");
                Key(sb, "price_history");
                sb.Append('[');
                int nh = rng.Range(_spec.VariantPriceHistory);
                for (int h = 0; h < nh; h++)
                {
                    Comma(sb);
                    sb.Append('{');
                    Key(sb, "at"); S(sb, $"2024-{rng.Range(1, 12):D2}-{rng.Range(1, 28):D2}");
                    Key(sb, "cents"); N(sb, rng.Range(990, 199_900));
                    Key(sb, "source");
                    sb.Append('{');
                    Key(sb, "kind"); S(sb, rng.Pick(Vocab.PriceSources));
                    Key(sb, "region");
                    int ri = rng.Next(Vocab.Regions.Length);
                    sb.Append('{');
                    Key(sb, "code"); S(sb, Vocab.RegionCodes[ri]);
                    Key(sb, "name"); S(sb, Vocab.Regions[ri]);
                    sb.Append('}');
                    sb.Append('}');
                    sb.Append('}');
                }
                sb.Append(']');
                Key(sb, "stock"); N(sb, rng.Range(0, 400));
                sb.Append('}');
            }
            sb.Append(']');
        }

        if (_spec.ItemWarehouse)
        {
            Key(sb, "warehouse");
            sb.Append('{');
            Key(sb, "code"); S(sb, rng.Pick(Vocab.WarehouseCodes));
            Key(sb, "location");
            sb.Append('{');
            Key(sb, "aisle"); S(sb, $"{rng.Pick(["A", "B", "C", "D"])}{rng.Range(1, 40):D2}");
            Key(sb, "bin"); S(sb, $"{rng.Range(1, 99):D2}");
            if (_spec.Level == Complexity.L3) { Key(sb, "shelf"); S(sb, $"{rng.Range(1, 9)}"); }
            sb.Append('}');
            sb.Append('}');
        }

        sb.Append('}');
        return (long)qty * unit;
    }

    private void History(StringBuilder sb, ref Rng rng, DateTime created, string status)
    {
        sb.Append('[');
        int n = rng.Range(_spec.HistoryEvents);
        DateTime at = created;
        string prev = "created";

        for (int i = 0; i < n; i++)
        {
            at = at.AddMinutes(rng.Range(3, 900));
            bool last = i == n - 1;
            string to = last ? status : rng.Pick(Vocab.Statuses);

            Comma(sb);
            sb.Append('{');
            Key(sb, "actor"); S(sb, rng.Pick(Vocab.Actors));
            Key(sb, "at"); S(sb, Iso(at));
            Key(sb, "from");
            if (i == 0) { Comma(sb); sb.Append("null"); } else S(sb, prev);

            if (_spec.HistoryPayload)
            {
                Key(sb, "payload");
                sb.Append('{');
                Key(sb, "channel"); S(sb, rng.Pick(Vocab.Channels));
                Key(sb, "ip_hash"); S(sb, $"{rng.NextUInt64():x16}");
                Key(sb, "latency_ms"); N(sb, rng.Range(8, 4_000));
                Key(sb, "trace");
                sb.Append('{');
                Key(sb, "service"); S(sb, rng.Pick(["orders", "payments", "fulfillment", "notifications"]));
                Key(sb, "span"); S(sb, $"{rng.NextUInt64():x16}");
                sb.Append('}');
                sb.Append('}');
            }

            Key(sb, "reason"); S(sb, rng.Pick(Vocab.HistoryReasons));
            Key(sb, "to"); S(sb, to);
            sb.Append('}');

            prev = to;
        }

        sb.Append(']');
    }

    private void Audit(StringBuilder sb, ref Rng rng)
    {
        Comma(sb);
        sb.Append('{');
        Key(sb, "diffs");
        sb.Append('[');
        int n = rng.Range(_spec.AuditEntries);
        for (int i = 0; i < n; i++)
        {
            Comma(sb);
            sb.Append('{');
            Key(sb, "actor"); S(sb, rng.Pick(Vocab.Actors));
            Key(sb, "at"); S(sb, Iso(Settings.DataEpoch.AddMinutes(rng.Range(0, Settings.DataSpanDays * 24 * 60))));
            Key(sb, "changes");
            sb.Append('[');
            int nc = rng.Range(_spec.AuditChanges);
            for (int c = 0; c < nc; c++)
            {
                Comma(sb);
                sb.Append('{');
                Key(sb, "field"); S(sb, $"items[{rng.Range(0, 30)}].{rng.Pick(["qty", "unit_price_cents", "sku"])}");
                Key(sb, "from"); N(sb, rng.Range(1, 500));
                Key(sb, "to"); N(sb, rng.Range(1, 500));
                sb.Append('}');
            }
            sb.Append(']');
            sb.Append('}');
        }
        sb.Append(']');
        Key(sb, "revision"); N(sb, n);
        sb.Append('}');
    }

    private void Metadata(StringBuilder sb, ref Rng rng)
    {
        Comma(sb);
        sb.Append('{');

        int count = rng.Range(_spec.MetadataKeys);
        int named = Math.Min(count, Vocab.MetadataNamedKeys.Length);

        for (int i = 0; i < named; i++)
        {
            string k = Vocab.MetadataNamedKeys[i];
            Key(sb, k);
            MetadataNamedValue(sb, ref rng, k);
        }

        // Chaves extra com prefixo "x_attr_", que ordena depois de todas as nomeadas:
        // a ordem alfabetica fica garantida sem reordenacao em tempo de execucao.
        int extra = count - named;
        for (int i = 0; i < extra; i++)
        {
            Key(sb, $"x_attr_{i:D3}");
            if (_spec.NestedMetadata && i % 5 == 0)
            {
                Comma(sb);
                sb.Append('{');
                Key(sb, "n"); N(sb, rng.Range(0, 100_000));
                Key(sb, "s"); S(sb, rng.Pick(Vocab.AttributeValues));
                sb.Append('}');
            }
            else
            {
                S(sb, $"v_{rng.NextUInt64():x8}");
            }
        }

        sb.Append('}');
    }

    private static void MetadataNamedValue(StringBuilder sb, ref Rng rng, string key)
    {
        switch (key)
        {
            case "ab_bucket": S(sb, $"b{rng.Range(0, 9)}"); break;
            case "app_version": S(sb, $"{rng.Range(7, 9)}.{rng.Range(0, 20)}.{rng.Range(0, 9)}"); break;
            case "campaign_id": S(sb, $"cmp_{rng.Range(1000, 9999)}"); break;
            case "checkout_ms": N(sb, rng.Range(400, 90_000)); break;
            case "client_tz": S(sb, rng.Pick(["America/Sao_Paulo", "America/Manaus", "America/Recife"])); break;
            case "device_model": S(sb, rng.Pick(Vocab.DeviceModels)); break;
            case "experiment": S(sb, rng.Pick(Vocab.Experiments)); break;
            case "ip_hash": S(sb, $"{rng.NextUInt64():x16}"); break;
            case "locale": S(sb, rng.Pick(Vocab.Locales)); break;
            case "os": S(sb, rng.Pick(Vocab.OperatingSystems)); break;
            case "payment_method": S(sb, rng.Pick(Vocab.PaymentMethods)); break;
            case "referrer": S(sb, rng.Pick(Vocab.Referrers)); break;
            case "risk_score": N(sb, rng.Range(0, 1000)); break;
            case "session_id": S(sb, $"sess_{rng.NextUInt64():x12}"); break;
            case "store_id": S(sb, rng.Pick(Vocab.StoreIds)); break;
            case "utm_campaign": S(sb, rng.Pick(["q1_reativacao", "always_on", "black_dezembro", "lancamento"])); break;
            case "utm_medium": S(sb, rng.Pick(Vocab.UtmMediums)); break;
            case "utm_source": S(sb, rng.Pick(Vocab.UtmSources)); break;
            case "visitor_id": S(sb, $"vis_{rng.NextUInt64():x12}"); break;
            case "warehouse_hint": S(sb, rng.Pick(Vocab.WarehouseCodes)); break;
            default: S(sb, "na"); break;
        }
    }

    private void Shipping(StringBuilder sb, ref Rng rng, DateTime created)
    {
        Comma(sb);
        sb.Append('{');
        Key(sb, "carrier"); S(sb, rng.Pick(Vocab.Carriers));
        Key(sb, "cost_cents"); N(sb, rng.Range(0, 4_500));
        Key(sb, "eta_days"); N(sb, rng.Range(1, 21));
        Key(sb, "method"); S(sb, rng.Pick(Vocab.ShippingMethods));

        if (_spec.TrackingEvents.Max > 0)
        {
            Key(sb, "tracking");
            sb.Append('{');
            Key(sb, "code"); S(sb, $"BR{rng.Range(100_000_000, 999_999_999)}BR");
            Key(sb, "events");
            sb.Append('[');
            int n = rng.Range(_spec.TrackingEvents);
            DateTime at = created;
            for (int i = 0; i < n; i++)
            {
                at = at.AddHours(rng.Range(1, 40));
                var (city, state) = rng.Pick(Vocab.HotCities);
                Comma(sb);
                sb.Append('{');
                Key(sb, "at"); S(sb, Iso(at));
                Key(sb, "location");
                if (_spec.Level == Complexity.L3)
                {
                    sb.Append('{');
                    Key(sb, "city"); S(sb, city);
                    Key(sb, "state"); S(sb, state);
                    sb.Append('}');
                }
                else
                {
                    S(sb, $"{city}/{state}");
                }
                Key(sb, "status"); S(sb, rng.Pick(Vocab.TrackingStatuses));
                sb.Append('}');
            }
            sb.Append(']');
            sb.Append('}');
        }

        Key(sb, "weight_grams"); N(sb, rng.Range(80, 24_000));

        sb.Append('}');
    }

    private void Tags(StringBuilder sb, ref Rng rng)
    {
        sb.Append('[');

        // QUENTES: 3-5 em todos os niveis, sobre o mesmo vocabulario de 16. E o que
        // mantem a seletividade da Q4 constante ao longo do eixo de complexidade.
        foreach (int i in rng.DistinctSorted(rng.Range(Settings.HotTags), Vocab.HotTags.Length))
            S(sb, Vocab.HotTags[i]);

        // FRIAS: enchimento, vocabulario disjunto, nenhuma consulta filtra.
        if (_spec.PadTags.Max > 0)
            foreach (int i in rng.DistinctSorted(rng.Range(_spec.PadTags), Vocab.ColdTags.Length))
                S(sb, Vocab.ColdTags[i]);

        sb.Append(']');
    }

    private static void Notes(StringBuilder sb, ref Rng rng, int len)
    {
        Key(sb, "notes");
        sb.Append('"');
        int written = 0;
        while (written < len)
        {
            string frag = rng.Pick(Vocab.NotesFragments);
            int take = Math.Min(frag.Length, len - written);
            sb.Append(frag, 0, take);
            written += take;
            if (written < len) { sb.Append(' '); written++; }
        }
        sb.Append('"');
    }

    // ---- emissao de JSON -----------------------------------------------------
    // Conteudo e ASCII sem aspas nem barra invertida (garantido por teste), entao
    // nenhum escape e necessario e a emissao e uma concatenacao direta.

    /// Separador, se e so se o caractere anterior o exigir.
    private static void Comma(StringBuilder sb)
    {
        if (sb.Length > 0 && sb[^1] is not ('{' or '[' or ',' or ':')) sb.Append(',');
    }

    private static void TrimTrailingComma(StringBuilder sb)
    {
        if (sb.Length > 0 && sb[^1] == ',') sb.Length--;
    }

    private static void Key(StringBuilder sb, string name)
    {
        Comma(sb);
        sb.Append('"').Append(name).Append("\":");
    }

    private static void S(StringBuilder sb, string v)
    {
        Comma(sb);
        sb.Append('"').Append(v).Append('"');
    }

    private static void N(StringBuilder sb, long v)
    {
        Comma(sb);
        sb.Append(v);
    }

    private static void B(StringBuilder sb, bool v)
    {
        Comma(sb);
        sb.Append(v ? "true" : "false");
    }

    private static string Iso(DateTime t) => t.ToString("yyyy-MM-ddTHH:mm:ss.fff") + "Z";
}
