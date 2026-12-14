namespace Bench;

/// Vocabularios do gerador. Todo o conteudo e ASCII puro (sem acentos), para que
/// 1 caractere == 1 byte em UTF-8: o piso de tamanho por documento fica exato e nao
/// ha ambiguidade de codificacao entre jsonb e BSON.
///
/// A separacao QUENTE / FRIO e o que mantem a seletividade constante entre niveis:
/// as consultas filtram apenas os vocabularios quentes, cujo numero de elementos por
/// documento e identico em L1, L2 e L3. O enchimento de L2/L3 vem dos frios.
public static class Vocab
{
    // ---- QUENTE: filtrado pelas consultas -----------------------------------

    /// Q4 filtra containment aqui. 3-5 destas por documento em TODOS os niveis.
    public static readonly string[] HotTags =
    [
        "recorrente", "frete_gratis", "q1_campanha", "cupom_aplicado",
        "primeira_compra", "alto_valor", "assinatura", "presente",
        "retirada_loja", "b2b", "cliente_vip", "promo_relampago",
        "estoque_baixo", "pre_venda", "reembolso_parcial", "entrega_agendada"
    ];

    /// Q2 filtra igualdade em customer.address.city.
    public static readonly (string City, string State)[] HotCities =
    [
        ("Curitiba", "PR"), ("Sao Paulo", "SP"), ("Belo Horizonte", "MG"),
        ("Porto Alegre", "RS"), ("Salvador", "BA"), ("Recife", "PE"),
        ("Fortaleza", "CE"), ("Manaus", "AM"), ("Brasilia", "DF"),
        ("Goiania", "GO"), ("Campinas", "SP"), ("Niteroi", "RJ"),
        ("Londrina", "PR"), ("Joinville", "SC"), ("Natal", "RN"),
        ("Vitoria", "ES")
    ];

    /// Q3 e Q7 filtram e agrupam por status. Distribuicao enviesada de proposito:
    /// seletividade uniforme nao existe em dado real e esconderia o comportamento
    /// do planner do PostgreSQL.
    public static readonly string[] Statuses =
    [
        "created", "paid", "packed", "shipped", "delivered", "cancelled"
    ];

    public static readonly double[] StatusWeights = [0.10, 0.20, 0.15, 0.30, 0.20, 0.05];

    /// Q10 faz full scan filtrando por channel (sem indice nos dois lados).
    public static readonly string[] Channels =
    [
        "web", "mobile_app", "marketplace", "telefone", "whatsapp", "parceiro_b2b"
    ];

    /// SKU do espaco QUENTE, o unico que a Q5 filtra.
    /// 4-8 por documento em TODOS os niveis, sobre Settings.HotSkuSpace valores.
    public static string HotSku(int n) => $"SKU-{n:D5}-{SkuSuffix[n % SkuSuffix.Length]}";

    /// SKU do espaco FRIO, usado apenas como enchimento em L2/L3. Espaco grande o
    /// bastante para que nenhum SKU frio tenha seletividade comparavel a um quente.
    public static string ColdSku(int n) => $"SKUX-{n:D7}";

    /// Tags FRIAS, enchimento de L2/L3. Disjuntas de HotTags.
    public static readonly string[] ColdTags =
    [
        "pad_logistica_a", "pad_logistica_b", "pad_fiscal_a", "pad_fiscal_b",
        "pad_marketing_a", "pad_marketing_b", "pad_atendimento_a", "pad_atendimento_b",
        "pad_financeiro_a", "pad_financeiro_b", "pad_estoque_a", "pad_estoque_b",
        "pad_canal_a", "pad_canal_b", "pad_parceiro_a", "pad_parceiro_b",
        "pad_auditoria_a", "pad_auditoria_b", "pad_sla_a", "pad_sla_b",
        "pad_devolucao_a", "pad_devolucao_b", "pad_garantia_a", "pad_garantia_b"
    ];

    // ---- Conteudo nao filtrado ----------------------------------------------

    private static readonly string[] SkuSuffix = ["GR", "BL", "RD", "WH", "BK", "YL", "GN", "OR"];

    /// Nome do produto. Texto curto e repetitivo, como em catalogo real: compressivel
    /// de forma parecida nos dois SGBDs, e presente nos tres niveis.
    public static readonly string[] ProductNouns =
    [
        "Fone Bluetooth", "Cafeteira Expresso", "Monitor LED", "Teclado Mecanico",
        "Mouse Optico", "Panela de Pressao", "Liquidificador", "Ventilador de Mesa",
        "Smartwatch", "Carregador Turbo", "Caixa de Som", "Webcam HD",
        "Luminaria LED", "Jogo de Lencol", "Mochila Executiva", "Garrafa Termica",
        "Cadeira Gamer", "Impressora Laser", "Roteador Dual Band", "Aspirador Vertical",
        "Air Fryer", "Secador de Cabelo", "Tablet", "Suporte Articulado",
    ];

    public static readonly string[] ProductQualifiers =
    [
        "Compacto", "Premium", "Pro", "Plus", "Max", "Slim", "Smart", "Essencial",
        "Duo", "Turbo", "Classic", "Ultra",
    ];

    public static readonly string[] ShippingMethods =
    [
        "economico", "padrao", "expresso", "retirada_loja", "same_day", "agendado",
    ];

    public static readonly string[] ItemCategories =
    [
        "eletronicos", "acessorios", "casa", "cozinha", "infantil", "moda",
        "esporte", "livros", "beleza", "automotivo", "pet", "jardim"
    ];

    public static readonly string[] Tiers = ["bronze", "prata", "ouro", "platina", "diamante"];

    public static readonly string[] Carriers =
    [
        "correios_sedex", "correios_pac", "jadlog", "loggi", "azul_cargo", "total_express"
    ];

    public static readonly string[] PaymentMethods =
    [
        "pix", "cartao_credito", "cartao_debito", "boleto", "vale_presente", "carteira_digital"
    ];

    public static readonly string[] CouponKinds = ["percent", "fixo", "frete", "cashback"];

    public static readonly string[] CouponCodes =
    [
        "PRIMAVERA15", "VERAO20", "OUTONO10", "INVERNO25", "VOLTOU30",
        "FRETEZERO", "BEMVINDO12", "ANIVERSARIO", "BLACKDEZ", "CASHBACK5"
    ];

    public static readonly string[] FirstNames =
    [
        "Marina", "Rafael", "Camila", "Bruno", "Leticia", "Thiago", "Juliana",
        "Gustavo", "Patricia", "Eduardo", "Fernanda", "Rodrigo", "Aline",
        "Marcelo", "Beatriz", "Felipe", "Carolina", "Vinicius", "Natalia", "Andre"
    ];

    public static readonly string[] Surnames =
    [
        "Albuquerque", "Tavares", "Moreira", "Nogueira", "Cavalcanti", "Rezende",
        "Bittencourt", "Siqueira", "Vasconcelos", "Monteiro", "Figueiredo",
        "Carvalho", "Antunes", "Fontoura", "Peixoto", "Guimaraes"
    ];

    public static readonly string[] Referrers =
    [
        "organic_search", "paid_search", "email_campanha", "social_organico",
        "social_pago", "direto", "afiliado", "push_notification"
    ];

    public static readonly string[] OperatingSystems =
    [
        "Android 14", "Android 15", "iOS 17", "iOS 18", "Windows 11", "macOS 15"
    ];

    public static readonly string[] DeviceModels =
    [
        "Moto G84", "Galaxy A55", "iPhone 15", "Redmi Note 13", "Galaxy S24",
        "iPhone 14", "Moto Edge 50", "Desktop Chrome"
    ];

    public static readonly string[] Locales = ["pt-BR", "en-US", "es-AR"];

    public static readonly string[] Actors =
    [
        "system", "operador_4471", "operador_1180", "operador_9032",
        "robo_fiscal", "robo_estoque", "atendimento_n1", "atendimento_n2"
    ];

    public static readonly string[] HistoryReasons =
    [
        "checkout", "pagamento_aprovado", "separacao_iniciada", "nota_emitida",
        "coleta_transportadora", "em_transito", "saiu_para_entrega", "entregue",
        "tentativa_falha", "reagendado", "cancelado_cliente", "cancelado_antifraude"
    ];

    public static readonly string[] TrackingStatuses =
    [
        "postado", "em_transito", "chegou_unidade", "saiu_para_entrega",
        "entregue", "destinatario_ausente", "aguardando_retirada"
    ];

    public static readonly string[] WarehouseCodes =
    [
        "CD-SP-01", "CD-SP-02", "CD-PR-01", "CD-MG-01", "CD-PE-01", "CD-RS-01"
    ];

    public static readonly string[] Regions =
    [
        "Sudeste", "Sul", "Nordeste", "Norte", "Centro-Oeste"
    ];

    public static readonly string[] RegionCodes = ["SE", "S", "NE", "N", "CO"];

    public static readonly string[] PriceSources = ["tabela", "promocao", "contrato", "leilao"];

    public static readonly string[] ContactKinds = ["email", "telefone", "whatsapp", "push_token"];

    public static readonly string[] AddressKinds = ["shipping", "billing", "alternativo", "comercial"];

    public static readonly string[] AttributeKeys =
    [
        "acabamento", "capacidade", "color", "garantia_meses", "material",
        "origem", "peso_g", "tamanho", "tensao", "voltage"
    ];

    public static readonly string[] AttributeValues =
    [
        "grafite", "220V", "110V", "inox", "nacional", "importado", "P", "M", "G",
        "fosco", "brilhante", "1200", "24", "12", "500", "azul", "preto", "branco"
    ];

    /// Chaves nomeadas de `metadata`, JA EM ORDEM ALFABETICA. As chaves extra usam o
    /// prefixo `x_attr_` justamente para ordenar depois de todas estas sem precisar
    /// reordenar nada em tempo de execucao.
    public static readonly string[] MetadataNamedKeys =
    [
        "ab_bucket", "app_version", "campaign_id", "checkout_ms", "client_tz",
        "device_model", "experiment", "ip_hash", "locale", "os", "payment_method",
        "referrer", "risk_score", "session_id", "store_id", "utm_campaign",
        "utm_medium", "utm_source", "visitor_id", "warehouse_hint"
    ];

    public static readonly string[] StoreIds =
    [
        "loja_sp_01", "loja_sp_04", "loja_pr_02", "loja_mg_01", "loja_rs_03", "online"
    ];

    public static readonly string[] Experiments =
    [
        "checkout_v3", "frete_dinamico", "recomendacao_b", "busca_semantica", "none"
    ];

    public static readonly string[] UtmMediums = ["cpc", "organic", "email", "social", "referral"];

    public static readonly string[] UtmSources = ["google", "meta", "tiktok", "newsletter", "parceiro"];

    /// Corpus de `notes`. Texto livre realista em portugues sem acentos: compressivel
    /// como linguagem natural, o que mantem as razoes de compressao do lz4 e do snappy
    /// representativas. Enchimento aleatorio seria incompressivel e falsearia tudo.
    public static readonly string[] NotesFragments =
    [
        "Cliente solicitou embalagem reforcada e entrega no periodo da tarde.",
        "Produto fragil, favor sinalizar a caixa com etiqueta de cuidado.",
        "Endereco de entrega em condominio, deixar na portaria se ausente.",
        "Pedido com pagamento aprovado apos revisao manual do antifraude.",
        "Separacao parcial: um item saiu de outro centro de distribuicao.",
        "Cliente informou que o telefone de contato mudou recentemente.",
        "Nota fiscal precisa sair no CNPJ informado no cadastro comercial.",
        "Houve tentativa de entrega sem sucesso, destinatario ausente no local.",
        "Reagendamento solicitado pelo cliente via atendimento telefonico.",
        "Item de pre-venda com previsao de disponibilidade para o mes seguinte.",
        "Cupom aplicado manualmente pelo atendimento apos falha no checkout.",
        "Frete recalculado por mudanca de CEP depois da confirmacao do pedido.",
        "Cliente recorrente com historico de compras sem nenhuma ocorrencia.",
        "Observacao interna: verificar disponibilidade antes de confirmar prazo.",
        "Pedido elegivel para retirada em loja, cliente optou por entrega.",
        "Transportadora relatou avaria na embalagem externa durante o transporte.",
        "Substituicao de item por indisponibilidade, variante equivalente enviada.",
        "Cliente pediu que a nota fiscal fosse enviada por email separadamente.",
        "Entrega agendada para o proximo dia util conforme preferencia do cliente.",
        "Pagamento via pix confirmado em menos de um minuto apos o checkout.",
        "Divergencia de peso detectada na conferencia, recontagem realizada.",
        "Pedido consolidado com outro do mesmo cliente para reduzir frete.",
        "Atendimento registrou duvida sobre compatibilidade entre dois itens.",
        "Cliente relatou dificuldade de navegacao no aplicativo durante a compra.",
        "Devolucao parcial autorizada, aguardando coleta reversa pela transportadora.",
        "Garantia estendida oferecida no checkout e recusada pelo cliente.",
        "Item presente: solicitado embrulho sem indicacao de valor na embalagem.",
        "Historico mostra duas tentativas de pagamento recusadas antes da aprovacao.",
        "Centro de distribuicao sinalizou estoque baixo para o item principal.",
        "Pedido marcado para auditoria por valor acima da media do cliente.",
        "Cliente autorizou deixar o pacote com vizinho previamente cadastrado.",
        "Prazo de entrega ampliado por restricao de circulacao na regiao.",
        "Codigo de rastreio reemitido apos perda do volume na triagem inicial.",
        "Atendimento confirmou dados cadastrais por telefone antes do envio.",
        "Promocao relampago aplicada automaticamente durante a janela da campanha.",
        "Observacao do separador: conferir quantidade do item de maior giro.",
        "Cliente corporativo com condicao comercial negociada por contrato anual.",
        "Entrega em area de risco, transportadora exige agendamento previo.",
        "Pedido reprocessado apos falha temporaria no servico de calculo de frete.",
        "Item com restricao de transporte aereo, roteirizado por via terrestre."
    ];
}
