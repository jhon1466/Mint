<#
Compila el servidor y lo instala directamente en %LOCALAPPDATA%\MintServer\server\current (el que abre Mint GM Tools).
No crea ningún zip. Antes de cambiar nada prueba la versión nueva y copia las cuentas; la anterior queda en server\previous.

  powershell -ExecutionPolicy Bypass -File scripts\install-server.ps1
#>
param(
    # Sin indicarla, sube en uno la instalada: 0.1.7-local -> 0.1.8-local.
    [string]$Version
)
$ErrorActionPreference = 'Stop'
$root = Join-Path $env:LOCALAPPDATA 'MintServer'
$server = Join-Path $root 'server'
$current = Join-Path $server 'current'
$previous = Join-Path $server 'previous'
$staging = Join-Path $server 'staging'
$check = Join-Path $server 'check'
$stateFile = Join-Path $root 'state.json'

function Assert-Stopped {
    if (Get-Process -Name 'Mint.GameServer', 'Mint.SdkServer', 'Mint.Launcher' -ErrorAction SilentlyContinue) {
        throw 'Mint está encendido. Detenlo en GM Tools y vuelve a ejecutar esto. No se cambió nada.'
    }
}
Assert-Stopped

if (-not $Version) {
    $versionFile = Join-Path $current 'mint-version.txt'
    $installed = if (Test-Path $versionFile) { (Get-Content $versionFile -Raw).Trim() } else { '0.0.0' }
    $Version = if ($installed -match '^(\d+)\.(\d+)\.(\d+)') { "$($Matches[1]).$($Matches[2]).$([int]$Matches[3] + 1)-local" } else { '0.0.1-local' }
}

foreach ($folder in $staging, $check) { if (Test-Path $folder) { Remove-Item -Recurse -Force $folder } }
New-Item -ItemType Directory -Force $server | Out-Null
try {
    Write-Host "Compilando el servidor $Version..."
    & (Join-Path $PSScriptRoot 'publish-server.ps1') -Out $staging -Version $Version

    Write-Host 'Probando la versión nueva...'
    New-Item -ItemType Directory -Force $check | Out-Null
    $old = $env:MINT_PLAYER_DB, $env:MINT_DIAGNOSTICS, $env:MINT_GM_TOKEN
    $env:MINT_PLAYER_DB = Join-Path $check 'players.db'; $env:MINT_DIAGNOSTICS = $check; $env:MINT_GM_TOKEN = $null
    try {
        $test = Start-Process (Join-Path $staging 'Mint.GameServer.exe') 'gm-check full' -WorkingDirectory $check -NoNewWindow -Wait -PassThru
    }
    finally { $env:MINT_PLAYER_DB, $env:MINT_DIAGNOSTICS, $env:MINT_GM_TOKEN = $old }
    if ($test.ExitCode -ne 0) { throw 'La versión nueva no pasó su prueba. No se cambió nada.' }

    Assert-Stopped
    $accounts = @(Get-ChildItem (Join-Path $root 'data') -Filter 'players*' -File -ErrorAction SilentlyContinue)
    if ($accounts.Count -gt 0) {
        $backup = Join-Path $root "backups\server-$Version-$(Get-Date -Format 'yyyyMMdd-HHmmss')"
        New-Item -ItemType Directory -Force $backup | Out-Null
        $accounts | Copy-Item -Destination $backup
        Write-Host "Copia de las cuentas: $backup"
    }

    if (Test-Path $previous) { Remove-Item -Recurse -Force $previous }
    if (Test-Path $current) { Move-Item $current $previous }
    try { Move-Item $staging $current }
    catch { if (Test-Path $previous) { Move-Item $previous $current }; throw }
}
finally { foreach ($folder in $staging, $check) { if (Test-Path $folder) { Remove-Item -Recurse -Force $folder } } }

# GM Tools muestra la versión que dice su archivo de ajustes.
if (Test-Path $stateFile) {
    $state = Get-Content $stateFile -Raw -Encoding UTF8 | ConvertFrom-Json
    $state | Add-Member -NotePropertyName serverVersion -NotePropertyValue $Version -Force
}
else { $state = [pscustomobject]@{ serverVersion = $Version } }
[IO.File]::WriteAllText($stateFile, ($state | ConvertTo-Json), (New-Object Text.UTF8Encoding $false))
Write-Host "Mint $Version instalado en $current" -ForegroundColor Green
