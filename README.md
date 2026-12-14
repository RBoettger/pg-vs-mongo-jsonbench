# Benchmark PostgreSQL (JSONB) vs MongoDB — dados semiestruturados

Bancada reproduzível que mede o desempenho de **PostgreSQL 18** e **MongoDB 8** na
manipulação de documentos JSON, em **inserções** e **consultas**, em
**10 mil / 100 mil / 500 mil** de documentos e em **três níveis de
complexidade** (~2,5 KB, ~16 KB, ~64 KB).

Dois requisitos governam o projeto, e nenhum deles é o benchmark em si:

1. **Paridade de configuração.** Nenhuma engine pode ganhar ou perder por
   configuração desigual. O risco é concreto: nos defaults, num container de 4 GB o
   MongoDB dimensiona o cache do WiredTiger em ~1,5 GB enquanto o `shared_buffers`
   do PostgreSQL fica em 128 MB — 12× de vantagem antes de medir qualquer coisa.
   São **32 parâmetros conferidos no PostgreSQL e 8 no MongoDB**, a cada célula,
   e uma linha fora do esperado **aborta a medição**.
   Ver [docs/paridade.md](docs/paridade.md).
2. **Medir apenas os SGBDs.** A métrica primária sai de contadores **dentro do
   processo do servidor**, não de um cronômetro no cliente.
   Ver [docs/metodologia.md](docs/metodologia.md).

E uma terceira coisa, que é o que separa uma bancada de um anúncio:
[docs/ameacas-a-validade.md](docs/ameacas-a-validade.md) lista onde este trabalho
pode estar errado, incluindo as assimetrias que **não têm correção** e favorecem
uma das engines.

## Como rodar a bancada

O WSL2 precisa ser habilitado uma vez, com privilégio de administrador e um reboot:
**[scripts/setup-wsl.md](scripts/setup-wsl.md)**, que também traz o diagnóstico dos
dois modos de falha que aparecem na prática — o **socket obsoleto** que impede o
daemon de subir (resolvido por `scripts/fix-docker-sockets.ps1`) e a **integração
com o WSL** que não liga sozinha. Depois, dentro da distro:

```bash
cp .env.example .env
docker compose build bench

./scripts/run-all.sh --list      # mostra as celulas sem executar nada
./scripts/run-all.sh --quick     # ~5 min, prova o encanamento de ponta a ponta
./scripts/run-all.sh             # matriz completa: 96 celulas (90 + 6 de cache frio), varias horas
./scripts/run-all.sh --concurrency   # acrescenta 24 celulas: 1, 4 e 16 clientes simultaneos
```

O runner é **resumável por exigência, não por conveniência**: uma passagem são 96
células e várias horas, e nenhuma execução longa num notebook sobrevive intacta a um
reboot. O estado fica em `results/state/`, cada célula é gravada assim que termina,
e repetir o comando continua de onde parou.

| opção | efeito |
|---|---|
| `--pass N` | número da passagem; passagens acumulam e produzem o CV |
| `--only PADRÃO` | só as células cuja chave contém o padrão (repetível) |
| `--explain` | passagem separada de planos de execução (Nível B) |
| `--no-verify` | pula o portão de correção (não recomendado) |
| `--force` | refaz células já concluídas |
| `--list` | lista e sai |

O projeto precisa ficar **dentro do filesystem do WSL**, nunca em `/mnt/c/...` —
bind mounts para caminhos Windows passam por 9p e dominariam o tempo medido. O
`run-all.sh` se recusa a rodar de `/mnt/*`.

### Quanto tempo leva

**Estimativa por extrapolação, não medida:** ~12–16 h por passagem, com margem de ±50 %.
Base: os tempos medidos até 100k (L1) e em 10k (L2 e L3), escalados linearmente. A maior
parte **não é consulta**: é carga de dados (cada grupo recria a base e a recarrega), e em
L3 o tempo de parede é dominado pela geração e pelo parse dos documentos **no cliente**
(no Mongo L3 com 10k: 55 s de parede para 3 s de tempo de engine). Para trocar a
estimativa por um número, rode `./scripts/run-all.sh --only L3-100000` e extrapole.

### Concorrência

A etapa opcional `--concurrency` mede **vazão com 1, 4 e 16 clientes simultâneos** (L1 e L3, 100k
documentos): Q2, Q4, Q10 nas leituras e inserção unitária e em lote nas escritas. São 24 células
extras, em torno de 2 a 3 horas (estimativa por extrapolação). Para rodar só ela:

```bash
./scripts/run-all.sh --concurrency --only G5
```

Detalhes e limites em [docs/metodologia.md](docs/metodologia.md), seção 9, e
[docs/ameacas-a-validade.md](docs/ameacas-a-validade.md), seção 2.13.

## Comandos do harness

Para rodar uma célula ou inspecionar algo à mão:

```bash
docker compose --profile tools run --rm bench catalog                 # as 10 consultas, par PG/Mongo
docker compose --profile tools run --rm bench verify --level L1 --scale 10000
docker compose --profile tools run --rm bench run --engine postgres --level L2 --scale 100000 --group g4
docker compose --profile tools run --rm bench run --engine mongo --level L1 --scale 100000 --group g5r --clients 4
docker compose --profile tools run --rm bench explain --engine mongo --level L3 --scale 10000
```

`catalog` imprime cada consulta com o SQL, os parâmetros, a operação equivalente no
Mongo, o índice esperado dos dois lados e a justificativa de existir. `verify` sobe
**as duas** engines e compara contagem e checksum das 10 consultas — é o portão de
correção, e roda antes de qualquer medição.

## O que já roda sem banco de dados

O gerador de documentos, o catálogo de consultas, o conferidor de paridade e a
matemática de percentis não dependem de Docker nem de WSL:

```powershell
dotnet test harness\Bench.Tests\Bench.Tests.csproj -c Release
```

**177 testes, sem banco vivo.** Entre eles, os de
[`CaptureTests.cs`](harness/Bench.Tests/CaptureTests.cs) quebram a paridade de
propósito, uma linha por vez, para provar que o conferidor pega cada tipo de
quebra — inclusive o caso em que o valor está certo mas veio do default. Um
conferidor que aprova tudo é pior que nenhum: daria a aparência de prova sem a
prova.

> Não passe `--nologo` nem outras opções do `dotnet test` clássico: com o
> Microsoft.Testing.Platform elas são repassadas ao executável de teste, que as
> rejeita, e o resultado é **"zero testes executados" com código de saída 5** —
> um falso silêncio em vez de um erro claro.

```powershell
dotnet run --project harness\Bench\Bench.csproj -c Release -- gen-stats --n 3000
```

```powershell
dotnet run --project harness\Bench\Bench.csproj -c Release -- gen-budget
```

```powershell
dotnet run --project harness\Bench\Bench.csproj -c Release -- catalog
```

`gen-stats` levanta o histograma de tamanho e confirma que **todo** documento
respeita o piso do seu nível; `gen-budget` mostra onde cada nível gasta bytes e
quantas folhas tem por documento. Um documento de exemplo de cada nível está em
[docs/exemplos/](docs/exemplos/).

## Saídas

Ao fim de uma passagem o `run-all.sh` gera o relatório; para regerar sem medir de
novo:

```bash
docker compose --profile tools run --rm --entrypoint /opt/report/BenchReport bench
```

| caminho | conteúdo |
|---|---|
| `results/relatorio.md` | o relatório, com a prova de paridade e o que **não** foi medido |
| `results/figures/*.png` | 15 figuras, inclusive as duas centrais: tempo por consulta × nível, e custo de detoast |
| `results/aggregated/tidy.csv` | uma linha por medida: `pass, engine, complexity, scale, group, workload, query_id, measure_level, metric, value` |
| `results/aggregated/consolidado.csv` | média entre passagens, com CV e marcação de célula instável |
| `results/aggregated/lotes.csv` | série temporal de vazão, que expõe as paradas de checkpoint |
| `results/raw/*.json` | o registro completo de cada célula |
| `results/plans/` | planos de execução (Nível B) |
| `results/config/` | configuração efetiva de cada célula — a prova auditável de paridade |

## Estrutura

| diretório | conteúdo |
|---|---|
| `infra/` | `postgresql.conf`, `mongod.conf` e `init.sql` — a matriz de paridade |
| `harness/Bench/` | núcleo: gerador, adapters, contadores, catálogo de consultas |
| `harness/Bench.Report/` | agregação e figuras (o único projeto com ScottPlot) |
| `harness/Bench.Tests/` | 177 testes que rodam sem banco vivo |
| `scripts/` | orquestração das células e preparação do ambiente |
| `docs/` | metodologia, paridade, ameaças à validade, exemplos |
| `results/` | saída (ignorado pelo git) |

`global.json` fixa o SDK e seleciona o runner Microsoft.Testing.Platform (o xunit v3
roda sobre ele, e o `dotnet test` do SDK 10 precisa do opt-in explícito).
`Directory.Build.props` manda a saída de build para um caminho curto no Windows: o
ScottPlot traz binários nativos de toda plataforma e o limite de 260 caracteres de
caminho estoura num diretório de projeto um pouco profundo.

Documentação e relatório em **português**; identificadores de código em inglês.

## Limpeza

```bash
./scripts/clean.sh               # down -v + prune
./scripts/clean.sh --all         # tambem apaga results/ e datasets/
./scripts/clean.sh --compact     # imprime o procedimento de compactacao do .vhdx
```

O `.vhdx` do WSL2 **não encolhe sozinho** quando os volumes são destruídos: cresce
até o pico (~15–25 GB numa célula L3@500k, estimativa) e fica. `--compact` documenta o
`wsl --shutdown` + `Optimize-VHD` para recuperar o espaço ao fim da bancada.
