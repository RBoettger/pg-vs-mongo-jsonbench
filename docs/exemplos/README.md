# Um documento de exemplo em cada nível de complexidade

Gerados pelo próprio `DocGen`, índice 0, seed `20261209`:

```bash
Bench gen-sample --level L1 --index 0
```

| arquivo | o que é |
|---|---|
| `l1-compacto.json`, `l2-compacto.json`, `l3-compacto.json` | exatamente os bytes que vão para as duas engines: uma linha, sem espaço |
| `l1-formatado.json`, `l2-formatado.json`, `l3-formatado.json` | os mesmos documentos indentados, só para leitura |

Confira com um parser que não é o que os gerou:

```bash
node scripts/validate-samples.js
```

## O que distingue os três níveis

| | L1 | L2 | L3 |
|---|---|---|---|
| bytes (este exemplo) | 2 696 | 18 826 | 74 284 |
| profundidade de objeto | 3 | 5 | 6 |
| **folhas** (valores escalares) | 86 | 665 | 2 458 |
| `items` | 5 | 27 | 30 |
| `metadata` | 29 chaves | 49 | 82 |
| `notes` | 634 B (23,5 %) | 3 740 B (19,9 %) | 21 051 B (28,3 %) |
| chaves de primeiro nível | 11 | 13 | 14 |
| regime no PostgreSQL (medido) | out-of-line, 2 chunks | out-of-line, 5 chunks | out-of-line, ~12,6 chunks |

A **contagem de folhas** é a métrica que importa mais, e não o tamanho em bytes:
é ela que decide o custo de fazer o parse de um `jsonb` e o tamanho de um índice
GIN sobre o documento inteiro. Os ~2 460 valores escalares de L3 são o motivo de a
variante indexada da Q6 (GIN `jsonb_ops` sobre `doc`) existir só em L1 — em 500k de
documentos seriam ~1,3 bilhão de entradas de índice.

## Propriedades que valem nos três níveis, de propósito

- **Chaves em ordem alfabética e sem duplicatas**, em todo nível de aninhamento.
  O `jsonb` normaliza e deduplica; o BSON preserva ordem e duplicatas. Emitir
  ordenado neutraliza a diferença na origem, então os dados são semanticamente
  idênticos nos dois lados em vez de "equivalentes".
- **ASCII puro.** Um acento viraria 2 bytes em UTF-8 e o tamanho em disco
  deixaria de bater com o comprimento da string.
- **`created_at` é string ISO-8601 UTC de comprimento fixo.** Nesse formato a
  ordem lexicográfica *é* a cronológica, então o `BETWEEN` do PostgreSQL e o
  `$gte`/`$lt` do MongoDB são semanticamente idênticos — sem dar ao Mongo um
  índice de tipo nativo que o `jsonb` não tem.
- **`total_cents` é inteiro** (centavos), evitando a assimetria entre o `double`
  do BSON e o `numeric` do `jsonb`.
- **`_id` é hex de 24 caracteres, a mesma string nas duas engines.** Sendo
  aleatório, a inserção é aleatória no índice dos dois lados: nenhuma engine ganha
  vantagem de inserção sequencial.
- **Os caminhos que as consultas percorrem existem nos três níveis, com a mesma
  seletividade**: `status`, `created_at`, `channel`, `tags`, `items[].sku`,
  `customer.address.city` e `coupon`. Em L2/L3 o `customer` ganha `addresses[]`,
  mas `address` (singular) é **preservado**, senão a Q2 mudaria de caminho e as
  consultas deixariam de ser comparáveis ao longo do eixo de complexidade.
- **Campos opcionais em ~30 % dos documentos** (`coupon`, `gift_message`,
  `shipping.tracking`). É o que torna o dado de fato semiestruturado e dá sentido
  à Q6.

O volume extra de L2 e L3 vem de vocabulário **frio e disjunto** (`SKUX-…`,
`pad_…`), que nenhuma consulta filtra. Por isso crescer o documento não muda a
seletividade de nenhuma consulta do catálogo.
