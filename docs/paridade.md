# Paridade de configuração

O requisito central do projeto: nenhum SGBD pode ganhar ou perder por configuração
desigual ou ausente.

Um dump de 400 linhas de `pg_settings` anexado ao resultado não prova nada se
ninguém o conferir. Então a matriz abaixo está **codificada em
[`Capture.cs`](../harness/Bench/Capture.cs)** e é verificada a cada célula, antes
de qualquer medição. Uma linha fora do esperado **aborta a célula**: medir sob
configuração fora da matriz produz um número que parece válido e não é.

Duas coisas são conferidas por linha:

1. **O valor é o esperado.**
2. **`source` não é `default`.**

A segunda é a que pega o erro de verdade. Um `shared_buffers` com o valor certo mas
`source='default'` significa que o arquivo de configuração não está em vigor e que
acertamos por coincidência — e na próxima linha da matriz a coincidência não se
repete.

Hoje são **32 parâmetros conferidos no PostgreSQL e 8 no MongoDB**.
`Bench catalog` imprime a contagem; `CaptureTests` prova que o conferidor pega cada
tipo de quebra, inclusive a do valor certo vindo do default.

---

## A matriz

### Recursos do container

| Dimensão | PostgreSQL 18 | MongoDB 8 | Por quê |
|---|---|---|---|
| CPU | `cpus: 4.0` | idem | imposto por cgroup, idêntico |
| RAM | `mem_limit: 4g` | idem | idem |
| Armazenamento | volume nomeado, ext4 na VM | idem | mesmo disco, mesmo filesystem |
| Conexões | `max_connections = 100` | `maxPoolSize = 100` | cliente único usa 1; a etapa de concorrência usa até 16 |
| CPU do harness | 2 CPUs (4 na etapa de concorrência) | idem | o cliente não pode ser o gargalo; é a mesma para as duas engines |

### Memória — a assimetria mais grave

| Dimensão | PostgreSQL | MongoDB | Por quê |
|---|---|---|---|
| **Cache da engine** | `shared_buffers = 1GB` | `cacheSizeGB: 1` | **o default seria 128 MB contra ~1,5 GB.** Vantagem de 12× para o Mongo só por aceitar os defaults |
| Cache de SO declarado | `effective_cache_size = 3GB` | o WT usa o page cache do SO; os mesmos 3 GB restantes | mesma memória residual |
| **Memória por estágio de consulta** | `work_mem = 100MB`, `hash_mem_multiplier = 1.0` | `internalDocumentSourceGroupMaxMemoryBytes` e `internalQueryMaxBlockingSortMemoryUsageBytes` em 100 MB | **achado durante a implementação.** O default do `work_mem` é **4 MB**: sem igualar, o PG derramaria para disco em Q7 e Q8 onde o Mongo resolve em memória. `hash_mem_multiplier = 1.0` porque o default 2.0 daria 200 MB aos nós de hash |
| **Memória de construção de índice** | `maintenance_work_mem = 512MB` | `maxIndexBuildMemoryUsageMegabytes = 512` | default seria 64 MB contra 200 MB. Com ~30M entradas de multikey/GIN em L3, decide se o build cabe em memória |

### Durabilidade

| Dimensão | PostgreSQL | MongoDB | Por quê |
|---|---|---|---|
| **Commit** | `synchronous_commit = on`, `fsync = on`, `full_page_writes = on` | writeConcern `{w:1, j:true}` | o commit só confirma após fsync do WAL/journal nos dois |
| Log de réplica | `wal_level = minimal`, `max_wal_senders = 0`, `archive_mode = off` | standalone, **sem oplog** | o default `replica` escreveria WAL extra sem contrapartida |
| **Compressão do log de escrita** | `wal_compression = lz4` | `journalCompressor = snappy` (default) | **achado durante a implementação.** O WiredTiger comprime os registros do journal (snappy). O `wal_compression` do PostgreSQL comprime **apenas as imagens de página inteira** (FPI), não o conteúdo dos registros, e o PostgreSQL não tem compressão do fluxo de WAL. Ligar o parâmetro dá ao PG toda a compressão de WAL que ele tem, mas **não fecha a diferença**: medido em L1, 3 446 B de WAL por documento contra 1 197 B de journal (2,9×). É diferença arquitetural, e é reportada, não corrigida |
| Checksums de página | `data_checksums` (on por default no PG 18) | checksum do WT (on por default) | idêntico |

### Compressão e armazenamento

| Dimensão | PostgreSQL | MongoDB | Por quê |
|---|---|---|---|
| **Compressor** | `default_toast_compression = lz4` | WiredTiger `snappy` (default) | lz4 e snappy são compressores rápidos da mesma geração, com razão e velocidade comparáveis. O `pglz` padrão é mais lento e misturaria "qualidade do algoritmo" com "qualidade da engine" |
| **Collation** | database com `LC_COLLATE=C`, `LC_CTYPE=C`, UTF-8 | comparação binária (default) | sem isso o PG faz comparação ICU/libc nos índices de string e o Mongo faz byte-wise: vale 2–3× em índice de texto |
| Prefix compression de índice | B-tree do PG (nativo) | `prefixCompression: true` (default) | ligado nos dois |

### Checkpoint — alinhados no tempo; o disparo por tamanho é verificado

| Dimensão | PostgreSQL | MongoDB |
|---|---|---|
| Intervalo | `checkpoint_timeout = 60s`, `checkpoint_completion_target = 0.9` | checkpoint do WT a cada 60 s (fixo) |
| Teto de WAL | `max_wal_size = 16GB`, `min_wal_size = 1GB` | — |

O WiredTiger é fixo em 60 s e o PG está alinhado nele.

> **Correção de uma afirmação anterior.** Esta seção dizia que em L2/L3 a paridade
> "quebra" porque o WAL total excederia o `max_wal_size`, passando o PostgreSQL a
> checkpoint **por tamanho**. Isso confundia o WAL *total* com o WAL *entre checkpoints*
> (o WAL é reciclado a cada checkpoint). O limiar de disparo **por tamanho** é aproximadamente `max_wal_size ÷ (2 + checkpoint_completion_target)` = 16 GB ÷ 2,9 ≈ **5,5 GB de WAL desde o último checkpoint**, ou seja, **~94 MB/s** sustentados em 60 s. A taxa de WAL medida na inserção em lote foi de **44 / 49 / 46 MB/s** em L1 / L2 / L3 — cerca de metade do limiar.
> Em células curtas houve **zero** checkpoints. A conclusão provável é que **os
> checkpoints seguem o tempo nas duas engines**, e não há quebra de paridade.

Isto é uma **hipótese a confirmar**, não um fato: o harness captura `pg_stat_checkpointer`
(`ckpt_timed` contra `ckpt_requested`) e os contadores de eviction do WiredTiger por
célula, e o relatório mostra o
comportamento de flush dos dois lados.

### Planner e paralelismo

| Dimensão | PostgreSQL | MongoDB | Por quê |
|---|---|---|---|
| **Custo de I/O aleatório** | `random_page_cost = 1.1`, `effective_io_concurrency = 200` | sem equivalente (não é planner por custo) | o default 4.0 pressupõe disco mecânico e faria o planner preferir seq scan onde index scan ganha: exatamente a má configuração a evitar |
| **Paralelismo intra-consulta** | `max_parallel_workers_per_gather = 0`, `max_parallel_maintenance_workers = 0` | sem paralelismo intra-consulta | com o default 2 o PG usaria até 3 processos num seq scan grande contra 1 do Mongo |
| Estatísticas | `ANALYZE` após a carga | sem equivalente | o autovacuum faria de todo modo; **não** analisar handicaparia o PG por motivo não estrutural |
| JIT | `jit = on` (default) | n/a | mantido no default; o warmup absorve o custo da primeira execução |
| Statements preparados | `cmd.Prepare()` sempre | sem parse de SQL | sem isso o PG paga parse + plan por operação sem contrapartida |

### Instrumentação

| Dimensão | PostgreSQL | MongoDB | Por quê |
|---|---|---|---|
| Contadores | `pg_stat_statements` (`track=all`, `track_planning=on`, `track_utility=on`) | `serverStatus().opLatencies` + `wiredTiger.log` nativos | sempre-ligados nos dois; nada que adicione escrita por operação |
| **Cronometragem de I/O de WAL** | `track_wal_io_timing = on` | `wiredTiger.log` (nativo) | é o que torna a espera de fsync do WAL mensurável (sem ele o `pg_stat_io` conta os fsyncs mas o tempo fica 0), e tem par nativo do outro lado. Ver [metodologia.md §2.1](metodologia.md) |
| **Profiler** | — | `operationProfiling.mode: off` | o profiler em nível 2 escreve um documento em `system.profile` por operação: carga de escrita real que o PG não paga |
| Destino dos logs | stdout | stdout | **achado durante a implementação:** um arquivo de log dentro do volume de dados entraria no `du -sb` e inflaria o custo de disco medido |
| Autenticação | **SCRAM-SHA-256** (a imagem do PostgreSQL configura `host all all all scram-sha-256`; verificado no `pg_hba.conf` ativo) | sem auth | **assimetria real, e a documentação anterior dizia "sem senha" — errado.** O handshake SCRAM acontece uma vez por conexão (uma por célula), fora de qualquer janela medida e do Nível A; não afeta os resultados, mas é um custo de conexão só do PostgreSQL |

---

## Diferenças inerentes — documentadas, não "corrigidas"

Forçar paridade aqui distorceria as engines. Estão em
[ameacas-a-validade.md](ameacas-a-validade.md) e são reportadas junto dos números:

- **Conversão do JSON.** O PostgreSQL converte texto em jsonb no servidor; o Mongo converte JSON em BSON no driver. É fronteira de medição (o processo do servidor), não desigualdade.
- **Granularidade da compressão.** O PG comprime um atributo por vez; o WT comprime
  blocos com vários documentos.
- **Acesso parcial ao documento.** Out-of-line, o PG remonta o jsonb inteiro.
- **Atomicidade do lote.** O `INSERT` multi-linha é atômico; o `insert_many` não.
- **Ordem de chaves.** Neutralizada na origem pelo gerador.

---

## Como verificar você mesmo

```powershell
docker compose --profile tools run --rm bench catalog
```

Imprime o catálogo de consultas e a contagem de linhas conferidas.

Depois de uma rodada, os dumps completos ficam em `results/config/<célula>.json` —
um por célula, com `name`, `setting`, `unit`, `source`, `boot_val` e `reset_val`
para cada parâmetro do PostgreSQL, e `getParameter` + `getCmdLineOpts` +
`serverStatus().wiredTiger` + `buildInfo` + `hostInfo` para o MongoDB.

Para conferir uma linha específica à mão:

```powershell
docker compose exec postgres psql -U bench -d bench -c "SELECT name, setting, unit, source FROM pg_settings WHERE name IN ('shared_buffers','work_mem','wal_compression','track_io_timing')"
```
