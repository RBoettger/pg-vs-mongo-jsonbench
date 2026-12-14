# PostgreSQL (JSONB) vs MongoDB — dados semiestruturados

Gerado em 2026-12-12 02:21 UTC a partir de 252 células e 3 passagem(ns).


## 1. Prova de paridade de configuração

Todas as 252 células passaram pela conferência automática da matriz de paridade: **32 parâmetros conferidos no PostgreSQL** e **8 no MongoDB**, cada um com o valor esperado *e* com `source` indicando que veio do arquivo de configuração, não do default.

A segunda metade da conferência é a que importa: um `shared_buffers` com o valor certo mas `source='default'` significaria que o arquivo de configuração não está em vigor e que acertamos por coincidência. Os dumps completos estão em `results/config/`.


## 2. Correção antes de desempenho

As contagens e os checksums das 72 células de leitura são idênticos entre PostgreSQL e MongoDB. O checksum cobre a sequência inteira das repetições, não uma só: cada repetição usa parâmetros diferentes (repetir o mesmo lookup 30 vezes mediria uma linha completamente aquecida) e as duas engines recebem a mesma sequência.


## 3. O que estes números são, e o que não são

| Nível | O que mede | Papel |
|---|---|---|
| **A** | Tempo interno de execução, dos contadores do servidor (`pg_stat_statements` + `pg_stat_io` / `latencyStats` + `wiredTiger.log`) | **métrica primária** |
| **B** | Trabalho realizado (`EXPLAIN ANALYZE` / `executionStats`), em passagem separada | diagnóstico |
| **C** | Recursos do container do SGBD (cgroup v2) | a mais robusta: imune a throttling térmico |
| **D** | Wall-clock do cliente | **secundário**, nunca manchete |

### Não foi medido, e o relatório diz com todas as letras

- **Vazão de leitura (grupo principal).** Com cliente único, vazão de leitura é apenas o inverso da latência, não uma medida independente: vazão real exige clientes concorrentes disputando a engine. Para leitura o relatório apresenta **latência**. A vazão de leitura com clientes simultâneos só existe na seção 8, e apenas se a etapa de concorrência foi executada. Para inserção o problema não existe — o lote produz vazão genuína com um cliente só.
- **Tempo da carga de setup** que prepara a base para as consultas: roda sem instrumentação, por decisão de desenho.
- **Tempo de rede.**

### Diferenças de arquitetura, declaradas e não "corrigidas"

Forçar paridade aqui distorceria as engines:

1. **Onde o JSON é convertido.** O PostgreSQL recebe *texto JSON* e converte para jsonb **no servidor**: é trabalho do SGBD e está dentro do Nível A. O MongoDB recebe BSON já codificado; a conversão é do **driver**, no cliente. Não é desigualdade da medição: a fronteira é o processo do servidor, a mesma para os dois, e cada protocolo coloca a conversão de um lado. O resultado descreve o trabalho de cada SGBD, e não o custo total de uma aplicação.
2. **Granularidade da compressão.** O PostgreSQL comprime *um atributo jsonb por vez*; o WiredTiger comprime *blocos contendo vários documentos*, e portanto explora redundância entre documentos vizinhos que o PostgreSQL não vê.
3. **Acesso parcial ao documento.** Com armazenamento out-of-line, o PostgreSQL remonta e descomprime o jsonb **inteiro** para extrair qualquer campo. É o que as figuras de detoast medem.
4. **Atomicidade do lote.** Um `INSERT` multi-linha é uma transação atômica; um `insert_many` não é atômico entre documentos em nenhum modo. O PostgreSQL faz estritamente *mais* trabalho.


## 4. Calibração verificada dos três níveis

Os três níveis existem para cair em três regimes de armazenamento diferentes do PostgreSQL. Se um nível não caiu onde devia, os três não medem três coisas diferentes e o eixo de complexidade perde o sentido — então isto é verificado, não presumido.

| Nível | Chunks de TOAST/doc | Esperado | Armazenado | Lógico | Compressão |
|---|---|---|---|---|---|
| L1 | 2.00 | 1.7–2.1 | 2,669 B | 3,535 B | 1.32× |
| L2 | 2.32 | 2.2–2.7 | 3,922 B | 5,974 B | 1.52× |
| L3 | 3.01 | 2.8–3.4 | 5,564 B | 9,532 B | 1.71× |

Os três níveis ficam **fora da linha**: o lz4 comprime este JSON pouco em documentos pequenos (a razão cresce com o tamanho), então até o L1 passa de 2032 B depois de comprimido. O eixo mede portanto a **intensidade** de TOAST, não a presença dele; o controle de detoast é a Q2 (indexada) dentro de cada nível. No MongoDB não há equivalente: o documento é sempre contíguo dentro do bloco comprimido do WiredTiger, e essa ausência é justamente a diferença arquitetural que o eixo mede.


## 5. Equivalência de índice

Se o GIN sobre `doc_skus(doc)` e o multikey `{"items.sku":1}` divergirem, os dois lados indexaram coisas diferentes e a comparação de consulta não vale.

| Nível | Índice | PostgreSQL | MongoDB | Razão |
|---|---|---|---|---|
| L1 | tags | 2,000,060 | 2,000,060 | 1.000× |
| L1 | skus | 3,001,889 | 3,001,889 | 1.000× |
| L1 | id | 500,000 | 500,000 | 1.000× |
| L2 | tags | 2,750,003 | 2,750,003 | 1.000× |
| L2 | skus | 3,250,373 | 3,250,373 | 1.000× |
| L2 | id | 500,000 | 500,000 | 1.000× |
| L3 | tags | 3,000,359 | 3,000,359 | 1.000× |
| L3 | skus | 3,247,945 | 3,247,945 | 1.000× |
| L3 | id | 500,000 | 500,000 | 1.000× |


## 6. Inserção

### A decomposição que torna a comparação justa

Para um `COMMIT`, o `ProcessUtility` do PostgreSQL apenas marca o estado da transação; o `XLogFlush()` — o fsync — roda em `finish_xact_command()`, **depois** que o hook do `pg_stat_statements` parou o cronômetro. **O custo de durabilidade do PostgreSQL não aparece em nenhuma entrada do `pg_stat_statements`.** No MongoDB a espera de journal do `j:true` ocorre *dentro* do comando e já está em `latencyStats.writes`. Somar `INSERT` + `COMMIT` daria ao PostgreSQL um número que exclui o fsync contra um número do Mongo que o inclui.

Então cada lado é decomposto em **trabalho** + **espera de durabilidade**, de contadores nativos: `pg_stat_statements` + `pg_stat_io` (`object='wal'`) de um lado, `latencyStats.writes` + `wiredTiger.log` do outro.

**A divisão só é mensurável no PostgreSQL.** Lá a atribuição é exata: o `pg_stat_io` separa por tipo de backend, e o `walwriter` fica fora da conta. No MongoDB o contador de sync do WiredTiger é **global entre as threads** e inclui o flusher de journal em segundo plano, e a margem não é estável: repetindo a *mesma* célula, a razão sync ÷ latência foi de 57 % para 116 % em L1 e de 103 % para 208 % em L3. Por isso o relatório mostra, para o MongoDB, **só o total** (`n/d` na divisão). **O total, que é o que se compara, é exato nos dois lados.**

#### Inserção em lote (W2, índices já criados) — Nível A

| Nível | Escala | Engine | trabalho por lote | durabilidade por lote | total por lote | docs/s |
|---|---|---|---|---|---|---|
| L1 | 10k | Postgres | 4.05 ms | 4.32 ms | 8.38 ms | 6,113 |
| L1 | 10k | Mongo | n/d | n/d | 11.32 ms | 4,422 |
| L1 | 100k | Postgres | 4.10 ms | 7.00 ms | 11.10 ms | 4,575 |
| L1 | 100k | Mongo | n/d | n/d | 13.38 ms | 3,745 |
| L1 | 500k | Postgres | 3.61 ms | 7.79 ms | 11.40 ms | 4,395 |
| L1 | 500k | Mongo | n/d | n/d | 13.92 ms | 3,598 |
| L2 | 10k | Postgres | 3.89 ms | 5.40 ms | 9.29 ms | 5,433 |
| L2 | 10k | Mongo | n/d | n/d | 11.72 ms | 4,295 |
| L2 | 100k | Postgres | 4.28 ms | 7.74 ms | 12.02 ms | 4,182 |
| L2 | 100k | Mongo | n/d | n/d | 14.59 ms | 3,476 |
| L2 | 500k | Postgres | 3.66 ms | 9.19 ms | 12.85 ms | 3,892 |
| L2 | 500k | Mongo | n/d | n/d | 15.62 ms | 3,203 |
| L3 | 10k | Postgres | 3.87 ms | 6.53 ms | 10.41 ms | 4,806 |
| L3 | 10k | Mongo | n/d | n/d | 12.56 ms | 3,998 |
| L3 | 100k | Postgres | 4.22 ms | 9.39 ms | 13.61 ms | 3,674 |
| L3 | 100k | Mongo | n/d | n/d | 16.65 ms | 3,005 |
| L3 | 500k | Postgres | 4.44 ms | 11.26 ms | 15.70 ms | 3,184 |
| L3 | 500k | Mongo | n/d | n/d | 17.65 ms | 2,834 |

#### Inserção em lote — Nível C e log de escrita

| Nível | Escala | Engine | CPU s/mil docs | bytes escritos/doc | WAL ou journal bytes/doc | amplificação de escrita |
|---|---|---|---|---|---|---|
| L1 | 10k | Postgres | 0.1729 | 7,360 | 3,811 | 2.49 |
| L1 | 10k | Mongo | 0.2671 | 1,644 | 1,563 | 0.9430 |
| L1 | 100k | Postgres | 0.1829 | 8,079 | 3,864 | 2.74 |
| L1 | 100k | Mongo | 0.3110 | 2,818 | 1,564 | 1.64 |
| L1 | 500k | Postgres | 0.1781 | 12,254 | 4,023 | 4.15 |
| L1 | 500k | Mongo | 0.4313 | 3,871 | 1,565 | 2.21 |
| L2 | 10k | Postgres | 0.2101 | 10,373 | 5,142 | 2.37 |
| L2 | 10k | Mongo | 0.3545 | 2,325 | 2,244 | 0.8973 |
| L2 | 100k | Postgres | 0.2360 | 13,783 | 5,248 | 3.16 |
| L2 | 100k | Mongo | 0.3816 | 5,058 | 2,246 | 1.99 |
| L2 | 500k | Postgres | 0.2147 | 17,391 | 5,446 | 3.98 |
| L2 | 500k | Mongo | 0.4925 | 5,557 | 2,247 | 2.17 |
| L3 | 10k | Postgres | 0.2390 | 13,812 | 6,898 | 2.21 |
| L3 | 10k | Mongo | 0.3642 | 3,549 | 3,470 | 0.8821 |
| L3 | 100k | Postgres | 0.2818 | 18,397 | 6,997 | 2.95 |
| L3 | 100k | Mongo | 0.4168 | 7,761 | 3,467 | 1.89 |
| L3 | 500k | Postgres | 0.2979 | 23,982 | 7,229 | 3.85 |
| L3 | 500k | Mongo | 0.5785 | 8,466 | 3,468 | 2.07 |

#### Inserção unitária (W1) — latência do cliente

| Nível | Escala | Engine | p50 | p95 | p99 |
|---|---|---|---|---|---|
| L1 | 10k | Postgres | 4.52 ms | 6.42 ms | 8.94 ms |
| L1 | 10k | Mongo | 8.62 ms | 11.61 ms | 14.02 ms |
| L1 | 100k | Postgres | 4.77 ms | 7.84 ms | 15.70 ms |
| L1 | 100k | Mongo | 8.72 ms | 11.86 ms | 14.62 ms |
| L1 | 500k | Postgres | 4.81 ms | 8.53 ms | 21.38 ms |
| L1 | 500k | Mongo | 8.72 ms | 11.68 ms | 13.89 ms |
| L2 | 10k | Postgres | 4.62 ms | 6.53 ms | 10.22 ms |
| L2 | 10k | Mongo | 9.09 ms | 11.93 ms | 14.09 ms |
| L2 | 100k | Postgres | 4.82 ms | 8.03 ms | 17.19 ms |
| L2 | 100k | Mongo | 9.09 ms | 11.87 ms | 13.77 ms |
| L2 | 500k | Postgres | 5.10 ms | 9.24 ms | 25.23 ms |
| L2 | 500k | Mongo | 9.16 ms | 12.01 ms | 14.76 ms |
| L3 | 10k | Postgres | 4.80 ms | 6.79 ms | 12.03 ms |
| L3 | 10k | Mongo | 9.30 ms | 11.98 ms | 13.67 ms |
| L3 | 100k | Postgres | 4.94 ms | 8.31 ms | 22.80 ms |
| L3 | 100k | Mongo | 9.37 ms | 12.08 ms | 13.99 ms |
| L3 | 500k | Postgres | 5.14 ms | 8.46 ms | 18.17 ms |
| L3 | 500k | Mongo | 9.47 ms | 12.22 ms | 14.33 ms |


## 7. Consultas

Tempo de engine por execução (Nível A) com 500k de documentos. O catálogo é idêntico nos três níveis e os campos consultados têm a mesma seletividade — o que muda é o custo de chegar até eles.

| Consulta | L1 PG | L1 Mongo | L2 PG | L2 Mongo | L3 PG | L3 Mongo |
|---|---|---|---|---|---|---|
| **Q1** Lookup pontual por id | 80.9 µs | 235.6 µs | 87.5 µs | 204.6 µs | 354.7 µs | 238.3 µs |
| **Q2** Igualdade em escalar aninhado (indexado) | 12.49 ms | 6.28 ms | 11.92 ms | 5.71 ms | 21.21 ms | 6.02 ms |
| **Q3** Composto + range + sort + limit (pagina de resultados) | 7.31 ms | 128.58 ms | 8.61 ms | 205.50 ms | 26.13 ms | 204.23 ms |
| **Q4** Containment em array de strings (multikey) | 1.16 s | 31.61 ms | 1.36 s | 28.52 ms | 10.22 s | 29.19 ms |
| **Q5** Igualdade em array de subdocumentos (multikey) | 4.60 ms | 1.07 ms | 4.74 ms | 1.03 ms | 12.24 ms | 1.21 ms |
| **Q6** Existencia de campo opcional (sem indice nos dois lados) | 6.79 s | 1.09 s | 5.44 s | 1.77 s | 7.94 s | 2.83 s |
| **Q7** Agregacao: group by + count + sum | 5.50 s | 1.06 s | 7.11 s | 1.73 s | 10.72 s | 2.78 s |
| **Q8** Desnormalizacao de array + agregacao | 5.35 s | 2.38 s | 5.75 s | 3.61 s | 9.29 s | 4.91 s |
| **Q9** Projecao de subconjunto de campos (custo de detoast) | 24.71 ms | 14.72 ms | 27.79 ms | 17.79 ms | 118.31 ms | 18.93 ms |
| **Q10** Varredura completa com predicado nao indexado | 3.01 s | 896.41 ms | 3.80 s | 1.62 s | 7.10 s | 2.65 s |

### Onde o eixo de complexidade age

- **Nos índices, não aparece.** Q2 e Q3 filtram por índice de expressão e o valor está dentro do índice: o filtro não detoasta.
- **Na projeção, aparece.** Q9 materializa 1000 documentos projetando 4 campos — mas no PostgreSQL extrair qualquer campo força o detoast completo, enquanto o Mongo projeta do documento contíguo.
- **No full scan, aparece inteiro.** Q10 detoasta 500k documentos; em L3 são ~33 GiB descomprimidos atravessando a engine.

Os três níveis de resultado de consulta têm contrato de tamanho declarado: `Count` avalia o predicado por inteiro sem transferir nada, `Documents` tem `LIMIT` explícito, `Aggregate` devolve poucas linhas por construção. Sem isso, a Q4 (que casa ~25% dos documentos) transferiria ~17 GiB por execução em L3 e a medição passaria a ser de rede.


## 8. Concorrência

Carga com N clientes simultâneos sobre 100k documentos. Cada janela tem **tempo fixo** e a vazão é **operações completadas ÷ duração real da janela** (até o último término, e não só até o prazo: numa varredura de segundos, cortar no prazo inflaria o número). Antes de cada janela a consulta roda sequencialmente e o resultado é guardado; sob concorrência, **todo** resultado tem de ser idêntico. O servidor conta as mesmas operações que os clientes completaram, o que prova que o Nível A mede esta janela.

#### Vazão em L1 (operações/s; W1 e W2 em documentos/s; lote do W2 de 50 documentos)

| Carga | Engine | 1 cl. | 4 cl. | 16 cl. | 16 ÷ 1 |
|---|---|---|---|---|---|
| Q2 | Postgres | 394.4 | 1,738 | 1,739 | 4.4× |
| Q2 | Mongo | 405.6 | 1,777 | 1,623 | 4.0× |
| Q4 | Postgres | 7.17 | 23.6 | 15.8 | 2.2× |
| Q4 | Mongo | 144.5 | 530.9 | 386.3 | 2.7× |
| Q10 | Postgres | 2.19 | 6.95 | 4.66 | 2.1× |
| Q10 | Mongo | 21.4 | 74.6 | 53.3 | 2.5× |
| W1 | Postgres | 200.8 | 478.3 | 1,696 | 8.4× |
| W1 | Mongo | 108.6 | 226.4 | 763.7 | 7.0× |
| W2 | Postgres | 3,220 | 5,859 | 8,795 | 2.7× |
| W2 | Mongo | 2,492 | 6,020 | 8,484 | 3.4× |

#### Vazão em L3 (operações/s; W1 e W2 em documentos/s; lote do W2 de 50 documentos)

| Carga | Engine | 1 cl. | 4 cl. | 16 cl. | 16 ÷ 1 |
|---|---|---|---|---|---|
| Q2 | Postgres | 378.3 | 1,703 | 1,718 | 4.5× |
| Q2 | Mongo | 422.8 | 1,840 | 1,700 | 4.0× |
| Q4 | Postgres | 4.27 | 14.3 | 9.94 | 2.3× |
| Q4 | Mongo | 154.5 | 531.5 | 387.6 | 2.5× |
| Q10 | Postgres | 1.27 | 4.05 | 2.88 | 2.3× |
| Q10 | Mongo | 5.99 | 19.7 | 23.5 | 3.9× |
| W1 | Postgres | 167.9 | 423.8 | 1,354 | 8.1× |
| W1 | Mongo | 96.4 | 203.9 | 714.0 | 7.4× |
| W2 | Postgres | 1,641 | 3,037 | 4,719 | 2.9× |
| W2 | Mongo | 1,311 | 2,772 | 2,070 | 1.6× |

#### Leituras: tempo no servidor por operação e CPU do banco por operação

| Nível | Consulta | Engine | 1 cl. | 4 cl. | 16 cl. |
|---|---|---|---|---|---|
| L1 | Q2 | Postgres | 1.99 ms · 2.38 ms CPU | 1.77 ms · 2.01 ms CPU | 4.34 ms · 2.47 ms CPU |
| L1 | Q2 | Mongo | 1.86 ms · 2.95 ms CPU | 1.69 ms · 2.00 ms CPU | 4.46 ms · 2.63 ms CPU |
| L1 | Q4 | Postgres | 139.62 ms · 145.2 ms CPU | 169.26 ms · 169.5 ms CPU | 1.04 s · 267.8 ms CPU |
| L1 | Q4 | Mongo | 6.26 ms · 8.48 ms CPU | 6.88 ms · 7.33 ms CPU | 31.19 ms · 10.9 ms CPU |
| L1 | Q10 | Postgres | 460.13 ms · 480.4 ms CPU | 576.33 ms · 576.0 ms CPU | 3.55 s · 907.9 ms CPU |
| L1 | Q10 | Mongo | 46.08 ms · 60.3 ms CPU | 53.29 ms · 53.7 ms CPU | 303.50 ms · 80.0 ms CPU |
| L3 | Q2 | Postgres | 2.09 ms · 2.58 ms CPU | 1.82 ms · 2.05 ms CPU | 4.49 ms · 2.49 ms CPU |
| L3 | Q2 | Mongo | 1.76 ms · 2.82 ms CPU | 1.59 ms · 1.92 ms CPU | 4.07 ms · 2.50 ms CPU |
| L3 | Q4 | Postgres | 234.97 ms · 259.2 ms CPU | 279.33 ms · 279.3 ms CPU | 1.65 s · 427.1 ms CPU |
| L3 | Q4 | Mongo | 5.81 ms · 7.83 ms CPU | 6.89 ms · 7.32 ms CPU | 30.87 ms · 10.9 ms CPU |
| L3 | Q10 | Postgres | 793.01 ms · 855.0 ms CPU | 981.66 ms · 981.2 ms CPU | 5.64 s · 1,448 ms CPU |
| L3 | Q10 | Mongo | 167.68 ms · 242.6 ms CPU | 203.98 ms · 190.1 ms CPU | 717.46 ms · 181.5 ms CPU |

**Escritas: sem tempo por operação no servidor.** No PostgreSQL o fsync do commit em grupo é feito por um dos backends, e os demais esperam fora do `pg_stat_statements` e do `pg_stat_io`, então o tempo por operação subestimaria a espera deles. No MongoDB a espera está dentro do comando. A vazão não sofre disso, e por isso é o que se reporta.

**Validação.** A fração de CPU do próprio cliente e o estrangulamento do banco por janela aparecem nos avisos por célula: um cliente acima de 80 % da CPU significa que a vazão pode ser a do harness, não a do banco. Isso é instrumento de validação; a fronteira da medição continua sendo o SGBD.


## 9. Espaço em disco

Lido sempre **depois** de descarregar o pendente (`CHECKPOINT` / `fsync`): sem isso parte dos dados ainda está em memória e a comparação é ruído. O `volume` é a pegada real (`du -sb`), que inclui WAL e journal.

| Nível | Engine | Dados | Índices | Total | B/doc | Volume | Compressão |
|---|---|---|---|---|---|---|---|
| L1 | Postgres | 1.37 GiB | 96 MiB | 1.47 GiB | 3,154 | não medido | 1.32× |
| L1 | Mongo | 826 MiB | 122 MiB | 948 MiB | 1,989 | não medido | 2.02× |
| L2 | Postgres | 2.04 GiB | 111 MiB | 2.14 GiB | 4,604 | não medido | 1.52× |
| L2 | Mongo | 1.18 GiB | 128 MiB | 1.31 GiB | 2,811 | não medido | 2.35× |
| L3 | Postgres | 2.90 GiB | 109 MiB | 3.01 GiB | 6,466 | não medido | 1.71× |
| L3 | Mongo | 1.89 GiB | 128 MiB | 2.02 GiB | 4,336 | não medido | 2.34× |


## 10. Estabilidade e avisos

**2658 célula(s) com CV acima de 5%** em 3 passagens — instáveis, provavelmente por throttling térmico ou contenção. Tratar com cuidado:

- `Mongo L1 500000 gc_gen0 Q4`: CV 244.9 %
- `Mongo L1 500000 gc_gen0 Q5`: CV 244.9 %
- `Mongo L2 500000 gc_gen2 Q7`: CV 244.9 %
- `Mongo L2 500000 gc_gen2 Q8`: CV 244.9 %
- `Mongo L3 500000 gc_gen2 Q6`: CV 244.9 %
- `Mongo L1 500000 throttle_fraction`: CV 244.9 %
- `Mongo L2 500000 gc_gen0 Q9`: CV 244.9 %
- `Postgres L2 500000 durability_us_per_op`: CV 242.6 %
- `Mongo L3 500000 throttle_fraction`: CV 234.6 %
- `Postgres L1 500000 durability_us_per_op`: CV 219.4 %
- `Postgres L3 500000 client_cv Q2`: CV 180.5 %
- `Mongo L2 10000 gc_gen0 Q5`: CV 173.2 %
- `Mongo L2 10000 gc_gen0 Q6`: CV 173.2 %
- `Mongo L2 10000 gc_gen0 Q10`: CV 173.2 %
- `Postgres L2 10000 gc_gen0 Q7`: CV 173.2 %

**31 célula(s) com estrangulamento de CPU pelo cgroup acima de 2%.** Parte da latência medida nelas é limite de CPU, não a engine:

- `p1-Mongo-L1-100000-G5_ConcurrentReads-c16`: 98.4 % dos períodos de cota
- `p1-Mongo-L1-100000-G5_ConcurrentReads-c4`: 40.0 % dos períodos de cota
- `p1-Mongo-L1-100000-G5_ConcurrentWrites-c16`: 6.1 % dos períodos de cota
- `p1-Mongo-L1-100000-G5_ConcurrentWrites-c4`: 3.2 % dos períodos de cota
- `p1-Mongo-L1-500000-G2a_BatchIndexesFirst`: 3.1 % dos períodos de cota
- `p1-Mongo-L3-100000-G5_ConcurrentReads-c16`: 95.4 % dos períodos de cota
- `p1-Mongo-L3-100000-G5_ConcurrentReads-c4`: 32.1 % dos períodos de cota
- `p1-Postgres-L1-100000-G5_ConcurrentReads-c16`: 88.0 % dos períodos de cota
- `p1-Postgres-L1-100000-G5_ConcurrentReads-c4`: 38.0 % dos períodos de cota
- `p1-Postgres-L1-100000-G5_ConcurrentWrites-c16`: 8.9 % dos períodos de cota

### Avisos por célula (22)

- `p1-Mongo-L1-500000-G2a_BatchIndexesFirst`
  - o container do SGBD foi estrangulado pelo cgroup em 3.1 % dos periodos de cota (4.6 s parado): parte da latencia medida e limite de CPU, nao a engine
- `p1-Mongo-L2-10000-G1_InsertSingle`
  - W1 parou em 18277 de 20000 amostras pelo teto de 180s: o fsync por documento esta mais lento que o previsto
- `p1-Mongo-L2-100000-G1_InsertSingle`
  - W1 parou em 18533 de 20000 amostras pelo teto de 180s: o fsync por documento esta mais lento que o previsto
- `p1-Mongo-L2-500000-G1_InsertSingle`
  - W1 parou em 17947 de 20000 amostras pelo teto de 180s: o fsync por documento esta mais lento que o previsto
- `p1-Mongo-L3-10000-G1_InsertSingle`
  - W1 parou em 18328 de 20000 amostras pelo teto de 180s: o fsync por documento esta mais lento que o previsto
- `p1-Mongo-L3-100000-G1_InsertSingle`
  - W1 parou em 17933 de 20000 amostras pelo teto de 180s: o fsync por documento esta mais lento que o previsto
- `p1-Mongo-L3-500000-G1_InsertSingle`
  - W1 parou em 17701 de 20000 amostras pelo teto de 180s: o fsync por documento esta mais lento que o previsto
- `p2-Mongo-L2-10000-G1_InsertSingle`
  - W1 parou em 18749 de 20000 amostras pelo teto de 180s: o fsync por documento esta mais lento que o previsto
- `p2-Mongo-L2-100000-G1_InsertSingle`
  - W1 parou em 19285 de 20000 amostras pelo teto de 180s: o fsync por documento esta mais lento que o previsto
- `p2-Mongo-L2-500000-G1_InsertSingle`
  - W1 parou em 19104 de 20000 amostras pelo teto de 180s: o fsync por documento esta mais lento que o previsto
- `p2-Mongo-L3-10000-G1_InsertSingle`
  - W1 parou em 18165 de 20000 amostras pelo teto de 180s: o fsync por documento esta mais lento que o previsto
- `p2-Mongo-L3-100000-G1_InsertSingle`
  - W1 parou em 17925 de 20000 amostras pelo teto de 180s: o fsync por documento esta mais lento que o previsto
- `p2-Mongo-L3-500000-G1_InsertSingle`
  - W1 parou em 17693 de 20000 amostras pelo teto de 180s: o fsync por documento esta mais lento que o previsto
- `p2-Postgres-L3-500000-G4_Reads-cold`
  - Q5: o servidor registrou 3,605 us por execucao mas o cliente mediu 9,408 us, numa consulta de resultado minusculo: a diferenca (5,803 us) e grande demais para ser driver e rede. O contador de tempo do servidor provavelmente nao esta registrando a execucao desta consulta
- `p3-Mongo-L2-10000-G1_InsertSingle`
  - W1 parou em 19576 de 20000 amostras pelo teto de 180s: o fsync por documento esta mais lento que o previsto
- `p3-Mongo-L2-10000-G4_Reads`
  - Q5: o servidor registrou 531 us por execucao mas o cliente mediu 3,283 us, numa consulta de resultado minusculo: a diferenca (2,752 us) e grande demais para ser driver e rede. O contador de tempo do servidor provavelmente nao esta registrando a execucao desta consulta
- `p3-Mongo-L2-100000-G1_InsertSingle`
  - W1 parou em 18938 de 20000 amostras pelo teto de 180s: o fsync por documento esta mais lento que o previsto
- `p3-Mongo-L2-500000-G1_InsertSingle`
  - W1 parou em 18717 de 20000 amostras pelo teto de 180s: o fsync por documento esta mais lento que o previsto
- `p3-Mongo-L3-10000-G1_InsertSingle`
  - W1 parou em 18545 de 20000 amostras pelo teto de 180s: o fsync por documento esta mais lento que o previsto
- `p3-Mongo-L3-100000-G1_InsertSingle`
  - W1 parou em 18201 de 20000 amostras pelo teto de 180s: o fsync por documento esta mais lento que o previsto
- `p3-Mongo-L3-500000-G1_InsertSingle`
  - W1 parou em 17685 de 20000 amostras pelo teto de 180s: o fsync por documento esta mais lento que o previsto
- `p3-Postgres-L3-500000-G4_Reads-cold`
  - Q5: o servidor registrou 5,867 us por execucao mas o cliente mediu 15,141 us, numa consulta de resultado minusculo: a diferenca (9,274 us) e grande demais para ser driver e rede. O contador de tempo do servidor provavelmente nao esta registrando a execucao desta consulta


## 11. Figuras

### Tempo de engine por documento inserido vs escala

![Tempo de engine por documento inserido vs escala](figures/insert-engine-time-vs-scale.png)

### Trabalho de engine vs espera de durabilidade

![Trabalho de engine vs espera de durabilidade](figures/insert-work-vs-durability.png)

### CPU-segundos por mil documentos

![CPU-segundos por mil documentos](figures/insert-cpu-per-thousand.png)

### Bytes escritos em disco por documento

![Bytes escritos em disco por documento](figures/insert-write-bytes-per-doc.png)

### **Figura central:** tempo de engine por consulta × nível

![**Figura central:** tempo de engine por consulta × nível](figures/query-time-by-complexity.png)

### **Figura central:** custo de detoast — Q2 vs Q9 vs Q10

![**Figura central:** custo de detoast — Q2 vs Q9 vs Q10](figures/detoast-cost-q9-q10.png)

### Espaço em disco: dados e índices

![Espaço em disco: dados e índices](figures/disk-size-stacked.png)

### Compressão efetiva e chunks de TOAST por nível

![Compressão efetiva e chunks de TOAST por nível](figures/compression-and-toast-by-level.png)

### Tempo de construção de cada índice

![Tempo de construção de cada índice](figures/index-build-time.png)

### Gap Nível A vs Nível D: o custo de driver e serialização

![Gap Nível A vs Nível D: o custo de driver e serialização](figures/level-a-vs-level-d-gap.png)

### Vazão × clientes: Q2 (igualdade indexada)

![Vazão × clientes: Q2 (igualdade indexada)](figures/concurrency-Q2.png)

### Vazão × clientes: Q4 (containment em array)

![Vazão × clientes: Q4 (containment em array)](figures/concurrency-Q4.png)

### Vazão × clientes: Q10 (varredura completa)

![Vazão × clientes: Q10 (varredura completa)](figures/concurrency-Q10.png)

### Vazão × clientes: inserção unitária

![Vazão × clientes: inserção unitária](figures/concurrency-W1.png)

### Vazão × clientes: inserção em lote

![Vazão × clientes: inserção em lote](figures/concurrency-W2.png)


## 12. Metadados da rodada

| | |
|---|---|
| kernel | `6.18.58.1-microsoft-standard-WSL2` |
| CPU | AMD Ryzen 5 5500U with Radeon Graphics |
| imagem PostgreSQL | `postgres:18.7` |
| digest | `postgres@sha256:64c8b0d31e4ab6ea665e8426ea406a94bf52de3c05b3a4a8bf713704eefa9328` |
| imagem MongoDB | `mongo:8.3.18` |
| digest | `mongo@sha256:19ff07e5287e53fda5f44b72880109fda006d97f3120f512b10af9ccbf6c2b77` |
| runtime do harness | .NET 10.0.16 / linux-x64 |
| perfil de durabilidade | Durable |
| GC | workstation, não concorrente |
| `.wslconfig` | `[wsl2];memory=12GB;processors=10;swap=0;` |

Versões dos servidores: Mongo: `8.3.18` · Postgres: `PostgreSQL 18.7 (Debian 18.7-1.pgdg13+5) on x86_64-pc-linux-gnu, compiled by gcc (Debian 14.2.0-19) 14.2.0, 64-bit`

---

Dados crus em `results/raw/` · planos em `results/plans/` · configuração efetiva em `results/config/` · tabela tidy em `results/aggregated/tidy.csv`.
