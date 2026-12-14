#!/usr/bin/env bash
#
# Orquestrador da bancada. Roda NA DISTRO WSL, nunca dentro de um container.
#
# O container `bench` nao controla o Docker de proposito: mapear o socket para
# dentro dele seria fragil e privilegiado. Entao a divisao e esta -- este script
# sobe e derruba os SGBDs e o harness apenas mede uma celula e escreve em
# results/.
#
# RESUMIVEL POR EXIGENCIA, nao por conveniencia: uma passagem sao 60 celulas e
# varias horas, e nenhuma execucao longa num notebook sobrevive intacta a um reboot,
# a um erro numa celula ou a uma noite interrompida. O estado fica em disco e o
# resultado de cada celula e gravado assim que ela termina.
#
set -Eeuo pipefail

cd "$(dirname "${BASH_SOURCE[0]}")/.."
PROJECT_DIR="$(pwd)"

# ---- opcoes -----------------------------------------------------------------

PASS=1
QUICK=0
EXPLAIN=0
CONCURRENCY=0
SKIP_VERIFY=0
LIST_ONLY=0
FORCE=0
declare -a ONLY=()
# Celulas que falharam por motivo que NAO e quebra de paridade. A passagem segue
# (uma passagem sao varias horas sem ninguem olhando, e parar na primeira celula ruim
# jogaria fora o resto), mas o resumo final e o codigo de saida TEM de refletir
# as falhas -- uma rodada com celulas faltando que termina com rc=0 e uma
# rodada que parece completa e nao e.
declare -a FAILED_CELLS=()

usage() {
    cat <<'USAGE'
uso: ./scripts/run-all.sh [opcoes]

  --pass N          Numero da passagem (default 1). Passagens acumulam: a matriz
                    completa sai numa noite e o coeficiente de variacao se
                    acumula conforme voce adiciona noites.
  --quick           Rodada de fumaca: L1, 10k e 100k, G2a e G4, 5 repeticoes de
                    consulta. ~5 min. Use para desenvolvimento.
  --only PADRAO     Roda so as celulas cuja chave contem PADRAO. Pode repetir.
                    Ex.: --only mongo --only L3-500000
  --concurrency     Acrescenta a etapa de CONCORRENCIA (G5): leituras e escritas com
                    1, 4 e 16 clientes simultaneos, em L1 e L3 com 100k documentos.
                    Para rodar so ela: --concurrency --only G5
  --explain         Passagem do Nivel B (planos) em vez da cronometrada.
  --no-verify       Pula o portao de correcao. NAO use numa rodada de verdade.
  --force           Reexecuta celulas ja marcadas como concluidas.
  --list            Lista as celulas que seriam executadas e sai.
  -h, --help        Esta ajuda.

O portao de correcao roda PRIMEIRO, com as duas engines de pe. Se as consultas
divergirem entre elas, nada e medido: um indice de expressao do PostgreSQL nao
usado por incompatibilidade de tipo faria a consulta devolver menos linhas e
rodar mais rapido, e isso apareceria como vitoria.
USAGE
}

while [[ $# -gt 0 ]]; do
    case "$1" in
        --pass)       PASS="$2"; shift 2 ;;
        --quick)      QUICK=1; shift ;;
        --only)       ONLY+=("$2"); shift 2 ;;
        --concurrency) CONCURRENCY=1; shift ;;
        --explain)    EXPLAIN=1; shift ;;
        --no-verify)  SKIP_VERIFY=1; shift ;;
        --force)      FORCE=1; shift ;;
        --list)       LIST_ONLY=1; shift ;;
        -h|--help)    usage; exit 0 ;;
        *)            echo "opcao desconhecida: $1" >&2; usage; exit 1 ;;
    esac
done

# ---- matriz -----------------------------------------------------------------

# ATENCAO: a lista de grupos NAO pode se chamar GROUPS. GROUPS e variavel
# especial do bash (os gids do usuario atual); atribuir a ela e silenciosamente
# ignorado E aborta o resto do bloco, o que aqui engolia tambem o
# VERIFY_SCALE logo abaixo. O sintoma era "grupos: 1000 24 27 30 46 100 4 1001"
# seguido de "VERIFY_SCALE: unbound variable".
if [[ $QUICK -eq 1 ]]; then
    LEVELS=(L1)
    SCALES=(10000 100000)
    WORK_GROUPS=(G2a G4)
    VERIFY_SCALE=10000
else
    LEVELS=(L1 L2 L3)
    SCALES=(10000 100000 500000)
    WORK_GROUPS=(G1 G2a G4)   # um so tipo de insercao em lote, como no artigo
    VERIFY_SCALE=10000
fi

# Etapa de concorrencia (G5). Espelha Settings.ConcurrencyLevels, ConcurrencyScale e
# ConcurrencyClients em C#: se mudar la, mude aqui.
if [[ $QUICK -eq 1 ]]; then
    CONC_LEVELS=(L1)
    CONC_SCALE=10000
    CONC_CLIENTS=(1 4)
else
    CONC_LEVELS=(L1 L3)
    CONC_SCALE=100000
    CONC_CLIENTS=(1 4 16)
fi

# Consultas de cache frio: so em 500k, porque o restart custa ~10 s e rodar
# em todas as escalas seria mais tempo de restart que de medicao.
COLD_SCALES=(500000)

RESULTS="$PROJECT_DIR/results"
STATE_DIR="$RESULTS/state"
STATE="$STATE_DIR/pass-$PASS.done"
LOG_DIR="$RESULTS/logs"
mkdir -p "$STATE_DIR" "$LOG_DIR" "$RESULTS/raw" "$RESULTS/volumes"
touch "$STATE"

log() { printf '%s  %s\n' "$(date -u +%H:%M:%S)" "$*" | tee -a "$LOG_DIR/pass-$PASS.log"; }

# ---- metadados da maquina, coletados UMA vez --------------------------------
# Vao por variavel de ambiente para dentro do harness, que nao tem como ve-los.

collect_metadata() {
    export BENCH_PASS="$PASS"
    export BENCH_HOSTNAME="$(hostname)"
    export BENCH_KERNEL="$(uname -r)"
    export BENCH_CPU_MODEL="$(awk -F': ' '/^model name/{print $2; exit}' /proc/cpuinfo 2>/dev/null || echo desconhecido)"
    # `config --images` em vez de grep no JSON: o `config --format json` sai
    # INDENTADO ("image": "postgres:18", com espaco), e o regex que procurava
    # "image":"..." sem espaco nunca casava -- o nome da imagem saia vazio nos
    # metadados de toda celula.
    export BENCH_PG_IMAGE="$(docker compose config --images 2>/dev/null | grep -m1 postgres || true)"
    export BENCH_MONGO_IMAGE="$(docker compose config --images 2>/dev/null | grep -m1 mongo || true)"

    # O digest e o que torna a rodada reproduzivel: uma tag flutuante pode
    # apontar para outra imagem amanha.
    BENCH_PG_DIGEST="$(docker image inspect "${BENCH_PG_IMAGE:-postgres:18}" \
        --format '{{index .RepoDigests 0}}' 2>/dev/null || echo "")"
    BENCH_MONGO_DIGEST="$(docker image inspect "${BENCH_MONGO_IMAGE:-mongo:8}" \
        --format '{{index .RepoDigests 0}}' 2>/dev/null || echo "")"
    export BENCH_PG_DIGEST BENCH_MONGO_DIGEST

    # O .wslconfig vive no perfil do usuario do WINDOWS, cujo nome nao e
    # necessariamente o do usuario Linux -- entao procura em vez de montar o
    # caminho. E metadado: se nao achar, a rodada segue.
    local wslconf
    wslconf="$(ls /mnt/c/Users/*/.wslconfig 2>/dev/null | head -1 || true)"
    if [[ -n "$wslconf" && -f "$wslconf" ]]; then
        export BENCH_WSLCONFIG="$(tr '\n' ';' < "$wslconf")"
    fi
}

# ---- ciclo de vida dos containers -------------------------------------------

service_of() { [[ "$1" == "postgres" ]] && echo postgres || echo mongo; }

datadir_of() {
    [[ "$1" == "postgres" ]] && echo /var/lib/postgresql/data || echo /data/db
}

wait_healthy() {
    local svc="$1" tries=0 status=""
    while (( tries < 120 )); do
        local cid
        cid="$(docker compose ps -q "$svc" 2>/dev/null || true)"
        if [[ -n "$cid" ]]; then
            status="$(docker inspect --format '{{if .State.Health}}{{.State.Health.Status}}{{else}}none{{end}}' "$cid" 2>/dev/null || echo "")"
            [[ "$status" == "healthy" ]] && return 0
            if [[ "$status" == "unhealthy" ]]; then
                log "  ! $svc ficou unhealthy"
                docker compose logs --tail 40 "$svc" | tee -a "$LOG_DIR/pass-$PASS.log"
                return 1
            fi
        fi
        sleep 1
        (( tries++ ))
    done
    log "  ! $svc nao ficou healthy em 120 s (ultimo estado: ${status:-desconhecido})"
    return 1
}

engine_up() {
    local svc; svc="$(service_of "$1")"
    # SO UM SGBD DE PE POR VEZ -- sem disputa de CPU ou de I/O entre as engines.
    docker compose down -v --remove-orphans >/dev/null 2>&1 || true
    docker compose up -d "$svc" >/dev/null
    wait_healthy "$svc"
}

engine_down() {
    # down -v destroi o volume: initdb/dbpath novos na proxima celula, zero
    # vazamento de estado entre celulas e entre rodadas.
    docker compose down -v --remove-orphans >/dev/null 2>&1 || true
}

# Pegada REAL do volume. Inclui WAL, journal e tudo que pg_table_size e
# storageSize nao contam -- e o numero que responde "quanto disco isso custa de
# verdade". Lido de dentro do proprio container, que e onde o volume esta
# montado.
volume_bytes() {
    local engine="$1" svc dir
    svc="$(service_of "$engine")"
    dir="$(datadir_of "$engine")"
    docker compose exec -T "$svc" du -sb "$dir" 2>/dev/null | awk '{print $1}' || echo 0
}

# ---- execucao de uma celula --------------------------------------------------

cell_key() {
    local engine="$1" level="$2" scale="$3" group="$4" extra="${5:-}"
    echo "p$PASS-$engine-$level-$scale-$group$extra"
}

is_done() { grep -qxF "$1" "$STATE" 2>/dev/null; }
mark_done() { echo "$1" >> "$STATE"; }

matches_filter() {
    (( ${#ONLY[@]} == 0 )) && return 0
    local key="$1" pat
    for pat in "${ONLY[@]}"; do
        [[ "$key" == *"$pat"* ]] && return 0
    done
    return 1
}

run_cell() {
    local engine="$1" level="$2" scale="$3" group="$4" cold="${5:-0}" clients="${6:-0}"
    local extra=""
    (( clients > 0 )) && extra="-c${clients}"
    (( cold == 1 )) && extra="${extra}-cold"
    local key; key="$(cell_key "$engine" "$level" "$scale" "$group" "$extra")"

    matches_filter "$key" || return 0

    if is_done "$key" && (( FORCE == 0 )); then
        log "pulando $key (ja concluida)"
        return 0
    fi

    if (( LIST_ONLY == 1 )); then
        echo "$key"
        return 0
    fi

    log "=== $key ==="
    local t0=$SECONDS

    if ! engine_up "$engine"; then
        log "  ! $key abortada: o SGBD nao subiu"
        return 0
    fi

    # Id do container do SGBD, para o harness achar o cgroup dele. O harness roda
    # com `cgroup: host` (ver docker-compose.yml) e procura docker/<id> em
    # /sys/fs/cgroup. Nao da para montar o caminho aqui: no Docker Desktop com
    # WSL2 os containers rodam no namespace da distro docker-desktop, e o
    # /sys/fs/cgroup desta distro nao contem os cgroups deles.
    local cid; cid="$(docker compose ps -q "$(service_of "$engine")")"

    local cmd=(run --engine "$engine" --level "$level" --scale "$scale" \
               --group "$group" --pass "$PASS")
    (( cold == 1 )) && cmd+=(--cold)
    (( clients > 0 )) && cmd+=(--clients "$clients")

    # A etapa de concorrencia roda o harness com 4 CPUs e 5 GB (2 e 2 nas demais): com 16
    # clientes o harness e o banco disputam CPU, e um cliente saturado mediria o harness;
    # e 16 lotes de documentos de L3 nao cabem em 2 GB.
    local harness_cpus=2.0 harness_mem=2g
    (( clients > 0 )) && { harness_cpus=4.0; harness_mem=5g; }

    local rc=0
    BENCH_CPUS="$harness_cpus" BENCH_MEM="$harness_mem" docker compose --profile tools run --rm \
        -e "BENCH_DB_CONTAINER_ID=$cid" \
        -e "BENCH_PASS=$PASS" \
        -e "BENCH_HOSTNAME=${BENCH_HOSTNAME:-}" \
        -e "BENCH_KERNEL=${BENCH_KERNEL:-}" \
        -e "BENCH_CPU_MODEL=${BENCH_CPU_MODEL:-}" \
        -e "BENCH_PG_IMAGE=${BENCH_PG_IMAGE:-}" \
        -e "BENCH_PG_DIGEST=${BENCH_PG_DIGEST:-}" \
        -e "BENCH_MONGO_IMAGE=${BENCH_MONGO_IMAGE:-}" \
        -e "BENCH_MONGO_DIGEST=${BENCH_MONGO_DIGEST:-}" \
        -e "BENCH_WSLCONFIG=${BENCH_WSLCONFIG:-}" \
        bench "${cmd[@]}" 2>&1 | tee -a "$LOG_DIR/pass-$PASS.log" || rc=$?

    if (( rc == 2 )); then
        log "  !! PARIDADE QUEBRADA em $key. Interrompendo a passagem: medir sob"
        log "     configuracao fora da matriz produz numero que parece valido e nao e."
        engine_down
        exit 2
    fi

    if (( rc != 0 )); then
        log "  ! $key falhou com codigo $rc; nao marcada como concluida"
        FAILED_CELLS+=("$key (codigo $rc)")
        engine_down
        return 0
    fi

    # pegada do volume ANTES de destrui-lo
    local vb; vb="$(volume_bytes "$engine")"
    printf '{"key":"%s","volume_bytes":%s}\n' "$key" "${vb:-0}" \
        > "$RESULTS/volumes/$key.json"
    log "  volume: $(( ${vb:-0} / 1024 / 1024 )) MiB"

    engine_down
    mark_done "$key"
    log "  concluida em $(( SECONDS - t0 ))s"

    # O notebook dissipa calor antes da proxima medicao. Throttling termico e
    # ameaca real nesta maquina, e e tambem o motivo de o Nivel C existir.
    if (( LIST_ONLY == 0 )); then
        sleep "${BENCH_COOLDOWN:-20}"
    fi
}

# ---- portao de correcao ------------------------------------------------------
#
# AS DUAS ENGINES DE PE AO MESMO TEMPO, de proposito: aqui nao se mede tempo, so
# correcao, entao disputa de CPU e irrelevante. E tem de rodar antes de qualquer
# medicao.

verify_gate() {
    local level="$1" scale="$2"
    log "=== portao de correcao: $level com $scale documentos ==="

    docker compose down -v --remove-orphans >/dev/null 2>&1 || true
    docker compose up -d postgres mongo >/dev/null
    wait_healthy postgres || return 1
    wait_healthy mongo || return 1

    local rc=0
    docker compose --profile tools run --rm bench \
        verify --level "$level" --scale "$scale" 2>&1 \
        | tee -a "$LOG_DIR/pass-$PASS.log" || rc=$?

    docker compose down -v --remove-orphans >/dev/null 2>&1 || true
    return $rc
}

# ---- principal ---------------------------------------------------------------

main() {
    command -v docker >/dev/null || { echo "docker nao encontrado" >&2; exit 1; }

    # O projeto tem de estar DENTRO do filesystem do WSL. Bind mounts para
    # caminhos Windows passam por drvfs/9p, e ler um JSONL de ~1,5 GB por ali
    # dominaria o tempo medido.
    if [[ "$PROJECT_DIR" == /mnt/* ]]; then
        cat >&2 <<'MSG'
ERRO: o projeto esta em /mnt/..., ou seja no filesystem do Windows via drvfs/9p.
As medicoes nao valeriam: o I/O do bind mount dominaria o tempo medido.
Copie o projeto para dentro do WSL (ver scripts/setup-wsl.md) e rode de la.
MSG
        exit 1
    fi

    collect_metadata

    log "passagem $PASS | niveis: ${LEVELS[*]} | escalas: ${SCALES[*]} | grupos: ${WORK_GROUPS[*]}"
    log "$(if (( QUICK )); then echo 'modo --quick (rodada de fumaca)'; else echo 'matriz completa'; fi)"
    (( ${#ONLY[@]} )) && log "filtro --only: ${ONLY[*]}"

    if (( LIST_ONLY == 0 )); then
        log "construindo a imagem do harness"
        docker compose --profile tools build bench 2>&1 | tail -3 | tee -a "$LOG_DIR/pass-$PASS.log"
    fi

    # ---- 1. portao de correcao ----
    if (( SKIP_VERIFY == 0 && LIST_ONLY == 0 && EXPLAIN == 0 )); then
        for level in "${LEVELS[@]}"; do
            if ! verify_gate "$level" "$VERIFY_SCALE"; then
                log "!! portao de correcao REPROVADO em $level."
                log "   Nenhuma medicao vale enquanto isto nao fechar."
                exit 1
            fi
        done
    fi

    # ---- 2. passagem do Nivel B, se pedida ----
    if (( EXPLAIN == 1 )); then
        for scale in "${SCALES[@]}"; do
        for level in "${LEVELS[@]}"; do
            for engine in postgres mongo; do
                local key="p$PASS-$engine-$level-$scale-explain"
                matches_filter "$key" || continue
                if is_done "$key" && (( FORCE == 0 )); then continue; fi
                (( LIST_ONLY == 1 )) && { echo "$key"; continue; }

                log "=== $key ==="
                engine_up "$engine" || continue
                if docker compose --profile tools run --rm bench \
                    explain --engine "$engine" --level "$level" --scale "$scale" \
                    2>&1 | tee -a "$LOG_DIR/pass-$PASS.log"; then mark_done "$key"
                else log "  !! $key falhou"; fi
                engine_down
            done
        done
        done
        log "passagem de planos concluida"
        return 0
    fi

    # ---- 3. matriz cronometrada ----
    #
    # Ordem das engines RANDOMIZADA por passagem: se o PostgreSQL rodasse sempre
    # primeiro, ele mediria com a maquina fria e o Mongo com ela quente, em todas
    # as celulas. Isso seria um vies sistematico do tamanho do throttling termico.
    local -a engines
    if (( RANDOM % 2 == 0 )); then engines=(postgres mongo); else engines=(mongo postgres); fi
    log "ordem das engines nesta passagem: ${engines[*]}"

    for level in "${LEVELS[@]}"; do
        for scale in "${SCALES[@]}"; do
            for group in "${WORK_GROUPS[@]}"; do
                for engine in "${engines[@]}"; do
                    run_cell "$engine" "$level" "$scale" "$group"
                done
            done

            # variante de cache frio, so nas escalas grandes
            for cs in "${COLD_SCALES[@]}"; do
                if [[ "$scale" == "$cs" ]]; then
                    for engine in "${engines[@]}"; do
                        run_cell "$engine" "$level" "$scale" G4 1
                    done
                fi
            done
        done
    done

    # ---- etapa de concorrencia (G5), so com --concurrency ----------------------
    if (( CONCURRENCY == 1 )); then
        log "=== etapa de concorrencia: clientes ${CONC_CLIENTS[*]} | niveis ${CONC_LEVELS[*]} | $CONC_SCALE documentos ==="
        local level group clients engine
        for level in "${CONC_LEVELS[@]}"; do
            for group in G5r G5w; do
                for clients in "${CONC_CLIENTS[@]}"; do
                    for engine in "${engines[@]}"; do
                        run_cell "$engine" "$level" "$CONC_SCALE" "$group" 0 "$clients"
                    done
                done
            done
        done
    fi

    if (( LIST_ONLY == 1 )); then return 0; fi

    local total; total="$(wc -l < "$STATE")"
    log "passagem $PASS concluida: $total celulas em results/raw/"
    log "gerando relatorio"
    docker compose --profile tools run --rm --entrypoint /opt/report/BenchReport bench \
        2>&1 | tail -20 | tee -a "$LOG_DIR/pass-$PASS.log" || \
        log "  ! o relatorio falhou; os dados crus estao intactos em results/raw/"

    if (( ${#FAILED_CELLS[@]} > 0 )); then
        log ""
        log "!! ${#FAILED_CELLS[@]} celula(s) FALHARAM e nao entram nos resultados:"
        local f
        for f in "${FAILED_CELLS[@]}"; do log "   - $f"; done
        log "   Rode de novo o mesmo comando: so as celulas faltantes serao refeitas."
        return 1
    fi
}

trap 'engine_down' EXIT
main "$@"
