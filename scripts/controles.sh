#!/usr/bin/env bash
# Medicoes de controle (ver harness/Bench/Controls.cs). Um SGBD de pe por vez, base nova por
# celula. Resumivel: pula o que ja tem arquivo em results/controles/.
set -uo pipefail
cd "$(dirname "$0")/.."
mkdir -p results/controles
celula() {  # tipo engine nivel escala variante rodada
    local tipo=$1 eng=$2 nivel=$3 esc=$4 var=$5 r=$6 nome=Postgres
    [[ $eng == mongo ]] && nome=Mongo
    local arq="results/controles/$tipo-$nome-$nivel-$esc-$var-r$r.json"
    [[ -s $arq ]] && { echo "pulando $arq"; return; }
    docker compose down -v --remove-orphans >/dev/null 2>&1
    docker compose up -d "$eng" >/dev/null 2>&1
    for _ in $(seq 120); do
        [[ $(docker inspect -f '{{.State.Health.Status}}' "jsonbench-$eng" 2>/dev/null) == healthy ]] && break; sleep 1
    done
    echo "$(date +%T) == $tipo $eng $nivel $esc $var r$r"
    docker compose --profile tools run --rm -e "BENCH_DB_CONTAINER_ID=$(docker compose ps -q "$eng")" bench \
        control --engine "$eng" --level "$nivel" --scale "$esc" --tipo "$tipo" --variante "$var" --pass "$r" 2>&1 \
        | grep -vE "Container|Network|Volume" || true
    [[ -s $arq ]] || echo "  !! FALHOU $arq"
    docker compose down -v --remove-orphans >/dev/null 2>&1
    sleep 10
}
if [[ ${1:-} == fumaca ]]; then
    celula misto postgres L1 10000 padrao 0; celula misto mongo L1 10000 padrao 0
    celula escrita postgres L1 10000 padrao 0; celula escrita mongo L1 10000 padrao 0; exit
fi
for n in L1 L2 L3; do celula misto postgres $n 100000 padrao 1; celula misto mongo $n 100000 padrao 1; done
for r in 1 2; do for n in L1 L2 L3; do
    celula escrita postgres $n 100000 padrao $r; celula escrita postgres $n 100000 sem_fpw $r; celula escrita mongo $n 100000 padrao $r
done; done
for n in L1 L2 L3; do celula misto postgres $n 500000 padrao 1; done
