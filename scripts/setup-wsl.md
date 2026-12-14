# Preparar o ambiente (WSL2 + Docker)

Único passo manual do projeto. Precisa de **PowerShell como administrador** e de
**um reboot**. Depois dele, tudo o mais roda por script.

Verificado nesta máquina: Ryzen 5 5500U (6 núcleos / 12 threads), 14,8 GB de RAM,
139 GB livres em C:, Windows 11 Pro. O WSL **não** está instalado e o Docker
Desktop está instalado mas sem daemon funcional.

---

## 1. Instalar o WSL2

Em **PowerShell como administrador**:

```powershell
wsl --install -d Ubuntu-24.04
```

Reinicie.

> **Atenção ao que acontece depois do reboot.** O `wsl --install` inicia a distro
> no **mesmo terminal**, e o prompt que você vê passa a ser o **bash do Ubuntu**,
> não o PowerShell. Colar o bloco do passo 2 ali devolve
> `Set-Content: command not found`. Saia com `exit` ou abra um PowerShell novo
> antes de seguir.

No primeiro boot da distro, escolha um usuário e uma senha — o nome
não importa para o projeto, mas o **uid tem de ser 1000** (é o primeiro usuário,
então será). O container do harness roda com uid 1000 justamente para que os
arquivos em `results/` saiam com o dono certo.

## 2. Alocação determinística para a VM

Sem isto o WSL2 pega ~50% da RAM e todas as CPUs, e a alocação **varia entre
execuções** — o que significa que duas passagens da bancada não são comparáveis.

Crie `%UserProfile%\.wslconfig`:

```powershell
@'
[wsl2]
memory=12GB
processors=10
swap=0
'@ | Set-Content -Encoding utf8 "$env:UserProfile\.wslconfig"
```

Por que estes números, numa máquina de 14,8 GB e 12 threads:

| | valor | motivo |
|---|---|---|
| `memory=12GB` | 12 de 14,8 GB | o container do SGBD leva 4 GB e o do harness 2 GB; o resto é page cache do SO dentro da VM, que é o `effective_cache_size` que o PostgreSQL declara e o cache de SO que o WiredTiger usa. Deixa ~2,8 GB para o Windows. |
| `processors=10` | 10 de 12 threads | o SGBD leva 4 e o harness 2; a folga absorve as threads de background (eviction do WT, autovacuum, checkpointer) sem disputar com os 4 núcleos medidos. Deixa 2 threads para o Windows. |
| `swap=0` | sem swap | swap dentro da VM faria uma medição de latência virar medição de paginação, sem aviso. Melhor falhar com OOM, que é visível. |

Aplique:

```powershell
wsl --shutdown
```

## 3. Habilitar a integração no Docker Desktop

Inicie o Docker Desktop e vá em **Settings → Resources → WSL Integration**,
ligando a distro `Ubuntu-24.04`. Confira dentro da distro:

```powershell
wsl -d Ubuntu-24.04 -- docker version
```

Se o daemon não subir, em **Settings → General** confirme
*Use the WSL 2 based engine*.

## 4. Levar o projeto para DENTRO do filesystem do WSL

**Isto decide a validade das medições.** Bind mounts para caminhos do Windows
(`/mnt/c/...`) passam por drvfs/9p, e ler ou escrever por ali é uma ordem de
magnitude mais lento que ext4. O tempo de filesystem dominaria o tempo medido.

Os volumes dos SGBDs já são **volumes nomeados do Docker** (ext4 dentro da VM),
mas o projeto e o diretório `results/` também precisam estar na VM.

Na distro (`wsl -d Ubuntu-24.04`), com `<CAMINHO_WINDOWS>` sendo a pasta deste
projeto:

```bash
mkdir -p ~/pg-vs-mongo-jsonbench
cp -r "/mnt/c/<CAMINHO_WINDOWS>/." ~/pg-vs-mongo-jsonbench/
cd ~/pg-vs-mongo-jsonbench
cp .env.example .env
chmod +x scripts/*.sh
```

Confirme que **não** está em `/mnt`:

```bash
pwd | grep -qv '^/mnt/' && echo "OK: filesystem do WSL" || echo "ERRADO: ainda em /mnt"
df -T . | tail -1   # tem de dizer ext4, nao 9p nem drvfs
```

## 5. Construir a imagem do harness e fazer a rodada de fumaça

```bash
docker compose build bench
./scripts/run-all.sh --quick
```

A rodada `--quick` (L1, 10k e 100k, 1 passagem) leva ~5 min e já produz CSV e
figuras. Ela existe para provar que o encanamento inteiro funciona **antes** de
gastar horas na matriz completa.

## 6. Trazer os resultados de volta para o Windows

```bash
cp -r ~/pg-vs-mongo-jsonbench/results "/mnt/c/<CAMINHO_WINDOWS>/"
```

---

## Espaço em disco — o detalhe que morde depois

O pico transitório é de ~15–25 GB (uma célula de L3 com 500k de documentos, estimativa),
dentro dos 139 GB livres. Mas **o `.vhdx` do WSL2 não encolhe sozinho** quando
os volumes são destruídos: ele cresce até o pico e fica daquele tamanho.

Para recuperar o espaço ao fim da bancada, em PowerShell como administrador:

```powershell
wsl --shutdown
Optimize-VHD -Path "$env:LOCALAPPDATA\wsl\{...}\ext4.vhdx" -Mode Full
```

`Optimize-VHD` vem do módulo Hyper-V, que não existe no Windows Home. A
alternativa, que funciona em qualquer edição:

```powershell
wsl --shutdown
diskpart
```

e dentro do `diskpart`:

```
select vdisk file="C:\Users\<USUARIO>\AppData\Local\wsl\<ID>\ext4.vhdx"
attach vdisk readonly
compact vdisk
detach vdisk
exit
```

Para descobrir o caminho exato do `.vhdx`:

```powershell
Get-ChildItem "$env:LOCALAPPDATA\wsl" -Recurse -Filter ext4.vhdx | Select-Object FullName, Length
```

`scripts/clean.sh` repete este procedimento no final da saída, para não precisar
voltar aqui.

---

## O daemon não sobe: socket obsoleto do Docker Desktop

Sintoma: o Docker Desktop abre, mostra *"An unexpected error occurred"* oferecendo
apenas **Quit** ou **Reset to factory defaults**, e `docker version` falha com
`open //./pipe/dockerDesktopLinuxEngine: O sistema não pode encontrar o arquivo
especificado`. No log (`%LOCALAPPDATA%\Docker\log\host\monitor.log`):

```
backend cancelling with error: starting services: initializing Ingest server:
listening on unix://C:/Users/<você>/AppData/Local/Docker/run/sailor-ingest.sock:
rename ...sock ...sock.stale:
Não é possível o acesso ao arquivo pelo sistema.
```

**O que é.** Sockets AF_UNIX que um start anterior deixou para trás. São reparse
points de tamanho zero, e o Windows recusa qualquer operação neles com o **erro
1920** (`ERROR_CANT_ACCESS_FILE`). O Docker tenta renomeá-los ao subir, não
consegue, e o backend morre.

**O que não resolve:** `Remove-Item -Force`, `del /f /q /a` e até
`fsutil reparsepoint delete` devolvem os três o mesmo erro 1920.

**O que resolve:** renomear o **diretório** que contém os sockets. O Docker recria
o diretório vazio no próximo start, e nada é perdido.

Não aceite o *"Reset to factory defaults"* que o diálogo oferece: ele apaga
imagens, containers e volumes para consertar três arquivos de zero byte.

Com o Docker Desktop **parado**:

```powershell
powershell -ExecutionPolicy Bypass -File scripts\fix-docker-sockets.ps1
```

O script varre `%LOCALAPPDATA%` e `%APPDATA%` atrás de sockets obsoletos em
diretórios do Docker, renomeia cada diretório afetado para `<nome>.stale-<data>`,
recria o original vazio e tenta apagar o antigo. Costumam ser dois:
`Docker\run\` e `docker-secrets-engine\`. O erro aparece **um de cada vez** —
o backend morre no primeiro e só chega ao segundo no start seguinte — então
rodar o script, que limpa todos de uma vez, poupa vários ciclos de reinício.

**Durante a bancada isto importa.** Uma passagem são 96 células com
`docker compose down -v` entre elas, por várias horas. Se o Docker Desktop for morto à
força nesse período (reboot, falta de energia, travamento), os sockets ficam e o
próximo start falha. O `run-all.sh` é resumável, mas só depois que o daemon voltar.

## A integração com o WSL não liga

Se `wsl -d Ubuntu-24.04 -- docker version` responder
*"The command 'docker' could not be found in this WSL 2 distro"*, a integração não
está ativa. O caminho normal é **Settings → Resources → WSL Integration**. Pela
linha de comando não há opção (`DockerCli.exe` só troca de engine, e
`docker desktop enable` só cobre o model-runner), mas dá para gravar direto em
`%APPDATA%\Docker\settings-store.json`, com o Docker Desktop **parado**:

```json
"EnableIntegrationWithDefaultWslDistro": true
```

Basta esta chave quando a distro do projeto é a padrão (a marcada com `*` em
`wsl -l -v`). Confirme no log a linha `Ubuntu-24.04 distro is ready` — o agente de
integração leva alguns segundos **depois** de o daemon já responder, então um teste
feito cedo demais ainda diz que o `docker` não existe.
