<#
Arranca Mint en local: SdkServer (http://127.0.0.1:18080), Gate/World (TCP 30031 / UDP 30130)
y Mint.Launcher (hosts temporal # Mint + frontend HTTPS 443).

- Si no se ejecuta como administrador, pide elevación (UAC) automáticamente.
- Al salir (Ctrl+C o cierre de ventana), restaura el archivo hosts y limpia DNS automáticamente.
- Nunca crea ni modifica reglas del Firewall de Windows.

Uso:
  powershell -ExecutionPolicy Bypass -File scripts\start-mint.ps1

Cuentas: se guardan dentro del servidor, en %LOCALAPPDATA%\MintServer\data.
Por defecto usa la cuenta de historia (players-story.db): empieza en el prólogo y se conserva.
Con -SkipPrologue usa la cuenta anterior sin prólogo (players-new.db).
Con -OldAccount usa la de siempre (players.db: todos los personajes y menús).
Los players*.json antiguos se migran solos a SQLite la primera vez.
Los archivos de %LOCALAPPDATA%\Mint (versiones antiguas) se mueven una vez a MintServer\data con una copia de respaldo.
#>
param(
    [string]$GameRoot = 'C:\Program Files\Neverness To Everness',
    [switch]$NoLaunch,
    [switch]$OldAccount,
    [switch]$SkipPrologue
)

$ErrorActionPreference = 'Stop'

# Auto-elevación a administrador si hace falta (necesario para hosts temporal y puerto 443).
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    $argList = @('-NoExit', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"", '-GameRoot', "`"$GameRoot`"")
    if ($NoLaunch) { $argList += '-NoLaunch' }
    if ($OldAccount) { $argList += '-OldAccount' }
    if ($SkipPrologue) { $argList += '-SkipPrologue' }
    Write-Host 'Solicitando permisos de administrador (UAC) para Mint...' -ForegroundColor Cyan
    Start-Process -FilePath 'powershell.exe' -Verb RunAs -ArgumentList $argList
    exit 0
}

$repo = Split-Path $PSScriptRoot -Parent
$logs = Join-Path $repo 'temp\logs'
New-Item -ItemType Directory -Force $logs | Out-Null

# Avisa si quedaron reglas de firewall antiguas de pruebas previas (nunca crea ni toca reglas).
$staleFw = @(
    (Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules' -ErrorAction SilentlyContinue).PSObject.Properties |
        Where-Object { $_.Value -match 'Mint-HTGame-' -and $_.Value -match 'Action=Block' -and $_.Value -match 'Active=TRUE' }
)
if ($staleFw.Count -gt 0) {
    Write-Host "AVISO: hay $($staleFw.Count) reglas de Firewall de bloqueo Mint-HTGame-* activas. Pueden romper el oficial." -ForegroundColor Yellow
}

# Respeta el control del usuario sobre el ciclo de vida de Mint.
$runningMint = @(Get-CimInstance Win32_Process -Filter "Name='dotnet.exe'" |
    Where-Object { $_.CommandLine -match 'Mint\.(SdkServer|GameServer|Launcher)' })
if ($runningMint.Count -gt 0) {
    $pids = ($runningMint | ForEach-Object { $_.ProcessId }) -join ', '
    Write-Host "Mint ya está ejecutándose (PID $pids). Deténlo desde su propia consola y vuelve a ejecutar este script." -ForegroundColor Yellow
    exit 1
}

# Mueve las cuentas antiguas (que estaban fuera del servidor) sin sobrescribir las ya existentes.
$accountsDir = Join-Path $env:LOCALAPPDATA 'MintServer\data'
$legacyDir = Join-Path $env:LOCALAPPDATA 'Mint'
New-Item -ItemType Directory -Force -Path $accountsDir | Out-Null
$newAccounts = @(Get-ChildItem -LiteralPath $accountsDir -File -Filter 'players*' -ErrorAction SilentlyContinue)
$oldAccounts = @(Get-ChildItem -LiteralPath $legacyDir -File -Filter 'players*' -ErrorAction SilentlyContinue)
if ($newAccounts.Count -eq 0 -and $oldAccounts.Count -gt 0) {
    $migrationBackup = Join-Path $env:LOCALAPPDATA ("MintServer\backups\legacy-accounts-" + (Get-Date -Format 'yyyyMMdd-HHmmss'))
    New-Item -ItemType Directory -Force -Path $migrationBackup | Out-Null
    foreach ($file in $oldAccounts) {
        Copy-Item -LiteralPath $file.FullName -Destination (Join-Path $migrationBackup $file.Name) -Force
    }
    foreach ($file in $oldAccounts) {
        $destination = Join-Path $accountsDir $file.Name
        if (Test-Path -LiteralPath $destination) { throw "No se puede migrar: ya existe $destination" }
        Copy-Item -LiteralPath $file.FullName -Destination $destination
    }
    foreach ($file in $oldAccounts) { Remove-Item -LiteralPath $file.FullName -Force }
    if (-not (Get-ChildItem -LiteralPath $legacyDir -Force -ErrorAction SilentlyContinue)) {
        Remove-Item -LiteralPath $legacyDir -Force
    }
    Write-Host "Cuentas antiguas movidas a $accountsDir (copia en $migrationBackup)." -ForegroundColor Cyan
} elseif ($newAccounts.Count -gt 0 -and $oldAccounts.Count -gt 0) {
    Write-Host "Se usan las cuentas de $accountsDir; $legacyDir todavía contiene archivos de una versión anterior." -ForegroundColor Yellow
}

Write-Host 'Compilando Mint...' -ForegroundColor Cyan
dotnet build (Join-Path $repo 'Mint.sln') -c Release --nologo -v q | Out-Null
if ($LASTEXITCODE -ne 0) { Write-Host 'Error de compilación' -ForegroundColor Red; exit 1 }

$launcherDll = Join-Path $repo 'tools\Mint.Launcher\bin\Release\net8.0-windows\Mint.Launcher.dll'
# Limpia cualquier resto de una ejecución anterior antes de arrancar.
& dotnet $launcherDll --cleanup | Out-Null

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$env:ASPNETCORE_URLS = 'http://127.0.0.1:18080'
$sdk = Start-Process dotnet -ArgumentList @('run', '--no-build', '--no-launch-profile', '--project', (Join-Path $repo 'src\Mint.SdkServer'), '-c', 'Release') `
    -WorkingDirectory (Join-Path $repo 'src\Mint.SdkServer') -NoNewWindow -PassThru `
    -RedirectStandardOutput (Join-Path $logs "sdk-$stamp.log") -RedirectStandardError (Join-Path $logs "sdk-$stamp.err")
$gateArgs = @('serve', '--port', '30031', '--world', '127.0.0.1:30130')
$dbName = 'players.db'
if (-not $OldAccount) { $gateArgs += '--new-account'; $dbName = if ($SkipPrologue) { 'players-new.db' } else { 'players-story.db' } }
$env:MINT_PLAYER_DB = Join-Path $accountsDir $dbName
Write-Host "Cuenta: $env:MINT_PLAYER_DB" -ForegroundColor Cyan
$gate = Start-Process dotnet -ArgumentList (@((Join-Path $repo 'src\Mint.GameServer\bin\Release\net8.0\Mint.GameServer.dll')) + $gateArgs) `
    -NoNewWindow -PassThru -RedirectStandardOutput (Join-Path $logs "gate-$stamp.log") -RedirectStandardError (Join-Path $logs "gate-$stamp.err")

$launcher = $null
$launcherLog = Join-Path $logs "launcher-$stamp.log"

try {
    Start-Sleep -Seconds 3
    $list = Invoke-RestMethod 'http://127.0.0.1:18080/clientRes/OB-NTE-ServerList/serverlist_hhOS.json' -TimeoutSec 5
    Write-Host ("Mint listo. Distrito: {0} -> {1}:{2}" -f $list[0].SessionName, $list[0].IP, $list[0].Port) -ForegroundColor Green

    $gameLauncher = Join-Path $GameRoot 'NTEGlobalLauncher.exe'
    $launcherArgs = @("`"$launcherDll`"", '--game', "`"$gameLauncher`"")
    if ($NoLaunch) { $launcherArgs += '--no-launch' }
    $launcher = Start-Process dotnet -ArgumentList $launcherArgs `
        -NoNewWindow -PassThru -RedirectStandardOutput $launcherLog -RedirectStandardError (Join-Path $logs "launcher-$stamp.err")
    Write-Host 'Launcher del juego abierto con Mint (sin modificar archivos del juego). Inicia sesión y pulsa Jugar.' -ForegroundColor Cyan
    Write-Host 'Pulsa Ctrl+C aquí para detener Mint y restaurar hosts automáticamente.' -ForegroundColor Cyan

    # Muestra en vivo los logs del proxy y del gate/world.
    $gateLog = Join-Path $logs "gate-$stamp.log"
    $seen = @{ $gateLog = 0; $launcherLog = 0 }
    while ($true) {
        foreach ($f in @($launcherLog, $gateLog)) {
            if (-not (Test-Path $f)) { continue }
            $lines = @(Get-Content $f)
            for ($i = $seen[$f]; $i -lt $lines.Count; $i++) {
                $color = if ($lines[$i] -match 'login uid|SERVER LIST|TLS accepted|connected\)|-> Challenge|generated Actor') { 'Green' } elseif ($lines[$i] -match 'REJECTED|error|unhandled|NMT_CloseReason') { 'Yellow' } else { 'Gray' }
                Write-Host ("[{0}] {1}" -f ($(if ($f -eq $gateLog) { 'gate' } else { 'proxy' })), $lines[$i]) -ForegroundColor $color
            }
            $seen[$f] = $lines.Count
        }
        Start-Sleep -Milliseconds 500
    }
}
finally {
    foreach ($p in $sdk, $gate, $launcher) { if ($p -and -not $p.HasExited) { Stop-Process -Id $p.Id -Force } }
    & dotnet $launcherDll --cleanup | Out-Null
    Write-Host 'Archivo hosts restaurado (oficial limpio).' -ForegroundColor Green
    Write-Host "Mint detenido. Logs: $logs"
}
