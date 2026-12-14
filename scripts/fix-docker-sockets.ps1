# Limpa sockets AF_UNIX obsoletos do Docker Desktop.
#
# Sintoma: o backend morre no start com
#   "listening on unix://...sock: rename ...sock ...sock.stale:
#    Nao e possivel o acesso ao arquivo pelo sistema."
# Sao reparse points orfaos de um start anterior que travou. Delete direto e
# fsutil reparsepoint delete devolvem erro 1920; renomear o DIRETORIO funciona.

$ErrorActionPreference = 'Continue'
$stamp = Get-Date -Format yyyyMMdd-HHmmss

# 1. descobrir os diretorios que contem socket obsoleto
$dirs = @()
foreach ($raiz in @($env:LOCALAPPDATA, $env:APPDATA)) {
    Get-ChildItem -LiteralPath $raiz -Directory -Force -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -like '*ocker*' -or $_.Name -like '*sailor*' } |
        ForEach-Object {
            Get-ChildItem -LiteralPath $_.FullName -Recurse -Force -File -ErrorAction SilentlyContinue |
                Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint } |
                ForEach-Object { $dirs += $_.DirectoryName }
        }
}
$dirs = $dirs | Sort-Object -Unique

if (-not $dirs) { Write-Output 'nenhum socket obsoleto'; exit 0 }

foreach ($d in $dirs) {
    $nome = Split-Path $d -Leaf

    # diretorio .stale de uma limpeza anterior: tentar remover de vez
    if ($nome -like '*.stale-*') {
        try {
            Remove-Item -LiteralPath $d -Recurse -Force -ErrorAction Stop
            Write-Output "  apagado antigo: $nome"
        } catch {
            Write-Output "  deixado para tras (inofensivo): $nome"
        }
        continue
    }

    $novo = "$nome.stale-$stamp"
    try {
        Rename-Item -LiteralPath $d -NewName $novo -Force -ErrorAction Stop
        New-Item -ItemType Directory -Path $d -Force | Out-Null
        Write-Output "  limpo: $d"
        # o diretorio renomeado nao serve mais a ninguem; tentar apagar agora
        $velho = Join-Path (Split-Path $d -Parent) $novo
        try { Remove-Item -LiteralPath $velho -Recurse -Force -ErrorAction Stop } catch { }
    } catch {
        Write-Output "  FALHOU: $d -> $($_.Exception.Message)"
    }
}

$resta = 0
foreach ($raiz in @($env:LOCALAPPDATA, $env:APPDATA)) {
    Get-ChildItem -LiteralPath $raiz -Directory -Force -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -like '*ocker*' -or $_.Name -like '*sailor*' } |
        ForEach-Object {
            $resta += @(Get-ChildItem -LiteralPath $_.FullName -Recurse -Force -File -ErrorAction SilentlyContinue |
                Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint }).Count
        }
}
Write-Output "sockets obsoletos restantes: $resta"
