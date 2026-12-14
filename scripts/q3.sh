#!/usr/bin/env bash
# Verificacao da Q3 (indice) e do track_planning. Usa a funcao celula() de controles.sh.
set -uo pipefail
cd "$(dirname "$0")/.."
eval "$(sed -n '/^celula() {/,/^}/p' scripts/controles.sh)"
mkdir -p results/controles
for esc in 10000 100000 500000; do for n in L1 L2 L3; do
    celula q3 postgres $n $esc padrao 1; celula q3 mongo $n $esc padrao 1
done; done
echo "FIM q3 $(date -Is)"
