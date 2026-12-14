#!/usr/bin/env bash
#
# Limpeza da bancada, e a parte que a maioria dos projetos esquece: o .vhdx do
# WSL2 NAO ENCOLHE SOZINHO quando os volumes do Docker sao destruidos. Ele cresce
# ate o pico e fica.
#
# O pico transitorio desta bancada e ~15-25 GB (uma celula L3 com 500k), e
# `docker compose down -v` devolve o espaco para dentro da VM mas nao para o
# Windows. Sem compactar, 40 GB ficam presos no disco C: depois da bancada.
#
set -Eeuo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/.."

KEEP_RESULTS=1
COMPACT=0

usage() {
    cat <<'USAGE'
uso: ./scripts/clean.sh [opcoes]

  --all        Apaga tambem results/ e datasets/. Por padrao os resultados ficam.
  --compact    Imprime o procedimento de compactacao do .vhdx (roda no Windows,
               nao aqui: precisa que a VM esteja desligada).
  -h, --help   Esta ajuda.
USAGE
}

while [[ $# -gt 0 ]]; do
    case "$1" in
        --all)     KEEP_RESULTS=0; shift ;;
        --compact) COMPACT=1; shift ;;
        -h|--help) usage; exit 0 ;;
        *) echo "opcao desconhecida: $1" >&2; usage; exit 1 ;;
    esac
done

echo "derrubando containers e destruindo volumes"
docker compose --profile tools down -v --remove-orphans 2>/dev/null || true

echo "volumes remanescentes do projeto:"
docker volume ls --filter 'name=jsonbench' --format '  {{.Name}}' || true

echo "liberando camadas e cache de build nao usados"
docker system prune -f >/dev/null 2>&1 || true

if (( KEEP_RESULTS == 0 )); then
    echo "apagando results/ e datasets/"
    find results -mindepth 1 ! -name '.gitkeep' -delete 2>/dev/null || true
    find datasets -mindepth 1 ! -name '.gitkeep' -delete 2>/dev/null || true
else
    echo "results/ e datasets/ preservados (use --all para apagar)"
    du -sh results datasets 2>/dev/null || true
fi

echo
echo "espaco em disco dentro da VM:"
df -h / | tail -1

if (( COMPACT == 1 )); then
    cat <<'MSG'

================================================================================
 COMPACTACAO DO .vhdx -- rodar NO WINDOWS, em PowerShell como administrador
================================================================================

O disco virtual do WSL2 cresceu ate o pico da bancada e nao encolhe sozinho.
Primeiro desligue a VM, do Windows:

    wsl --shutdown

Ache o .vhdx (o caminho varia com a forma de instalacao da distro):

    Get-ChildItem -Path $env:LOCALAPPDATA\Packages,$env:LOCALAPPDATA\wsl `
        -Filter ext4.vhdx -Recurse -ErrorAction SilentlyContinue |
        Select-Object FullName, @{N='GB';E={[math]::Round($_.Length/1GB,1)}}

Com Hyper-V disponivel (Windows Pro), um comando resolve:

    Optimize-VHD -Path '<caminho>\ext4.vhdx' -Mode Full

Sem Hyper-V, via diskpart -- o `attach ... readonly` e o que torna a operacao
segura, e o `select vdisk` tem de vir antes do `compact`:

    diskpart
      select vdisk file="<caminho>\ext4.vhdx"
      attach vdisk readonly
      compact vdisk
      detach vdisk
      exit

Confira o tamanho depois. Se nao caiu, a VM provavelmente ainda estava de pe
quando o comando rodou: refaca o `wsl --shutdown` e espere uns 10 segundos.
================================================================================
MSG
fi

echo "limpeza concluida"
