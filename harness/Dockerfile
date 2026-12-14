# =============================================================================
#  Imagem do harness.
#
#  Multi-stage, e PUBLICA o binario no build em vez de rodar `dotnet run`.
#  Sem isso as 120 celulas de uma passagem recompilariam o projeto 120 vezes, e
#  o tempo de JIT da primeira execucao entraria nas primeiras medicoes de cada
#  celula.
# =============================================================================

# -----------------------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Restore em camada separada: os .csproj mudam muito menos que o codigo, entao
# o cache do Docker poupa o download dos pacotes em cada rebuild.
# O Directory.Build.props precisa vir junto porque e avaliado no restore (no
# Linux ele e inerte: so redireciona a saida no Windows, por causa do MAX_PATH).
COPY Directory.Build.props ./
COPY harness/Bench/Bench.csproj               harness/Bench/
COPY harness/Bench.Report/Bench.Report.csproj harness/Bench.Report/
# O -p:PublishReadyToRun=true TEM de estar no restore, nao so no publish: e ele
# que baixa o runtime pack do crossgen2. Sem ele o publish abaixo morre com
# NETSDK1094 ("a valid runtime package was not found"), porque o --no-restore o
# impede de buscar o pacote na hora.
RUN dotnet restore harness/Bench/Bench.csproj               -r linux-x64 \
      -p:PublishReadyToRun=true \
 && dotnet restore harness/Bench.Report/Bench.Report.csproj -r linux-x64

COPY harness/Bench/        harness/Bench/
COPY harness/Bench.Report/ harness/Bench.Report/

# ReadyToRun: compila AOT os metodos do assembly, para que a primeira execucao
# de cada celula nao pague JIT. Os laços quentes ainda sao re-otimizados pelo
# tiered JIT, e o warmup de cada fase medida absorve o resto.
RUN dotnet publish harness/Bench/Bench.csproj \
      -c Release -r linux-x64 --no-self-contained --no-restore \
      -p:PublishReadyToRun=true \
      -o /app/bench \
 && dotnet publish harness/Bench.Report/Bench.Report.csproj \
      -c Release -r linux-x64 --no-self-contained --no-restore \
      -o /app/report

# -----------------------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/runtime:10.0 AS runtime

# mongodb-database-tools: o `mongoimport` da carga nativa em massa (W3).
# A versao e ARG de proposito -- um 404 aqui falha o build de forma ALTA e
# visivel, que e melhor que uma versao silenciosamente velha. Para descobrir a
# atual: https://www.mongodb.com/try/download/database-tools
ARG MONGO_TOOLS_VERSION=100.13.0
ARG MONGO_TOOLS_PLATFORM=debian12-x86_64

# libfontconfig1: o ScottPlot renderiza via SkiaSharp e a renderizacao de texto
# em Linux precisa dele. Sem isso as figuras saem sem rotulo de eixo.
# libgssapi-krb5-2: o Npgsql tenta carregar GSSAPI no handshake mesmo sem auth
# Kerberos. Sem a lib ele imprime "Cannot load library libgssapi_krb5.so.2" em
# TODA execucao -- inofensivo, mas poluiria a saida das 120 celulas e pode
# esconder um erro de verdade no meio do ruido.
RUN set -eux; \
    apt-get update; \
    apt-get install -y --no-install-recommends \
        ca-certificates curl libfontconfig1 libgssapi-krb5-2 procps; \
    curl -fsSL -o /tmp/tools.tgz \
      "https://fastdl.mongodb.org/tools/db/mongodb-database-tools-${MONGO_TOOLS_PLATFORM}-${MONGO_TOOLS_VERSION}.tgz"; \
    tar -xzf /tmp/tools.tgz -C /tmp; \
    install -m 0755 /tmp/mongodb-database-tools-*/bin/mongoimport /usr/local/bin/mongoimport; \
    rm -rf /tmp/tools.tgz /tmp/mongodb-database-tools-*; \
    mongoimport --version; \
    apt-get purge -y --auto-remove curl; \
    rm -rf /var/lib/apt/lists/*

COPY --from=build /app/bench  /opt/bench/
COPY --from=build /app/report /opt/report/

# Politica de GC, repetida em runtime para o caso de a imagem rodar fora do
# compose. Harness de cliente unico sequencial: GC workstation nao concorrente
# da pausas deterministicas e nao mantem thread de GC roubando CPU do container
# do SGBD. Ver docs/metodologia.md.
ENV DOTNET_gcServer=0 \
    DOTNET_gcConcurrent=0 \
    DOTNET_TieredCompilation=1 \
    DOTNET_TC_QuickJitForLoops=0 \
    DOTNET_EnableDiagnostics=0 \
    DOTNET_NOLOGO=1 \
    BENCH_RESULTS=/work/results \
    BENCH_DATASETS=/work/datasets \
    PATH="/opt/bench:${PATH}"

WORKDIR /work

# Nao roda como root: o container escreve em /work/results, que e bind mount do
# diretorio do projeto dentro do WSL. O uid 1000 e o do usuario padrao da
# distro, entao os arquivos de resultado saem com o dono certo no host.
#
# Nao criamos o usuario: a imagem base do .NET 10 e Ubuntu e JA traz um usuario
# em uid 1000 (`ubuntu`), entao `useradd -u 1000` falha com "UID 1000 is not
# unique". O que importa aqui nao e o nome e sim o uid, entao reaproveitamos o
# que ja existe em vez de brigar com a imagem.
RUN mkdir -p /work/results /work/datasets \
 && chown -R 1000:1000 /work
USER 1000

ENTRYPOINT ["/opt/bench/Bench"]
CMD ["--help"]
