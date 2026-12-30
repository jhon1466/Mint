<#
Prepara el paquete del servidor que instala Mint GM Tools (lo usan GitHub Actions y las pruebas locales).
Deja en -Out: GameServer, SdkServer y Launcher autocontenidos (no hace falta instalar .NET) y solo las tablas que el servidor lee.

  powershell -ExecutionPolicy Bypass -File scripts\publish-server.ps1 -Out temp\package -Version 0.1.0 -Zip temp\mint-server-win-x64.zip
#>
param(
    [Parameter(Mandatory)][string]$Out,
    [string]$Version = '0.0.0',
    # Además, comprime el paquete en este archivo .zip (el que se publica o se instala desde GM Tools).
    [string]$Zip
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$Out = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Out)
if ((Test-Path $Out) -and (Get-ChildItem $Out -Force | Select-Object -First 1)) { throw "La carpeta $Out no está vacía." }
$build = Join-Path ([IO.Path]::GetTempPath()) "mint-publish-$PID"
$projects = [ordered]@{
    GameServer = 'src\Mint.GameServer\Mint.GameServer.csproj'
    SdkServer  = 'src\Mint.SdkServer\Mint.SdkServer.csproj'
    Launcher   = 'tools\Mint.Launcher\Mint.Launcher.csproj'
}
try {
    foreach ($name in $projects.Keys) {
        # Todo a una misma carpeta: comparten el .NET incluido y el paquete ocupa un tercio.
        dotnet publish (Join-Path $repo $projects[$name]) -c Release -r win-x64 --self-contained true `
            -p:PublishSingleFile=false -p:DebugType=none -p:ErrorOnDuplicatePublishOutputFiles=false -p:Version=$Version `
            --artifacts-path $build -o $Out --nologo -v q
        if ($LASTEXITCODE -ne 0) { throw "No se pudo publicar $name." }
    }
}
finally { if (Test-Path $build) { Remove-Item -Recurse -Force $build } }

# Los modelos de datos del juego que el servidor abre (las demás tablas no se incluyen).
$tables = Join-Path $repo 'src\Mint.GameServer\Data\Configs'
$count = 0
foreach ($pattern in Get-Content (Join-Path $repo 'src\Mint.GameServer\Data\server-tables.txt') | Where-Object { $_ -and $_ -notmatch '^\s*#' }) {
    $files = @(Get-ChildItem (Join-Path $tables $pattern) -File -ErrorAction SilentlyContinue)
    if ($files.Count -eq 0) { throw "Falta la tabla $pattern en src\Mint.GameServer\Data\Configs." }
    foreach ($file in $files) {
        $target = Join-Path $Out (Join-Path 'Data\Configs' $file.FullName.Substring($tables.Length + 1))
        New-Item -ItemType Directory -Force (Split-Path $target) | Out-Null
        Copy-Item $file.FullName $target
        $count++
    }
}
# Una tabla que el código nombra y no está en la lista no falla: su sistema queda vacío en silencio (E-38).
$source = Join-Path $repo 'src\Mint.GameServer'
$code = (Get-ChildItem $source -Recurse -Filter *.cs | Where-Object { $_.Name -notmatch 'Check\.cs$' -and $_.FullName -notmatch '\\(bin|obj)\\' } | ForEach-Object { [IO.File]::ReadAllText($_.FullName) }) -join "`n"
$named = New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
foreach ($match in [regex]::Matches($code, '"(?:[^"\n]*[/\\])?([\w.]+?)(?:\.json)?"')) { [void]$named.Add($match.Groups[1].Value) }
$forgotten = @(Get-ChildItem $tables -Recurse -Filter *.json | Where-Object { $named.Contains($_.BaseName) } |
    ForEach-Object { $_.FullName.Substring($tables.Length + 1) } | Where-Object { -not (Test-Path (Join-Path $Out (Join-Path 'Data\Configs' $_))) })
if ($forgotten.Count -gt 0) { throw "El servidor lee tablas que no están en server-tables.txt: $($forgotten -join ', ')" }
# Lo mismo con .gitignore: una tabla ignorada no llegaría a GitHub y allí el servidor no se podría montar.
if ((Test-Path (Join-Path $repo '.git')) -and (Get-Command git -ErrorAction SilentlyContinue)) {
    $relative = @(Get-ChildItem (Join-Path $Out 'Data\Configs') -Recurse -File | ForEach-Object { 'src/Mint.GameServer/' + $_.FullName.Substring($Out.TrimEnd('\').Length + 1).Replace('\', '/') })
    # Sin pasar los nombres por la tubería: PowerShell 5.1 les añade un retorno de carro.
    $ignored = @(git -C $repo ls-files --others --ignored --exclude-standard -- src/Mint.GameServer/Data/Configs | Where-Object { $relative -contains $_ })
    if ($LASTEXITCODE -ne 0) { throw 'git no pudo decir qué tablas están ignoradas' }
    if ($ignored.Count -gt 0) { throw "Tablas necesarias ignoradas en .gitignore: $($ignored -join ', ')" }
}
Set-Content (Join-Path $Out 'mint-version.txt') $Version -Encoding ascii
if ($Zip) {
    $Zip = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Zip)
    if (Test-Path $Zip) { Remove-Item -Force $Zip }
    Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
    $archive = [IO.Compression.ZipFile]::Open($Zip, 'Create')
    try {
        foreach ($file in Get-ChildItem $Out -Recurse -File) {
            $entry = $file.FullName.Substring($Out.TrimEnd('\').Length + 1).Replace('\', '/')
            [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $file.FullName, $entry)
        }
    }
    finally { $archive.Dispose() }
}
Write-Host "Paquete $Version listo en $Out ($count tablas)."
