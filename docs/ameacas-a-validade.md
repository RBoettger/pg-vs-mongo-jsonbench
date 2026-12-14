# Ameaças à validade

Onde este trabalho pode estar errado, e o que foi feito a respeito. Uma bancada que
só publica os números em que acredita não é uma bancada: é marketing.

Está organizado por gravidade. As da seção 1 **não têm correção** e são achados
legítimos da comparação; as da 2 foram mitigadas e a mitigação é descrita; as da 3
são limitações declaradas do escopo.

---

## 1. Assimetrias estruturais sem correção possível

Forçar paridade aqui distorceria as engines. Estão declaradas no relatório, junto
dos números que elas afetam.

### 1.1 Fronteira da medição: onde cada SGBD faz a conversão do JSON

**Isto não é uma desigualdade da medição.** A questão de pesquisa compara o desempenho de
dois SGBDs, e a medição é feita **só dentro do servidor** (Nível A). A conversão do
documento é, em cada sistema, parte do que o SGBD exige do cliente:

- O **PostgreSQL** recebe o documento como **texto JSON** e converte para jsonb **no
  servidor**. É trabalho do SGBD e está dentro do tempo medido.
- O **MongoDB** recebe **BSON já codificado**; a conversão JSON → BSON é do **driver**,
  que roda no cliente e está fora do SGBD.

A comparação é, portanto, **o que cada servidor faz para armazenar e devolver o mesmo
documento**, que é exatamente o que a pergunta pede. Cada sistema coloca a conversão de um
lado diferente da fronteira por causa do seu protocolo, e a fronteira escolhida (o processo
do servidor) é a mesma para os dois.

**O que o texto deve dizer, uma vez, no método:** o resultado descreve o trabalho do SGBD, e
não o custo total de uma aplicação, que no Mongo inclui a conversão feita pelo driver. Isso é
um **limite de interpretação** (o que a medida representa), não uma ameaça à validade.

O Nível D (relógio do cliente) é mantido só como **instrumento de validação** — a conferência
A × D que pega contadores do servidor que não registram a execução —, e não como resultado.

### 1.2 Granularidade da compressão

Os algoritmos estão pareados (lz4 contra snappy, mesma geração), mas a **unidade**
comprimida não:

- O PostgreSQL comprime **um atributo jsonb por vez**.
- O WiredTiger comprime **blocos de B-tree contendo vários documentos**, e portanto
  explora redundância *entre* documentos vizinhos — chaves repetidas em documentos
  adjacentes — que o PostgreSQL não vê.

Como o gerador emite as mesmas chaves em todos os documentos, essa redundância é
substancial. **A vantagem de compressão do MongoDB neste dataset é real, e em parte
é um artefato de dados sintéticos homogêneos.** Um dataset heterogêneo de verdade
reduziria a diferença.

**O que se faz:** a razão efetiva de cada engine é reportada; o perfil opcional com
`block_compressor=none` no WiredTiger existe para isolar o efeito, desligado por
padrão.

### 1.3 Acesso parcial ao documento

Com armazenamento out-of-line, o PostgreSQL precisa remontar e descomprimir o jsonb
**inteiro** para extrair qualquer campo — não há acesso por caminho em jsonb vindo
do TOAST. O WiredTiger também descomprime o bloco, mas o documento está contíguo.

Isto não é uma ameaça à validade: é **o achado que os três níveis de complexidade
existem para expor**, e aparece nas figuras de detoast. Está listado aqui porque
quem lê o número da Q10 em L3 precisa saber que está vendo arquitetura, não
configuração.

### 1.4 Atomicidade do lote

Um `INSERT` multi-linha do PostgreSQL é uma transação atômica; um `insert_many` não
é atômico entre documentos em nenhum modo, nem com `ordered: true`. **O PostgreSQL
faz estritamente mais trabalho** pela garantia que entrega.

Usamos `ordered: false` no Mongo, que é o mais rápido dos dois modos — ou seja, a
escolha favorece o Mongo e mesmo assim é a correta, porque `ordered: true` ordenaria
sem dar atomicidade.

### 1.5 O índice `_id` do MongoDB é gratuito na construção

O `_id` do Mongo é automático e já existe quando a coleção nasce. O
`docs_id_uk ON docs ((doc->>'_id'))` do PostgreSQL precisa ser construído, e esse
tempo aparece na figura de construção de índice como **zero para o Mongo**.

Não é erro de medição: é a diferença real entre uma engine que impõe a chave
primária e outra em que ela é opcional. Reportado como zero explícito, não omitido.

---

## 2. Ameaças mitigadas

### 2.1 Throttling térmico — a mais provável de contaminar os números

Um Ryzen 5 5500U de notebook reduz a frequência sob carga sustentada. Uma passagem
leva horas. **Se o PostgreSQL rodasse sempre primeiro, mediria com a máquina fria e
o MongoDB com ela quente, em todas as células** — viés sistemático, do tamanho do
próprio efeito a medir.

**Mitigações:**
- Ordem das engines **randomizada por passagem**.
- Cooldown entre células (20 s por padrão, `BENCH_COOLDOWN`).
- **Nível C existe por causa disto.** CPU-segundos por mil documentos é imune ao
  throttling: a frequência muda o tempo de parede, não o trabalho feito.
- Estrangulamento de CPU pelo cgroup capturado por célula, e reportado acima de 2%.

**O que ainda pode contaminar:** throttling *dentro* de uma célula longa (uma
célula L3@500k leva dezenas de minutos). O Nível C continua válido; o Nível A sofre.

### 2.2 As 10 consultas compartilham a instância de G4

Cada consulta não recebe uma base nova — as dez rodam contra a mesma instância, em
sequência.

**Por que é defensável:** consulta não muta estado. A base é bit-idêntica ao longo
do bloco inteiro: sem bloat, sem crescimento de índice, sem fragmentação
diferencial. O protocolo de 5 repetições de warmup descartadas antes das 30
cronometradas neutraliza aquecimento de cache cruzado entre consultas.

**O que resta:** uma consulta que varra a tabela inteira (Q6, Q10) deixa o cache em
estado diferente do que a anterior deixou. Mitigado pelo warmup, mas não eliminado.
A ordem de execução é fixa e idêntica nas duas engines, então o efeito é o mesmo dos
dois lados.

A granularidade estrita (base nova por consulta) está **prevista, mas não implementada**
(existe só uma constante desligada em `Settings.cs`); custaria ~2× o tempo total.

### 2.3 Contadores cumulativos e atribuição

Tanto o `wiredTiger.log` quanto o `pg_stat_io` são **cumulativos desde o início do
processo**, e o `pg_stat_io` é de escopo de **cluster inteiro**, não de sessão.

**Mitigação:** o container é recriado por célula, então os contadores nascem
zerados e só a nossa carga roda neles. O filtro por
`backend_type='client backend'` separa o fsync dos nossos commits do trabalho do
checkpointer e do walwriter, que entram em linhas próprias e são reportados à parte.

**Conferência:** `pg_stat_statements.calls` tem de bater com o número de operações
emitidas, e `opLatencies.ops` idem. Divergência acima da tolerância vira aviso na
célula. Se um contador não fecha, a medição do Nível A está errada e nada mais
importa.

### 2.3.1 O MongoDB faz leituras por conta própria, e elas diluem a média

O `opLatencies.reads` conta **todas** as leituras do servidor, inclusive as internas.
Medido com o MongoDB em repouso (só `serverStatus`): **~6 leituras por 15 s**
(≈ 0,4/s, ~230 µs cada) e ~70 comandos. O PostgreSQL não tem equivalente — o
`pg_stat_statements` só vê statements de backends de cliente.

Duas consequências, e a segunda é a que importa:

1. **A conferência de contagem acusava falso positivo** (34 operações contadas contra
   30 emitidas na Q8 em 100k, que dura ~8,5 s). A folga agora é **proporcional à duração
   da janela** (`0,5/s + 1`, só para o Mongo); para o PostgreSQL é zero.
2. **O denominador do "por operação" estava errado.** Q8 em 100k:
   `(30 × 285 ms + 4 × 0,23 ms) ÷ 34 = 251 ms`, em vez de 285 ms — **−12 %**. O
   numerador quase não muda (as alheias custam centenas de µs); só o denominador. E o
   viés cresce com a escala: em 500k a janela da Q8 passa de 40 s, ~17 leituras alheias, e a
   média cairia mais da metade. Agora, depois que a conferência passa, o denominador é
   o número de operações que o **harness emitiu**, e a contagem bruta do servidor fica
   registrada em `server_ops_raw`.

**Resíduo:** o *numerador* ainda inclui a latência das leituras alheias (~230 µs cada,
~0,01 % do tempo de uma janela longa). Não é corrigido; é desprezível.

### 2.4 Instrumentação que distorce o que mede

- `EXPLAIN ANALYZE` e `explain("executionStats")` instrumentam o executor. **Rodam
  em passagem separada** (`bench explain`), nunca intercalados com cronometragem.
- O profiler do MongoDB em nível 2 escreve um documento em `system.profile` **por
  operação** — carga de escrita real que o PostgreSQL não paga. Fica **desligado**, e
  a matriz de paridade confere que está.
- `track_wal_io_timing = on` tem custo. A objeção conhecida é que a cronometragem
  roda sob o `WALWriteLock`, contendido — com **um cliente** não há contenção. E sem
  ele não há como medir a espera de fsync do PostgreSQL (o `pg_stat_io` conta os
  fsyncs mas devolve tempo zero), o que tornaria a comparação injusta *com o
  MongoDB*. O `track_io_timing`, que cuida só dos arquivos de dados, também está
  ligado, como diagnóstico, e tem o mesmo custo desprezível.
- O `pg_stat_statements` tem custo **que não foi medido neste projeto** (a ordem de
  grandeza de ~1–2 % é geral, não um resultado nosso), idêntico em todas as células do PostgreSQL. O
  par do Mongo (`opLatencies`) é passivo e custa zero — ou seja, **esta assimetria
  de overhead favorece o MongoDB** e não foi corrigida porque não há como desligar a
  instrumentação e ainda medir.

### 2.4.1 A divisão trabalho/durabilidade só é mensurável no PostgreSQL

O contador `log sync time duration` do WiredTiger é global entre threads e
superestima a espera atribuível às nossas escritas: 1,2 / 1,45 / 1,64 syncs por lote
(esperado 1) e sync ÷ latência de 57 % / 84 % / 103 % em L1 / L2 / L3 — e, repetindo
as *mesmas* células, 116 % em L1 e 208 % em L3. A margem não é estável, então a
divisão **não é mensurável** no MongoDB e o relatório mostra só o **total**, que é
exato. No PostgreSQL a atribuição é exata. Detalhes em
[metodologia.md](metodologia.md), seção 2.1.

**O que isso invalida:** qualquer afirmação do tipo "o Mongo gasta X em durabilidade
e Y em trabalho", mesmo como limite. **O que não invalida:** a comparação de total
por lote, que é a métrica primária de inserção.

**Como medir, se for preciso:** um controle com `j:false` no Mongo e
`synchronous_commit=off` no PostgreSQL; a diferença entre os totais isolaria a
espera. Está fora do escopo (só o perfil durável foi pedido).

### 2.5 Paridade de checkpoint: provavelmente não quebra, a confirmar

O WiredTiger faz checkpoint a cada 60 s, fixo. O PostgreSQL está alinhado nisso com
`checkpoint_timeout = 60s`.

**Uma versão anterior deste documento afirmava que a paridade quebrava em L2/L3**, porque
"o WAL total excederia o `max_wal_size`". Estava errado: o WAL é reciclado a cada
checkpoint, e o que importa é o WAL gerado *entre* checkpoints. O limiar de disparo **por tamanho** é aproximadamente `max_wal_size ÷ (2 + checkpoint_completion_target)` = 16 GB ÷ 2,9 ≈ **5,5 GB de WAL desde o último checkpoint**, ou seja, **~94 MB/s** sustentados em 60 s. A taxa de WAL medida na inserção em lote foi de **44 / 49 / 46 MB/s** em L1 / L2 / L3 — cerca de metade do limiar.

Em células curtas, zero checkpoints. A hipótese é que os checkpoints seguem o **tempo**
nas duas engines. **Não está confirmada para as células longas**: `pg_stat_checkpointer`
(`ckpt_timed` contra `ckpt_requested`) e os contadores de eviction do WiredTiger são
capturados por célula e devem ser conferidos no relatório. Se `ckpt_requested` for
diferente de zero em alguma célula, a paridade quebra ali e isso deve ser dito.

### 2.6 Dados sintéticos

O gerador produz documentos homogêneos: mesmas chaves, vocabulário fixo,
distribuição controlada. Dados reais são heterogêneos, têm chaves ausentes,
cardinalidade irregular e texto em idiomas variados.

**Consequências conhecidas:**
- A compressão é otimista nos dois lados, e mais no MongoDB (§1.2).
- A seletividade é exatamente a desenhada, sem as caudas longas do mundo real.
- O texto livre é gerado por composição de vocabulário, então comprime melhor que
  linguagem natural de verdade.

**O que se faz:** a fração de texto livre é mantida constante em ~23% nos três
níveis — não por realismo, mas porque uma fração *variável* faria a figura de
compressão por nível medir duas variáveis ao mesmo tempo (ver
[metodologia.md §6.1](metodologia.md)).

### 2.7 Escolha de índice como fonte de viés

Um GIN `jsonb_path_ops` sobre `doc->'items'` indexaria **uma entrada por
valor-folha** — ~180 por documento em L3, contra ~6,5 do `{"items.sku":1}` do
Mongo. Uma assimetria de ~28× em tamanho e tempo de construção, criada **pela
escolha de índice, não pelas engines**.

**Mitigação:** a função `doc_skus(doc)` IMMUTABLE extrai só os SKUs, e o GIN indexa
`text[]`. Os dois lados ficam com o mesmo número de entradas por documento (~6 em L1,
~6,5 em L2 e L3). O harness **confere**
a contagem de entradas dos dois lados e reclama se divergirem mais de 2%.

A variante indexada da Q6 (GIN `jsonb_ops` sobre o documento inteiro) seria de ~152
milhões de entradas em L3@500k (304 folhas por documento), contra ~52 milhões em L1.
**Fica restrita a L1**, e o relatório diz por quê.

### 2.8 Pausas de GC no cliente

Afetam **somente o Nível D**. Mitigação em quatro frentes, sendo a quarta a que
torna o problema auditável: GC workstation não concorrente; zero alocação nos laços
quentes; warmup antes de cada fase; e `GC.CollectionCount` + `GetTotalAllocatedBytes`
**registrados por fase**, para que uma cauda estranha possa ser verificada em vez de
especulada.

---

### 2.9 Paridade nominal não é paridade efetiva

Os valores de configuração são iguais; o efeito prático nem sempre é. Cada item abaixo
é uma assimetria conhecida, e a direção do viés está indicada.

| # | Assimetria | Favorece | Verificado? |
|---|---|---|---|
| 1 | **Cache efetivo.** O `shared_buffers` guarda as páginas como estão no disco (TOAST já comprimido, até 3,15× em L3); o cache do WiredTiger guarda páginas **descomprimidas**. O mesmo "1 GB" cobre mais documentos no PostgreSQL. | PostgreSQL | raciocínio de arquitetura; efeito não medido |
| 2 | **I/O assíncrono e ajuste para SSD.** `io_method = worker` (3 workers) e `effective_io_concurrency = 200` dão ao PostgreSQL leitura antecipada; o Mongo não tem knob equivalente. | PostgreSQL | não medido |
| 3 | **Estatísticas do planejador.** O PostgreSQL roda `ANALYZE` depois da carga; o Mongo não tem equivalente. | PostgreSQL | declarado |
| 4 | **`jit = on`** (padrão). Pode **adicionar** dezenas de ms nas varreduras grandes (Q6, Q7, Q10). | Mongo | **não medido — sensibilidade pendente** |
| 5 | **Sobrecarga de instrumentação.** `pg_stat_statements` com `track_planning` (custo **não medido aqui**; ~1–2 % é ordem de grandeza geral) contra contador passivo do Mongo. | Mongo | declarado (§2.4); medir com controle liga/desliga |
| 6 | **`full_page_writes = on`.** O PostgreSQL grava páginas inteiras no WAL após cada checkpoint; o WiredTiger não precisa. Desligar seria inseguro. | Mongo | inerente |
| 7 | **Autenticação.** O PostgreSQL autentica com SCRAM-SHA-256 e o Mongo não. Custo: um handshake por conexão, fora de qualquer janela medida. | Mongo (ínfimo) | verificado no `pg_hba.conf` |
| 8 | **Autovacuum** ligado. Pode rodar durante ou logo após a carga, consumindo CPU e I/O dentro do container; o `pg_stat_statements` não o conta, o cgroup (Nível C) sim. | Mongo | não medido |
| 9 | **Maturidade da versão.** PostgreSQL 18.7 é versão estável; MongoDB 8.3.18 vem de uma linha de lançamentos frequentes. Comportamento de contadores pode diferir de 8.0 (vimos `$collStats` devolver chave duplicada e sub-registrar agregações). | indefinido | decisão do usuário: manter 8.3.18 |

**O que fazer:** (4) é testável e deveria ser rodado antes de publicar — uma passagem
só de G4 com `jit = off`. Se o PostgreSQL melhorar, o resultado principal o
prejudicava. Os demais ficam declarados.

### 2.10 O "cache frio" só é frio para a engine

A variante de cache frio reinicia o container, o que esvazia o cache da **engine**
(`shared_buffers`, cache do WiredTiger). Mas o **cache de página do sistema operacional**
mora na VM do WSL2, é compartilhado entre os containers e **não é esvaziado** pelo
reinício. As leituras "frias" vêm, portanto, de memória do SO, não de disco. Vale para as
duas engines igualmente, mas **o número não é latência de disco** e não deve ser lido
assim.

### 2.11 Bytes escritos medidos por janela não são comparáveis entre as engines

O Nível C mede bytes escritos pelo cgroup **dentro de uma janela curta** (~3 s em 10k
documentos). O WiredTiger grava os dados no checkpoint de 60 s, que não cai na janela;
o PostgreSQL pode incluir escritas de segmento de WAL e do background writer. Medido em
L1: 6 838 B/doc no PostgreSQL contra 1 202 B/doc no Mongo (5,7×), dos quais só **2,9×**
são a diferença real de log (WAL 3 446 B contra journal 1 197 B). O resto são escritas
que não foram separadas. **Para comparar escrita, usar WAL contra journal, não "bytes
escritos".** A amplificação de escrita do relatório sofre do mesmo problema.

### 2.12 O próprio benchmark errou, e foi corrigido — o que isso diz

A primeira medição real revelou erros de **medição** (não de configuração) que teriam
produzido conclusões falsas: durabilidade do PostgreSQL em 0,0 (GUC errado), agregações
do Mongo ~2 000× mais rápidas (fonte de latência errada), Nível C inteiro "não medido",
denominador diluído por leituras internas do Mongo. Todos foram corrigidos e cada um
ganhou uma verificação automática. **Mas a lista de erros achados é, por natureza, a lista
dos que apareceram.** A conferência Nível A × Nível D e a checagem de ordem de grandeza
reduzem o risco de um erro do mesmo tipo passar despercebido; não o eliminam.

### 2.13 Concorrência: o que pode distorcer a vazão

A etapa de concorrência foi verificada contra os bancos e **corrigiu quatro defeitos de
desenho** antes de produzir qualquer número citável. Ficam como ameaças a declarar:

1. **O cliente pode ser o gargalo.** A Q1 (lookup por id) foi **retirada** da etapa: o
   servidor leva ~70–110 µs e o cliente gasta ~0,5 ms de CPU por operação, então com 4
   clientes o harness chegou a 100 % da CPU e a vazão era a do harness. A fração de CPU do
   cliente é medida por janela, **relativa aos núcleos que ele pode usar**
   (`min(clientes, núcleos)`: uma thread só nunca passa de 1 núcleo), e acima de 80 % a
   célula leva aviso. A etapa roda o harness com **4 CPUs** (2 nas demais), igual para as
   duas engines. É instrumento de validação; a fronteira da medição continua sendo o SGBD.
2. **16 clientes é mais que o teto de CPU do banco (4).** Medido em L1 com 100k: a vazão
   **cai** de 4 para 16 clientes nas duas engines e em todas as leituras (−30 % a −46 %),
   e a CPU gasta por operação quase **dobra** (PostgreSQL Q10: 610 → 1.139 ms; MongoDB
   Q10: 56 → 102 ms). A explicação provável é a máquina, não o SGBD: a VM tem 10 vCPUs
   sobre 6 núcleos físicos (SMT), e com mais threads que o teto o tempo de CPU contabilizado
   por operação infla. **Não foi confirmado** (exigiria testar sem SMT). A leitura segura é
   comparar as engines **no mesmo número de clientes**, e tratar a curva além de 4 clientes
   como comportamento sob oversubscrição desta máquina.
3. **Escritas: sem tempo por operação no servidor.** No PostgreSQL o fsync do commit em
   grupo é feito por um backend e os demais esperam fora do `pg_stat_statements` e do
   `pg_stat_io`; no Mongo a espera está dentro do comando. O tempo por operação subestimaria
   o do PostgreSQL, então só a **vazão** é reportada para escritas.
4. **Corpos de documento reaproveitados.** Gerar um documento de L3 custa ~5,5 ms no
   cliente; a vazão medida seria a da geração. Os 512 corpos são gerados uma vez, antes da
   janela, e só o `_id` muda por operação. A compressão do PostgreSQL é por valor e não
   muda; a do WiredTiger é por bloco, e corpos repetidos poderiam comprimir um pouco mais.
   Com 512 corpos rotacionados entre clientes, vizinhos num bloco quase nunca são iguais.
5. **Janelas curtas em operações lentas.** Uma varredura (Q10) completa poucas operações
   por janela, e a vazão herda esse ruído. A janela vai até o **último término**, e não só
   até o prazo, para não inflar o número.
6. **Estrangulamento é fato, não defeito.** Com N clientes o teto de 4 CPUs do banco é
   justamente o recurso disputado, e fica registrado por janela (`throttle_fraction`) em vez
   de virar aviso.
7. **Achado, com os documentos maiores de um desenho anterior: o PostgreSQL foi morto por
   falta de memória.** Com 16 clientes enviando um lote de L3 de 200 documentos de ~70 KB
   (~13 MB cada) ao
   mesmo tempo, o container do PostgreSQL foi encerrado pelo OOM killer do kernel (`client
   backend was terminated by signal 9`; `OOMKilled=true`), com o limite de **4 GB, igual ao do
   Mongo**. Aconteceu na célula real (100k documentos) e foi reproduzido com 10k. Medido por
   amostragem **a 10k documentos**: a memória anônima do container saltou de **0,3 GB para
   2,57 GB em 2 segundos** (~140 MB transitórios por backend: parâmetros, parse para jsonb e
   compressão de TOAST), somada a ~0,6 GB de memória compartilhada do `shared_buffers`. O
   MongoDB completou a mesma carga dentro do mesmo limite.

   **O que se fez:** o lote da etapa de concorrência passou a ser limitado por **bytes em
   voo** (3,5 MB por lote), **igual para as duas engines**. Com isso o pico de memória
   anônima (mesma amostragem, 10k) caiu para ~1,3 GB. Não se aumentou o limite de memória de
   nenhum banco, porque isso quebraria a paridade 4 GB / 4 GB.

   **Na configuração publicada o teto não corta nada.** Com o lote de 50 documentos dos três
   níveis, o maior lote é de ~0,5 MiB em L3, bem abaixo dos 3,5 MB, e a etapa de concorrência
   usa o **mesmo lote do grupo principal**. O achado fica registrado porque descreve um limite
   real do PostgreSQL sob memória fixa, não porque afete os números deste repositório.

   **Como ler:** o OOM é um resultado, e não só um obstáculo: com lotes grandes e muitos clientes o PostgreSQL precisa de bem mais memória
   transitória por conexão que o MongoDB, num limite igual. Vale em **memória fixa**; com
   mais memória o resultado seria outro, e com `work_mem` ou `max_connections` menores
   também. A amostragem de memória foi feita só a 10k documentos.


## 3. Limitações de escopo declaradas

### 3.1 Vazão de leitura: só na etapa de concorrência

Com um cliente, vazão de leitura é apenas o inverso da latência — **não é uma medida
independente**. Por isso o grupo principal reporta **latência** para leitura.

A vazão de leitura é medida na **etapa de concorrência (G5)**, com 1, 4 e 16 clientes
simultâneos (seção 8 do relatório e [metodologia.md](metodologia.md), seção 9). Ela cobre
só L1 e L3, uma escala (100k documentos) e três consultas (Q2, Q4, Q10); fora disso, a
afirmação continua sendo sobre latência. Para inserção o problema nunca existiu: o lote
produz vazão genuína com um cliente só.

### 3.2 Uma única passagem não produz coeficiente de variação

Com uma passagem, cada número é **uma execução**, não uma média estável. O relatório
diz isso onde os números aparecem. A partir de duas passagens o CV é calculado por
célula e qualquer célula acima de 5% é sinalizada como instável.

### 3.3 Só o perfil durável

`synchronous_commit = on` + `{w:1, j:true}`. O perfil relaxado
(`synchronous_commit=off` + `j:false`) **não está implementado**: as configurações são só as
do perfil durável.
Conclusões sobre durabilidade relaxada **não podem** ser tiradas destes números.

### 3.4 Instância única, sem réplica

PostgreSQL com `wal_level = minimal` e `max_wal_senders = 0`; MongoDB standalone
**sem oplog**. Isto é paridade — o default `replica` do PostgreSQL escreveria WAL
extra sem contrapartida — mas significa que nada aqui diz respeito a desempenho em
replica set ou com standby síncrono.

### 3.5 Sem workloads de update ou delete

Só inserção e leitura, conforme o pedido. `$set` em campo aninhado e `$push` em
array são o caso onde o modelo out-of-line do PostgreSQL mais deve sofrer — toda
atualização de um jsonb out-of-line reescreve o valor inteiro — e **esse custo não
está medido aqui**. Não implementado.

### 3.6 Uma máquina, um sistema de arquivos, um tamanho de container

Ryzen 5 5500U, 4 GB e 4 CPUs por container, ext4 dentro da VM do WSL2, NVMe. Os
números absolutos não transferem para outro hardware. As **métricas derivadas**
(docs/s por CPU-segundo, bytes por documento, examinados ÷ retornados) transferem
muito melhor, e é por isso que elas existem.

O cache de 1 GB por engine é deliberado. Em 10k todos os níveis cabem nele nas duas
engines. Em 500k, L2 e L3 o excedem nas duas (PostgreSQL ~1,3 GB e ~13 GB, medido em 10k
e extrapolado); L1 excede no PostgreSQL (~1,5 GB) mas pode caber no Mongo (~0,7 GB). A
curva mostra o degrau.
container o degrau fica em outro lugar.**

### 3.7 PostgreSQL em jsonb, não em modelo relacional normalizado

A comparação é "documento contra documento". Um esquema relacional normalizado
venceria os dois em várias dessas consultas, e perderia feio em outras. Está fora do
escopo, e implementado como extensão desligada.

---

## 4. O que invalidaria a rodada inteira

Condições em que os números não devem ser publicados. O harness detecta todas:

| Condição | Detecção | Ação |
|---|---|---|
| Configuração fora da matriz de paridade | `Capture.CheckPostgres` / `CheckMongo` | **aborta a célula**, código de saída 2 para o orquestrador |
| Resultados divergentes entre engines | `bench verify`, e checksums por célula | reprova a rodada |
| Índice pretendido não usado | `bench explain` + `Verify.CheckPlan` | investigar antes de aceitar |
| Contador de operações não fecha | `ConsistencyWarning` | aviso na célula |
| Nível caiu no regime de TOAST errado | `ToastRegime.RegimeWarning` | aviso na célula |
| `wal_bytes == 0` em W3 | verificação explícita no runner | aviso na célula |
| Lote não cabe numa mensagem do Mongo | `CheckBatchLimits` no startup | **aborta a célula** |
| Tempo do servidor ≪ tempo do cliente numa consulta de resultado minúsculo | `LevelCrossCheck` (Nível A × D) | aviso na célula |
| fsyncs contados com tempo zero | `ConsistencyWarning` | aviso na célula |
| Nível C não lido | aviso do runner | aviso na célula |

As duas primeiras param o trabalho. As demais marcam a célula e deixam a decisão
para quem lê — com a informação na mão, e não escondida.
