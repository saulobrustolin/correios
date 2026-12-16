<#
.SYNOPSIS
  Gerencia instancias locais do CorreiosTracker (publicar, iniciar, parar, status...).
  Todas as instancias usam o mesmo banco; o SKIP LOCKED do Postgres faz cada uma pegar
  codigos diferentes, entao voce pode ligar/desligar instancias a qualquer momento.

.EXAMPLE
  .\instancias.ps1 publicar            # compila (so com as instancias paradas)
  .\instancias.ps1 iniciar-todas       # sobe as instancias 1, 2 e 3
  .\instancias.ps1 iniciar 4           # sobe mais uma
  .\instancias.ps1 parar 2             # para a 2 (gracioso)
  .\instancias.ps1 status              # o que esta rodando, trafego e codigos por status
  .\instancias.ps1 ajuda               # lista completa
#>
param(
    [Parameter(Position = 0)][string]$Comando = 'ajuda',
    [Parameter(Position = 1)][string]$Nome,
    [int]$Quantidade = 3,      # iniciar-todas: quantas instancias subir
    [int]$LimiteMB = 0,        # limite de dados desta execucao (MB por instancia); 0 = usa o do proxy.local.env
    [switch]$Forcar,           # parar: mata o processo se nao encerrar sozinho em 120 s
    [switch]$SemProxy,         # permite subir sem proxy (IP direto, o da sua conexao)
    [switch]$SemJobs,          # sobe a instancia sem disparar nenhum job (so para testar a API/scripts)
    [switch]$Oculta            # sem janela: grava o log em run\inst-N.out.log (veja com: logs N)
)

$ErrorActionPreference = 'Stop'

$Projeto   = Split-Path -Parent $PSScriptRoot
$Publish   = Join-Path $PSScriptRoot 'publish'
$Run       = Join-Path $PSScriptRoot 'run'
$EnvFile   = Join-Path $PSScriptRoot 'proxy.local.env'
$PortaBase = 5000          # instancia N escuta em http://localhost:(5000+N)
$Dll       = 'CorreiosTracker.dll'
$script:ChavesDoArquivo = @()

# ----------------------------------------------------------------------------------------------
function Get-Instancias {
    foreach ($p in (Get-CimInstance Win32_Process -Filter "Name = 'dotnet.exe'")) {
        if ($p.CommandLine -and ($p.CommandLine -match 'CorreiosTracker\.dll.*--Instancia:Nome=([^\s"]+)')) {
            $nomeInst = $Matches[1]
            $num = 0
            [void][int]::TryParse($nomeInst, [ref]$num)
            [pscustomobject]@{
                Nome      = $nomeInst
                ProcessId = [int]$p.ProcessId
                Inicio    = $p.CreationDate
                Porta     = $PortaBase + $num
            }
        }
    }
}

function Find-Instancia([string]$n) {
    @(Get-Instancias | Where-Object { $_.Nome -eq $n }) | Select-Object -First 1
}

function Assert-Nome {
    if (-not $Nome -or $Nome -notmatch '^\d+$') {
        throw "Informe o numero da instancia (ex.: .\instancias.ps1 $Comando 2)."
    }
}

# Carrega proxy.local.env (CHAVE=valor) para as variaveis de ambiente DESTE processo; o filho herda.
function Import-ProxyEnv {
    if (-not (Test-Path $EnvFile)) { return }
    foreach ($linha in (Get-Content $EnvFile)) {
        $t = $linha.Trim()
        if ($t -eq '' -or $t.StartsWith('#')) { continue }
        $i = $t.IndexOf('=')
        if ($i -lt 1) { continue }
        $chave = $t.Substring(0, $i).Trim()
        $valor = $t.Substring($i + 1).Trim().Trim('"')
        Set-Item -Path "Env:$chave" -Value $valor
        $script:ChavesDoArquivo += $chave
    }
}

# Remove do ambiente da sua sessao o que foi carregado do arquivo (nao deixa senha na sessao).
function Clear-ProxyEnv {
    foreach ($chave in $script:ChavesDoArquivo) {
        Remove-Item -Path "Env:$chave" -ErrorAction SilentlyContinue
    }
    $script:ChavesDoArquivo = @()
}

# ----------------------------------------------------------------------------------------------
function Invoke-Publicar {
    $rodando = @(Get-Instancias)
    if ($rodando.Count -gt 0) {
        $nomes = ($rodando | ForEach-Object { $_.Nome }) -join ', '
        throw "Ha instancias rodando ($nomes). Pare antes de publicar: .\instancias.ps1 parar-todas"
    }
    Write-Host "Publicando (Release) em $Publish ..."
    & dotnet publish (Join-Path $Projeto 'CorreiosTracker.csproj') -c Release -o $Publish --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish falhou.' }
    Write-Host 'Publicado.'
}

function Start-Instancia([string]$n) {
    if ($n -notmatch '^\d+$') { throw 'O nome da instancia deve ser um numero (1, 2, 3...).' }

    if (Find-Instancia $n) {
        Write-Host "Instancia $n ja esta rodando."
        return
    }

    if (-not (Test-Path (Join-Path $Publish $Dll))) { Invoke-Publicar }

    # Aviso se o codigo mudou depois da ultima publicacao.
    $dllTempo = (Get-Item (Join-Path $Publish $Dll)).LastWriteTime
    $maisNovo = Get-ChildItem $Projeto -Recurse -Filter '*.cs' -File |
        Where-Object { $_.FullName -notmatch '\\(obj|bin|publish|instancias)\\' -and $_.LastWriteTime -gt $dllTempo } |
        Select-Object -First 1
    if ($maisNovo) {
        Write-Warning "O codigo mudou depois da ultima publicacao ($($maisNovo.Name)). Para usar o codigo novo: .\instancias.ps1 parar-todas; .\instancias.ps1 publicar"
    }

    # O appsettings.json usado e o da pasta publicada: sincroniza com o do projeto.
    try {
        Copy-Item (Join-Path $Projeto 'appsettings.json') (Join-Path $Publish 'appsettings.json') -Force
    } catch {
        Write-Warning "Nao consegui atualizar o appsettings.json publicado: $($_.Exception.Message)"
    }

    New-Item -ItemType Directory -Force $Run | Out-Null

    Import-ProxyEnv
    if ($SemProxy) {
        $env:Proxy__Host = ''
    } elseif (-not $env:Proxy__Host) {
        throw "Proxy nao configurado. Crie $EnvFile (copie proxy.local.env.example) ou use -SemProxy para sair com o IP da sua conexao."
    }
    if ($LimiteMB -gt 0) { $env:Proxy__LimiteMB = "$LimiteMB" }

    $porta      = $PortaBase + [int]$n
    $gerador    = if ($n -eq '1') { 'true' } else { 'false' }   # so a instancia 1 gera codigos
    $arqParada  = Join-Path $Run "inst-$n.stop"
    $arqTrafego = Join-Path $Run "trafego-$n.txt"

    $argumentos = @(
        $Dll,
        "--Instancia:Nome=$n",
        "--urls=http://localhost:$porta",
        "--Gerador:Habilitado=$gerador",
        "--Instancia:ArquivoParada=`"$arqParada`"",
        "--Instancia:ArquivoTrafego=`"$arqTrafego`""
    )
    if ($SemJobs) {
        $argumentos += '--Quartz:GeradorCron="0 0 0 1 1 ? 2099"'
        $argumentos += '--Quartz:ValidadorCron="0 0 0 1 1 ? 2099"'
        $argumentos += '--Quartz:CidadeResolverCron="0 0 0 1 1 ? 2099"'
    }

    $params = @{
        FilePath         = 'dotnet'
        ArgumentList     = $argumentos
        WorkingDirectory = $Publish
        PassThru         = $true
    }
    if ($Oculta) {
        $params.RedirectStandardOutput = Join-Path $Run "inst-$n.out.log"
        $params.RedirectStandardError  = Join-Path $Run "inst-$n.err.log"
        $params.WindowStyle            = 'Hidden'
    }

    [void](Start-Process @params)

    Start-Sleep -Seconds 4
    $vivo = Find-Instancia $n
    if ($vivo) {
        $modo = if ($Oculta) { "sem janela (log: run\inst-$n.out.log)" } else { 'em uma janela propria' }
        Write-Host ("Instancia {0} iniciada: PID {1}, http://localhost:{2}/status, gerador: {3}, {4}." -f $n, $vivo.ProcessId, $porta, $gerador, $modo)
    } else {
        Write-Warning "A instancia $n nao aparece como rodando. A porta $porta pode estar em uso? Rode com -Oculta e veja run\inst-$n.err.log."
    }
}

function Stop-Instancias([string[]]$nomes) {
    $alvos = @()
    foreach ($n in $nomes) {
        $inst = Find-Instancia $n
        if (-not $inst) { Write-Host "Instancia $n nao esta rodando."; continue }
        New-Item -ItemType Directory -Force $Run | Out-Null
        Set-Content -Path (Join-Path $Run "inst-$n.stop") -Value 'parar' -Encoding ASCII
        $alvos += $inst
        Write-Host "Pedido de parada enviado a instancia $n (PID $($inst.ProcessId))."
    }
    if ($alvos.Count -eq 0) { return }

    Write-Host 'Aguardando encerramento gracioso (ate 120 s)...'
    $limite = (Get-Date).AddSeconds(120)
    $pendentes = $alvos
    while ($pendentes.Count -gt 0 -and (Get-Date) -lt $limite) {
        Start-Sleep -Seconds 2
        $pendentes = @($pendentes | Where-Object { Get-Process -Id $_.ProcessId -ErrorAction SilentlyContinue })
    }

    foreach ($a in $alvos) {
        Remove-Item (Join-Path $Run "inst-$($a.Nome).stop") -ErrorAction SilentlyContinue
    }

    foreach ($a in $alvos) {
        if ($pendentes | Where-Object { $_.ProcessId -eq $a.ProcessId }) {
            if ($Forcar) {
                Stop-Process -Id $a.ProcessId -Force
                Write-Warning "Instancia $($a.Nome) forcada a encerrar (codigos em PROCESSANDO voltam para a fila em ate 15 min)."
            } else {
                Write-Warning "Instancia $($a.Nome) ainda esta rodando. Repita com -Forcar para matar o processo."
            }
        } else {
            Write-Host "Instancia $($a.Nome) encerrada."
        }
    }
}

function Show-Status {
    $lista = @(Get-Instancias | Sort-Object { [int]$_.Nome })
    if ($lista.Count -eq 0) {
        Write-Host 'Nenhuma instancia rodando.'
    }

    $primeira = $true
    foreach ($i in $lista) {
        $linha = "Instancia {0} | PID {1} | porta {2} | desde {3:dd/MM HH:mm}" -f $i.Nome, $i.ProcessId, $i.Porta, $i.Inicio
        try {
            # So a primeira instancia conta os codigos por status (consulta mais pesada).
            $url = "http://localhost:$($i.Porta)/status?contagem=$(([string]$primeira).ToLower())"
            $s = Invoke-RestMethod -Uri $url -TimeoutSec 90
            $limite = if ($s.trafego.limiteMB) { "$($s.trafego.limiteMB)" } else { 'sem limite' }
            $pausa  = if ($s.trafego.pausadoAte) { "PAUSADA ate $($s.trafego.pausadoAte)" } else { 'ativa' }
            $linha += " | gerador: $(if ($s.gerador) { 'sim' } else { 'nao' }) | trafego: $($s.trafego.usadoMB) / $limite MB | $pausa"
            Write-Host $linha
            if ($primeira -and $s.codigosPorStatus) {
                $partes = $s.codigosPorStatus.PSObject.Properties | ForEach-Object { "$($_.Name)=$('{0:N0}' -f $_.Value)" }
                Write-Host ("  Codigos por status: " + ($partes -join ' | '))
            }
        } catch {
            Write-Host ($linha + ' | (API nao respondeu: ' + $_.Exception.Message + ')')
        }
        $primeira = $false
    }

    $arquivos = @(Get-ChildItem $Run -Filter 'trafego-*.txt' -ErrorAction SilentlyContinue)
    if ($arquivos.Count -gt 0) {
        $total = 0
        foreach ($f in $arquivos) {
            $bytes = 0
            [void][long]::TryParse((Get-Content $f.FullName -Raw).Trim(), [ref]$bytes)
            $total += $bytes
        }
        Write-Host ('Trafego acumulado (todas as instancias, estimado): {0:N1} MB' -f ($total / 1MB))
    }
}

function Show-Ajuda {
    @'
Uso: .\instancias.ps1 <comando> [numero] [opcoes]

Comandos
  publicar             Compila o projeto (Release). Exige todas as instancias paradas.
  iniciar N            Sobe a instancia N (1, 2, 3...). A 1 tambem roda o gerador de codigos.
  iniciar-todas        Sobe as instancias 1..3 (use -Quantidade 5 para outro numero).
  parar N              Para a instancia N de forma graciosa (devolve o lote em andamento a fila).
  parar-todas          Para todas as instancias.
  status               Instancias rodando, trafego usado e codigos por status.
  proxy N              Testa o proxy da instancia N (IP de saida + chamada ao Cainiao, ~2 KB).
  trocar-ip N          Forca a instancia N a trocar o IP de saida agora (gateway rotativo).
  logs N               Acompanha o log de uma instancia iniciada com -Oculta.
  zerar-trafego N      Zera o contador de dados da instancia N (so com ela parada).
  ajuda                Esta mensagem.

Opcoes
  -LimiteMB 3000       Limite de dados por instancia nesta execucao (MB).
  -SemProxy            Sobe sem proxy (IP direto).
  -Oculta              Sem janela; log em run\inst-N.out.log.
  -Forcar              parar: mata o processo se nao encerrar em 120 s.
  -SemJobs             Sobe sem disparar jobs (teste).

Portas: instancia N em http://localhost:(5000+N). Status: http://localhost:5001/status
Parar manualmente: Ctrl+C na janela da instancia (tambem e gracioso).
'@ | Write-Host
}

# ----------------------------------------------------------------------------------------------
try {
    switch ($Comando.ToLower()) {
        'publicar'      { Invoke-Publicar }
        'iniciar'       { Assert-Nome; Start-Instancia $Nome }
        'iniciar-todas' {
            for ($n = 1; $n -le $Quantidade; $n++) {
                Start-Instancia "$n"
                if ($n -lt $Quantidade) { Start-Sleep -Seconds 3 }
            }
        }
        'parar'         { Assert-Nome; Stop-Instancias @($Nome) }
        'parar-todas'   { Stop-Instancias @(Get-Instancias | ForEach-Object { $_.Nome }) }
        'status'        { Show-Status }
        'trocar-ip' {
            Assert-Nome
            $inst = Find-Instancia $Nome
            if (-not $inst) { throw "Instancia $Nome nao esta rodando." }
            $r = Invoke-RestMethod -Method Post -Uri "http://localhost:$($inst.Porta)/status/trocar-ip" -TimeoutSec 30
            Write-Host "Troca de IP pedida para a instancia $Nome (trocas desde o inicio: $($r.trocasDeIp)). A proxima requisicao sai por uma conexao nova."
        }
        'proxy' {
            Assert-Nome
            $inst = Find-Instancia $Nome
            if (-not $inst) { throw "Instancia $Nome nao esta rodando." }
            Invoke-RestMethod -Uri "http://localhost:$($inst.Porta)/status/proxy" -TimeoutSec 60 | Format-List
        }
        'logs' {
            Assert-Nome
            $arq = Join-Path $Run "inst-$Nome.out.log"
            if (-not (Test-Path $arq)) { throw "Sem log em $arq. Suba a instancia com -Oculta ou veja a janela dela." }
            Get-Content $arq -Tail 60 -Wait
        }
        'zerar-trafego' {
            Assert-Nome
            if (Find-Instancia $Nome) { throw "Pare a instancia $Nome antes de zerar o trafego." }
            Remove-Item (Join-Path $Run "trafego-$Nome.txt") -ErrorAction SilentlyContinue
            Write-Host "Contador de trafego da instancia $Nome zerado."
        }
        default         { Show-Ajuda }
    }
}
finally {
    Clear-ProxyEnv
}
