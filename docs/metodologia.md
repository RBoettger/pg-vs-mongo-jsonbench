# Metodologia

Como as medições são feitas, e por que de cada jeito. Quem quiser só a lista de
parâmetros iguais dos dois lados deve ler [paridade.md](paridade.md); quem quiser
saber onde este trabalho pode estar errado, [ameacas-a-validade.md](ameacas-a-validade.md).

---

## 1. O problema que o desenho resolve

Dois requisitos governam o projeto, e nenhum deles é o benchmark em si.

**Paridade de configuração.** Nenhum SGBD pode ganhar ou perder por configuração
desigual ou ausente. O risco é concreto: num container de 4 GB, o MongoDB 8
dimensiona o cache do WiredTiger por padrão em ~1,5 GB, enquanto o
`shared_buffers` padrão do PostgreSQL é **128 MB** — vantagem de 12× para o Mongo
só por aceitar os defaults.

**Medir apenas os SGBDs.** Um `Stopwatch` em volta de `InsertMany()` mede
serialização para BSON, syscalls de socket, travessia da bridge do Docker e parse
de resposta — e Npgsql e MongoDB.Driver pagam custos *diferentes* nessas etapas.
Num lookup pontual de ~60 µs de engine, o overhead de cliente pode ser a maior
parte do número.

---

## 2. Os quatro níveis de medição

| Nível | Instrumento | Papel |
|---|---|---|
| **A** | `pg_stat_statements` + `pg_stat_io` · `$collStats.latencyStats` + `serverStatus().wiredTiger` | **primária** |
| **B** | `EXPLAIN (ANALYZE, BUFFERS)` · `explain("executionStats")` | diagnóstico, em passagem separada |
| **C** | cgroup v2 do container do SGBD | a mais robusta: imune a throttling térmico |
| **D** | `Stopwatch` no cliente | **secundário**, nunca manchete |

Os contadores do Nível A vivem **dentro do processo do servidor**: snapshot antes
e depois de cada fase medida, e o delta é o resultado. Como o container é
recriado por célula, os contadores nascem zerados e não há resíduo de execução
anterior.

### 2.1 A correção que o desenho sofreu durante a implementação

O plano original dizia que o tempo de engine de um lote era a soma das entradas
de `INSERT` e `COMMIT` no `pg_stat_statements`. **Isso está errado, e o erro
favorecia o PostgreSQL.**

Para um `COMMIT`, o `ProcessUtility` apenas marca o estado da transação como
`TBLOCK_END`. O commit de fato acontece em `CommitTransactionCommand()`, chamado
por `finish_xact_command()` **depois** que o hook do `pg_stat_statements` já parou
o cronômetro — e o `XLogFlush()`, que é o fsync, está lá dentro.

> **O custo de durabilidade do PostgreSQL não aparece em nenhuma entrada do
> `pg_stat_statements`.** É tempo morto entre statements.

No MongoDB, a espera de journal do `j:true` ocorre *dentro* do comando de insert e
já está contabilizada em `latencyStats.writes`. Somar `INSERT` + `COMMIT` daria ao
PostgreSQL um número que exclui o fsync contra um número do Mongo que o inclui.

**Desenho corrigido: decompor os dois lados em trabalho + espera de durabilidade.**

| | PostgreSQL 18 | MongoDB 8 |
|---|---|---|
| **Trabalho de engine** | `pg_stat_statements.total_exec_time` | `latencyStats.writes.latency` − espera de journal |
| **Espera de durabilidade** | `pg_stat_io` com `object='wal'`, `context='normal'`, `backend_type='client backend'`: `fsync_time` + `write_time` | `wiredTiger.log`: `"log sync time duration (usecs)"` |
| **Planejamento** | `pg_stat_statements.total_plan_time` (`track_planning = on`) | já dentro do `opLatencies` |
| **Total** | soma dos três | `latencyStats.writes.latency` |

O **planejamento entra no total**. No PostgreSQL ele vem num contador à parte e é
somado pelo relatório (`plan_us_per_op` no CSV, já incluído em `engine_us_per_op`);
no MongoDB o `opLatencies` já o conta. Sem essa soma o PostgreSQL apareceria mais
rápido do que é, contra um número do Mongo que inclui o planejamento.

Três ganhos sobre o desenho original:

1. **É simétrico.** Os dois lados saem de contadores nativos e sempre-ligados.
2. **Tem conferência cruzada.** No Mongo, trabalho + espera fecham com
   `latencyStats.writes.latency` *por construção* (o trabalho é derivado). A
   conferência real é o que se faz quando o trabalho derivado dá negativo — ver a
   ressalva abaixo.
3. **Separa o que o leitor quer separar.** "Qual engine faz mais trabalho por
   documento" e "qual engine espera mais pelo disco" são perguntas diferentes, e a
   segunda depende muito mais do hardware.

No PostgreSQL 18 a cronometragem de I/O de WAL vive em `pg_stat_io`: as colunas
`wal_write_time`/`wal_sync_time` saíram do `pg_stat_wal`. Quem liga o cronômetro é
`track_wal_io_timing` — **não** `track_io_timing`, que cuida só dos arquivos de
dados. É por isso que ele está **ligado**: sem ele o `pg_stat_io` *conta* os fsyncs
mas devolve `fsync_time = 0`, e a comparação ficaria injusta *com o MongoDB*. A
objeção conhecida ao overhead é que a cronometragem roda sob o `WALWriteLock`,
contendido; com **um cliente** não há contenção.

> **Correção de uma afirmação anterior.** Uma versão deste documento dizia que o
> `track_wal_io_timing` tinha sido removido no PostgreSQL 18 (commit 2421e9a51) e
> que `track_io_timing` o substituía. Estava errado: o parâmetro existe no 18 e é
> ele que importa. O erro só apareceu na primeira medição real, que mostrou
> `wal_fsyncs.client backend = 13` ao lado de `wal_fsync_ms = 0`.

#### Ressalva: a divisão não é igualmente confiável nos dois lados

**No PostgreSQL a atribuição é exata.** O `pg_stat_io` separa por `backend_type`:
os fsyncs dos *nossos* commits (`client backend`) ficam à parte do trabalho do
`walwriter` e do `checkpointer`. Medido em L3: 67 fsyncs do client backend
(2 678 ms) e 15 do walwriter (426 ms, fora da conta).

**No MongoDB não é.** O contador `log sync time duration` do WiredTiger é **global
entre as threads**: inclui o flusher de journal em segundo plano e as trocas de
arquivo de journal, não só o `j:true` dos nossos inserts. Medido (10k documentos):

Com os documentos maiores de um desenho anterior (lotes de 1 000, 500 e 200) isso
apareceu de forma grosseira: 1,20, 1,45 e 1,64 syncs por lote, e em L3 a razão sync ÷
latência chegou a **103 %** — o sync "gastava" mais tempo que o comando inteiro, e o
trabalho derivado (total − sync) dava **negativo**. Repetindo as *mesmas* células, a
razão foi de 57 % para **116 %** em L1 e de 103 % para **208 %** em L3.

**Na configuração publicada o contador se comportou de forma consistente**, o que não
anula a ressalva, mas delimita onde ela mordeu. Nas 54 células de escrita das três
passagens:

| | syncs por operação (esperado: 1) | sync ÷ latência total |
|---|---|---|
| W1, inserção unitária | 1,00 | 89 % a 93 % |
| W2, lote de 50 | 1,00 | 59 % a 75 % |

Nenhuma célula passou de 100 %, e o trabalho derivado nunca deu negativo. Uma primeira versão deste documento tratava o excesso como "limite"
(durabilidade ≤, trabalho ≥) com um aviso acima de 15 %; os dados daquele desenho
desmentiram isso — com a margem indo de ~3 % a 108 % na mesma célula, nenhum limiar
separava "normal" de "anormal".

**O que se faz:** o **total** (`latencyStats.writes`) é exato e é o que se compara.
Como o contador de sync do MongoDB **não é atribuível por construção**, o relatório
não arrisca a divisão para ele: tabelas mostram `n/d` e a figura mostra uma barra
única com o total. O PostgreSQL mantém a divisão, porque lá ela é exata.

Essa é uma escolha conservadora do relatório, e não uma afirmação de que o número do
MongoDB seja inútil: nesta rodada ele foi consistente (tabela acima), e por isso o
artigo que a analisa cita a espera de journal do MongoDB, sempre ao lado da ressalva
de que o contador é global.
Os brutos ficam nos dados (`log_sync_us`, `lat_writes_us`, e `durability_capped_us`
com o quanto o trabalho derivado foi cortado em zero), para diagnóstico.

**Consequência para a leitura:** a afirmação sólida é sobre o **total por lote**. Não
se pode dizer quanto do tempo do Mongo é trabalho e quanto é espera de disco. A
conversão do JSON (jsonb no servidor, BSON no driver) é parte do que cada SGBD faz e já
está no total do Nível A; é uma fronteira de medição, não uma desigualdade. Medir a divisão no Mongo
exigiria um controle com `j:false` (e, no PostgreSQL, `synchronous_commit=off`): a
diferença entre os totais isolaria a espera — fica como extensão possível.

Uma imprecisão menor do lado do PostgreSQL: o `write_time` do client backend pode
se sobrepor ao `total_exec_time` quando o próprio backend escreve WAL durante o
statement (buffer cheio). Medido: 52,5 ms de `write_time` contra 2 730 ms de
durabilidade em L3 — **1,9 %**, desprezível, mas declarado.

### 2.2 Escopo dos contadores

O `pg_stat_statements` registra **todo** statement, inclusive os do próprio
harness. O `pg_stat_statements_reset()` que precede a fase medida aparece como uma
entrada, e as funções `bench_*` também. Sem filtrar, o tempo de engine da célula
incluiria o custo de medir. Por isso o adapter filtra por escopo:

- **Insert:** `query LIKE 'INSERT INTO docs%' OR query LIKE 'COPY docs%'`
- **Query:** exclui `%pg_stat%`, `%bench_%`, `CHECKPOINT`, `EXPLAIN`, `SET`,
  `BEGIN`, `COMMIT`

No MongoDB a fonte é o `opLatencies` do `serverStatus`, que separa
`reads`/`writes`/`commands` nativamente. O escopo de leitura é **só `reads`**: `find`,
`getMore` e `aggregate` caem todos ali. O `commands` fica de fora de propósito, porque
é onde caem o próprio `serverStatus` e os outros comandos da instrumentação — assim a
instrumentação **não contamina** o que se mede, e a conferência de contagem é exata
nas duas engines.

#### Por que não `$collStats.latencyStats`

Era a fonte do projeto original, e **estava errada para agregações**. Medido no
MongoDB 8.3.18, em 100 000 documentos:

| operação | relógio | `$collStats.latencyStats` | `serverStatus().opLatencies` |
|---|---|---|---|
| `find` com varredura | 91 ms | 87 960 µs | 88 064 µs |
| `aggregate` `$match`+`$count` | 30 ms | **154 µs** | **27 741 µs** |
| `aggregate` `$group` | 33 ms | **154 µs** | **30 676 µs** |
| comando `count` | 37 ms | 34 120 µs | 34 248 µs |

O `explain` confirma que o servidor gastou 30 ms examinando 100 000 documentos. O
`latencyStats` **sub-registra agregações** (154 µs para 30 ms), e sete das dez
consultas do catálogo são agregações: com ele o Mongo aparecia **~2 000× mais
rápido** que o PostgreSQL numa varredura completa, em números que o portão de
correção dizia serem de resultados idênticos. O erro só apareceu ao olhar a ordem de
grandeza dos tempos (constantes em ~150–200 µs de 10k para 100k documentos).

> **Correção.** A versão anterior desta seção dizia que o escopo de leitura somava
> `reads + commands` porque "`aggregate` é um comando de banco e cai em `commands`".
> Isso nunca foi verdade: o `aggregate` cai em `reads` nas duas fontes.

Para que isso não passe de novo, o runner confere **Nível A × Nível D** em toda
consulta de resultado minúsculo (`Count` e `Aggregate`): se o servidor registra
uma fração ridícula do que o cliente mediu (diferença > 2 ms e servidor < 50 % do
cliente), a célula leva um aviso de que o contador não está registrando a execução.

### 2.3 Nível C: por que o harness lê o cgroup, e não o orquestrador

Seria mais simples o `run-all.sh` tirar o snapshot antes e depois de chamar o
harness. Mas isso englobaria a **carga de setup**, que roda sem instrumentação por
decisão de desenho e move N documentos. O delta precisa cercar exatamente a fase
medida, e só quem está dentro dela sabe quando ela começa.

Há uma complicação de ambiente: no Docker Desktop com WSL2 os containers rodam no
namespace da distro `docker-desktop`, e o `/sys/fs/cgroup` da distro do usuário
(systemd: `init.scope`, `system.slice`, `user.slice`) **não** contém os cgroups deles.

> **Correção de uma hipótese anterior.** Esta seção dizia que um bind mount de
> `/sys/fs/cgroup` resolveria o problema, "porque o bind mount é resolvido pelo
> daemon". Estava errado: a fonte do bind é mapeada para a distro do usuário, e o
> `/hostcgroup` dentro do harness mostrava a hierarquia do systemd, sem nenhum
> container. O Nível C inteiro saiu "não medido" na primeira rodada real.

A solução é rodar o harness com `cgroup: host` no compose: ele enxerga o namespace
de cgroup do host, onde o container do banco aparece em `/sys/fs/cgroup/docker/<id>`
(verificado, com `cpu.stat`, `io.stat`, `memory.current` e `memory.peak` legíveis).
O orquestrador passa o **id do container** e o harness **procura** o diretório, o
que também cobre as duas convenções de layout (`docker/<id>` com cgroupfs,
`system.slice/docker-<id>.scope` com systemd) sem precisar detectar o driver. Se o
diretório não for achado, a célula leva um **aviso** — antes o Nível C falhava em
silêncio.

### 2.4 Nível D e o controle de GC

Pausas de coletor sujam as caudas de latência. Mitigação em quatro frentes, e a
quarta é o que torna o problema auditável em vez de invisível:

- GC **workstation, não concorrente** (`ServerGarbageCollection=false`,
  `ConcurrentGarbageCollection=false`).
- **Zero alocação nos laços quentes:** `NpgsqlCommand`, parâmetros e buffers
  alocados uma vez e reusados; sem LINQ dentro do laço de medição.
- **Warmup** antes de cada fase medida, que serve também de aquecimento de JIT.
- **`GC.CollectionCount` e `GC.GetTotalAllocatedBytes` registrados por fase**, nos
  resultados. Se uma célula tiver cauda estranha, dá para verificar se foi GC em
  vez de especular.

Isso afeta **somente o Nível D**. Os Níveis A, B e C saem de contadores do
servidor e do cgroup, onde o GC do cliente é irrelevante por construção.

---

## 3. Protocolo de recriação da base

Granularidade: **uma base nova por grupo de carga de trabalho**. Antes de cada
célula, sem exceção:

```
docker compose down -v          # destrói o volume
docker compose up -d <engine>   # initdb / dbpath novos
aguarda healthcheck
captura a configuração efetiva + CONFERE a matriz de paridade  ← aborta se falhar
cria schema + índices (conforme o grupo)
carrega N documentos            # SETUP — sem instrumentação
ANALYZE                         # só PG, justificado na matriz
reset + snapshot dos contadores
>>> a carga de trabalho desta célula <<<
snapshot final
CHECKPOINT / fsync → leitura de tamanho
docker compose down -v
```

| Grupo | Carga | Estado inicial |
|---|---|---|
| G1 | W1 — insert unitário (20k amostras) | base carregada com N docs |
| G2a | W2 — insert em lote, índices já criados | base **vazia** |
| G2b | W2 — insert em lote, só índice de id; depois constrói os demais | base **vazia** |
| G3 | W3 — carga nativa em massa | base **vazia**, índices criados |
| G4 | Bloco de leitura Q1–Q10 | base carregada, todos os índices |

A **matriz padrão** usa três destes grupos: G1, G2a e G4. O G2b e o G3 estão
implementados e podem ser pedidos à mão (`--group g2b`, `--group g3`), mas **não
entram na matriz** e não foram usados nos resultados publicados: há um único tipo de
inserção em lote, como no artigo.

3 grupos × 3 escalas × 3 níveis × 2 engines = **54 células**, mais **6 de cache frio**
em 500k (3 níveis × 2 engines) = **60 por passagem**; com a etapa de concorrência
(seção 9), **84**. As três passagens somaram **252 células**. A escala de 1M foi
retirada por decisão do usuário, por custo de execução.

**Só um SGBD de pé por vez** — sem disputa de CPU ou de I/O. A exceção é o portão
de correção, que sobe os dois: ali não se mede tempo, só correção.

---

## 4. Inserções

Fonte única: o mesmo gerador determinístico, na mesma ordem. Como o `_id` é string
hex aleatória, a inserção é aleatória no índice nas duas engines.

### W1 — insert unitário

Um documento por round trip, autocommit no PG e `{w:1, j:true}` no Mongo: um fsync
por documento dos dois lados. 20 000 amostras contra a base já carregada, com teto
de 180 s.

A linha vai como **`string` crua** com `NpgsqlDbType.Jsonb`: o Npgsql escreve os
bytes como estão e **não** chama o `System.Text.Json`. Passar um POCO ou um
`JsonDocument` faria o driver serializar, contaminando a medição.

`cmd.Prepare()` é obrigatório para a justiça do teste: sem statement preparado o
PostgreSQL paga parse + plan a cada insert, e o Mongo não tem nada equivalente.

### W2 — insert em lote

Um `INSERT INTO docs (doc) VALUES ($1),($2),...,($n)` — **um** comando de rede
carregando o lote inteiro. Esse é o par justo do `InsertMany`, e **não** o
`NpgsqlBatch`, que envia um comando por documento em pipeline.

**Em autocommit, de propósito.** O plano previa `BEGIN`/`COMMIT` explícitos, mas um
statement solto em autocommit já é sua própria transação, com exatamente um fsync
de WAL no fim — mesma durabilidade, e sem os dois round trips extras por lote que
o `InsertMany` do Mongo não paga.

**Lote de 50 documentos nos três níveis**, um `commit` por lote, como no artigo.

| Nível | Docs/lote | Pior caso |
|---|---|---|
| L1 | 50 | ~0,2 MiB |
| L2 | 50 | ~0,3 MiB |
| L3 | 50 | ~0,5 MiB |

O pior caso usa um teto **analítico** derivado do jitter do gerador, não um máximo
medido numa amostra. O harness confere esse produto contra o `maxMessageSizeBytes`
que o servidor declara e aborta se não couber: com documentos maiores, um lote de mil
documentos passaria do limite de 48 MB de mensagem do MongoDB, o driver o dividiria
em silêncio e a paridade de "um comando de rede" morreria sem aviso.

### W3 — carga nativa em massa

`COPY ... FROM STDIN (FORMAT BINARY)` contra `mongoimport --numInsertionWorkers=1`.
Categoria **separada e rotulada**: as mecânicas não são equivalentes, e misturá-las
com W2 seria enganoso. Os dois leem o mesmo arquivo JSONL.

Verificação obrigatória: confirmar `wal_bytes > 0`. Com `wal_level = minimal`, um
`COPY` para tabela criada *na mesma transação* pularia o WAL inteiro. Nosso DDL
roda em sessão separada, então o WAL é escrito — mas isso é verificado, não
presumido.

---

## 5. Consultas

### 5.1 Contrato de tamanho de resultado

Decidido na implementação; o plano não tratava disto, e sem tratar o catálogo não
mediria o que diz medir.

Vários predicados são pouco seletivos de propósito: a Q4 casa ~25% dos documentos
e a Q6 ~30%. Devolver os documentos inteiros seria, em L3 com 500k, transferir
~8,8 GiB por execução — e a medição passaria a ser de materialização e de rede.
Pior: seria exatamente a assimetria que este projeto evita, porque Npgsql devolve
texto e MongoDB.Driver devolve BSON desserializado.

| Shape | Contrato | Por quê |
|---|---|---|
| `Count` | o predicado é avaliado por inteiro, nada é transferido | mede o **trabalho do predicado** isolado |
| `Documents` | `LIMIT` explícito (100 na Q3, 1000 na Q9), com `ORDER BY` determinístico | permite comparar checksums |
| `Aggregate` | poucas linhas por construção (6 status, 12 categorias) | mede a agregação, não o spilling |

Isto **não** esvazia o teste de detoast. Em L2/L3 o jsonb está out-of-line, e para
avaliar `doc->>'channel'` na Q10 o PostgreSQL precisa remontar e descomprimir o
documento inteiro. O `count(*)` mantém a transferência fora da medição e deixa o
custo de detoast puro.

### 5.2 O catálogo

Rode `Bench catalog` para ver as dez com o par PG/Mongo lado a lado e a
justificativa de cada uma. Em resumo:

| ID | O que mede | Shape |
|---|---|---|
| Q1 | lookup pontual por id | Documents |
| Q2 | igualdade em escalar aninhado, indexada | Count |
| Q3 | composto + range + sort + limit | Documents |
| Q4 | containment em array de strings (multikey) | Count |
| Q5 | igualdade em array de subdocumentos | Count |
| Q6 | existência de campo opcional, **sem índice nos dois lados** | Count |
| Q7 | agregação group by + count + sum | Aggregate |
| Q8 | desnormalização de array + agregação | Aggregate |
| Q9 | projeção de 4 campos — **custo de detoast** | Documents |
| Q10 | varredura completa sem índice — **custo de detoast** | Count |

Duas escolhas que merecem explicação:

**Q5 usa `doc_skus(doc)`, não um GIN sobre `doc->'items'`.** O `jsonb_path_ops`
cria uma entrada por valor-folha, e `items[]` em L3 tem ~180 folhas por documento
— 90 milhões de entradas em 500k, contra ~6,5 do `{"items.sku":1}` do Mongo. Essa
assimetria de ~28× seria criada pela escolha de índice, não pelas engines.

**Q8 agrupa por `items[].category` (12 valores), não por sku.** Por sku, L3 com 500k
daria milhões de grupos: as duas engines derramariam para disco e a consulta
mediria *spilling*, levando minutos por execução. Com 12 grupos a medição é do
custo de **desnormalizar o array**, que é o que a Q8 existe para medir — e esse
custo cresce com o nível por construção (6, 25 e 30 itens por documento).

### 5.3 Protocolo por consulta

- **Portão de correção antes de cronometrar.** As duas engines de pé ao mesmo
  tempo, mesmas consultas, mesmos parâmetros; divergência em contagem ou checksum
  reprova a rodada inteira. Isto pega deriva semântica acidental — por exemplo um
  índice de expressão do PG não usado por incompatibilidade de tipo, que
  silenciosamente viraria "o Mongo é mais rápido".
- **5 repetições de warmup descartadas, depois 30 cronometradas.**
- **Um conjunto de 30 tuplas de parâmetro, não uma.** Repetir o mesmo lookup 30
  vezes mediria uma linha completamente aquecida em cache, que é um caso
  degenerado. A seed deriva de `(Seed, nível, escala)` e **não** da engine, o que
  garante que as duas recebam a mesma sequência.
- **Checksum sobre a sequência inteira** das repetições, não sobre uma: é
  comparável entre engines e estritamente mais forte.
- **Contrato de consumo idêntico:** os dois lados fazem o parse completo e extraem
  os mesmos campos escalares. Vale só para o Nível D.
- **Cache frio:** restart do container antes de 1 repetição, só em 500k.

---

## 6. Os três níveis de complexidade

O limiar de TOAST são **2 032 bytes**. Mas cruzá-lo não manda o valor para fora da
linha: o PostgreSQL primeiro **comprime** o atributo mais largo, remede a tupla e
só então move para o TOAST. Para chegar à tabela TOAST, o tamanho **já comprimido**
precisa passar de 2 032 B.

**Correção de uma suposição anterior.** Esta seção dizia que JSON comprime 3–5×, o
que deixaria o menor nível *inline*. O servidor real mostrou outra coisa: o lz4
comprime este JSON **1,32× em L1, 1,52× em L2 e 1,71× em L3** (média das células
medidas) — a razão cresce com o tamanho do documento, porque há mais contexto
repetido para o compressor achar. Um documento de 3,3 kB vira ~2,5 kB, que ainda
passa de 2 032 B, e vai para a tabela TOAST. **Os três níveis ficam fora da linha.**

Isso é coerente com o requisito original — o menor nível ter pelo menos 2 KB para
ser atingido pelo limiar de TOAST — mas muda a leitura do eixo: ele mede a
**intensidade** de TOAST (2,00 → 2,32 → 3,01 chunks por documento), e não a presença ou
ausência dele. Não há um nível *inline* para servir de controle; o controle de
detoast é a **Q2** (indexada, o filtro não detoasta) **dentro de cada nível**.

Valores **medidos** com o gerador implementado (`Bench gen-stats`, `Bench
gen-budget`), não estimados:

| | L1 | L2 | L3 |
|---|---|---|---|
| Piso por documento | 3 000 B | 5 000 B | 8 000 B |
| mín / p50 / máx | 3 000 / 3 330 / 3 657 | 5 000 / 5 572 / 6 317 | 8 000 / 8 868 / 9 599 |
| Média (desvio) | 3 324 (162) | 5 556 (273) | 8 843 (441) |
| Folhas por documento | 104 | 190 | 304 |
| Fração de texto livre | 21,2 % | 21,2 % | 21,9 % |
| Projeção em 500k | 1,5 GiB | 2,6 GiB | 4,1 GiB |
| Regime no PostgreSQL (medido) | out-of-line, **2,00** chunks, 1,32× | out-of-line, **2,32** chunks, 1,52× | out-of-line, **3,01** chunks, 1,71× |

**Piso por documento, não média.** Se o L1 tivesse média de 3 kB com distribuição de
2 a 4 kB, parte dos documentos cairia no regime sem compressão e o nível seria
impuro. O preenchimento é conteúdo realista — nunca lixo aleatório, que é
incompressível e falsearia as razões de compressão.

### 6.1 A fração de texto livre é constante, e isso é de propósito

A primeira versão do gerador dava a `notes` 52,7 % do documento em L1, 31,9 % em L2
e 24,7 % em L3 — fração **variando com o nível**. Como linguagem natural e estrutura
JSON repetitiva comprimem em razões diferentes, a figura "razão de compressão por
nível" estaria medindo duas coisas ao mesmo tempo: a mudança de estrutura **e** a
mudança da mistura texto/estrutura.

A correção foi adicionar estrutura até a fração de texto ficar constante em ~21 %
nos três níveis. Agora o eixo de complexidade varia estrutura com a mistura fixa.

### 6.2 Invariante de seletividade

Os campos que as consultas filtram têm distribuição **idêntica** nos três níveis. O
volume extra de L2/L3 vem de campos e vocabulários **disjuntos**, que nenhuma
consulta toca (`SKUX-` contra `SKU-`, tags `pad_` contra as quentes).

Sem isso, uma tag qualquer casaria com ~25% dos documentos em L1 e ~75% em L3, e a
Q4 mediria coisas diferentes em cada nível — destruindo a comparabilidade ao longo
do eixo de complexidade. O teste `InvariantTests.SeletividadeEIdenticaNosTresNiveis`
trava isso com tolerância derivada do erro amostral.

### 6.3 Calibração verificada, não presumida

Depois da carga, `bench_toast_stats()` confere em qual regime cada nível caiu de
fato: contagem de chunks por documento e razão `pg_column_size ÷
octet_length(doc::text)`. Se um nível não caiu onde devia, os três não medem três
coisas diferentes e o eixo de complexidade perde o sentido — então o runner emite
aviso na célula em vez de deixar passar.

---

## 7. Reprodutibilidade

- **Geração em memória, sem arquivos de dataset.** 500k de documentos nos três níveis
  seriam ~85 GiB de JSONL. Com gerador determinístico e seed fixa, o N-ésimo
  documento é reproduzível sem ser armazenado. Exceção: o W3 precisa de arquivo
  real porque o `mongoimport` lê de disco; gerado por célula e apagado em seguida.
- **Escalas aninhadas:** dentro de cada nível, os documentos 1..10k são os mesmos
  de 1..500k. A escala é a única variável entre células do mesmo nível.
- **sha256 do fluxo travado por teste**, por nível. Qualquer mudança acidental no
  gerador quebra a suíte antes de contaminar um resultado.
- **PRNG próprio** (xoshiro256\*\* + splitmix64) para que a reprodutibilidade não
  dependa de detalhes internos do runtime.
- **Chaves em ordem alfabética e sem duplicatas**, porque o BSON preserva ordem e
  duplicatas e o jsonb normaliza e deduplica. Neutralizado na origem.

---

## 8. Rigor operacional

- **Runner resumável por exigência, não por conveniência:** uma passagem são 120
  células e várias horas, e nenhuma execução longa num notebook sobrevive intacta a um
  reboot. Estado em disco, resultado gravado assim que a célula termina, filtro
  `--only` para refazer células isoladas, e **passagens que acumulam**.
- **Ordem das engines randomizada por passagem.** Se o PostgreSQL rodasse sempre
  primeiro, mediria com a máquina fria e o Mongo com ela quente, em todas as
  células — viés sistemático do tamanho do throttling térmico.
- **Cooldown entre células** (20 s por padrão).
- **Estrangulamento de CPU pelo cgroup é capturado e reportado.** Com `cpus: 4.0`
  o container pode bater no teto da cota, e esse tempo parado apareceria como
  latência da engine. Acima de 2% dos períodos, a célula leva aviso.
- **CV por célula** entre passagens, com limiar de 5%. Com uma passagem só, o
  relatório **diz que não há CV** em vez de apresentar um número como se fosse
  estável.

---

## 9. Concorrência (G5)

Com um cliente, vazão de leitura é só o inverso da latência. Com N clientes simultâneos
ela passa a ser uma medida de verdade, e o fsync por commit passa a ser compartilhado
(commit em grupo), o que testa a explicação de que a vantagem do Mongo nas escritas
unitárias vem da durabilidade.

### 9.1 Desenho

| | |
|---|---|
| Clientes | 1, 4 e 16 (o container do banco tem 4 CPUs) |
| Níveis e escala | L1 e L3, 100k documentos |
| Leituras (`G5r`) | Q2 (igualdade indexada), Q4 (containment indexado), Q10 (varredura) |
| Escritas (`G5w`) | W1 (insert unitário) e W2 (insert em lote), com o mesmo lote de 50 documentos do grupo principal. O teto de bytes em voo (3,5 MB) continua armado, mas não corta nada nestes tamanhos. Ver [ameaças](ameacas-a-validade.md), seção 2.13, item 7 |
| Janela | tempo fixo por carga: Q2 e Q4 10 s, Q10 30 s, W1 15 s, W2 20 s, mais 3 s de aquecimento descartado |
| Células | 2 níveis × 2 grupos × 3 contagens de clientes × 2 engines = **24** |

Cada célula recria a base, carrega os 100k documentos sem instrumentação e roda uma janela
por carga, com contadores zerados e fotografados em volta dela. `./scripts/run-all.sh
--concurrency` acrescenta a etapa; `--concurrency --only G5` roda só ela.

### 9.2 Como se mede

- **Vazão** = operações completadas ÷ duração real da janela, até o **último término**.
  Os clientes param de *iniciar* operações no prazo, mas as em andamento terminam; cortar
  no prazo inflaria a vazão de uma varredura de segundos.
- **Um adaptador por cliente.** A conexão do Npgsql não é thread-safe, e dividi-la
  serializaria tudo e mediria a fila do cliente.
- **Todos partem juntos** (barreira), e o prazo só é calculado depois que a última thread
  está pronta.
- **Correção sob concorrência.** Antes de cada janela de leitura cada tupla de parâmetros
  roda sequencialmente e o resultado (contagem e checksum) é guardado; durante a janela, todo
  resultado tem de ser idêntico. Divergência vira aviso.
- **O servidor conta as mesmas operações** que os clientes completaram (com a folga
  proporcional às leituras internas do Mongo). É a prova de que o Nível A mede a janela.
- **Escritas:** `_id` único por operação (`zz` + cliente + época + operação, que nunca colide
  com os ids do gerador, que são hexadecimais). Ao fim, a contagem de documentos tem de bater
  com o que os clientes inseriram.

### 9.3 Validação

A **fração de CPU do próprio cliente** e o **estrangulamento do banco** são medidos por
janela. Cliente acima de 80 % dos núcleos que ele pode usar vira aviso: a vazão pode ser a
do harness. É instrumento de validação, e a fronteira da medição continua sendo o SGBD. As
limitações estão em [ameacas-a-validade.md](ameacas-a-validade.md), seção 2.13.
