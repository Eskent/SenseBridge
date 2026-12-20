# Builds the portable release zips (SPEC §14.4) into dist/:
#   SenseBridge-<v>-win-x64.zip                      self-contained + ReadyToRun: runs on a clean Windows
#   SenseBridge-<v>-win-x64-requires-dotnet10.zip    framework-dependent: small, needs the .NET 10 Desktop Runtime
# plus SHA256SUMS.txt. Usage: pwsh tools/publish.ps1 -Version 0.1.0-preview.1
param(
    [string]$Version = '0.0.0-local',
    [string]$Out = 'dist'
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$root = Split-Path -Parent $PSScriptRoot
$out = Join-Path $root $Out
if (Test-Path $out) { Remove-Item -Recurse -Force $out }
New-Item -ItemType Directory $out | Out-Null

$variants = @(
    @{ Name = "SenseBridge-$Version-win-x64"; SelfContained = $true },
    @{ Name = "SenseBridge-$Version-win-x64-requires-dotnet10"; SelfContained = $false }
)
foreach ($v in $variants) {
    $stage = Join-Path $out ('stage-' + $v.Name)
    $app = Join-Path $stage 'SenseBridge'
    $sc = if ($v.SelfContained) { 'true' } else { 'false' }
    # Window first, then the host on top of it: each executable keeps its own runtime config.
    foreach ($project in 'src/SenseBridge.App', 'src/SenseBridge.Host') {
        dotnet publish (Join-Path $root $project) -c Release -r win-x64 --self-contained $sc `
            -p:PublishReadyToRun=true -p:Version=$Version -o $app --nologo
        if ($LASTEXITCODE -ne 0) { throw "publish $project failed" }
    }
    foreach ($required in 'SenseBridge.App.exe', 'SenseBridge.Host.exe', 'SenseBridge.Host.dll', 'hidapi.dll', 'tray/tray-usb-dark.ico') {
        if (-not (Test-Path (Join-Path $app $required))) { throw "$required missing in $($v.Name)" }
    }
    $licenses = Join-Path $app 'licenses'
    New-Item -ItemType Directory $licenses -Force | Out-Null
    Copy-Item (Join-Path $root 'LICENSE') (Join-Path $licenses 'SenseBridge-LICENSE.txt')
    Copy-Item (Join-Path $root 'THIRD_PARTY.md') $licenses
    Copy-Item (Join-Path $root 'src/SenseBridge.App/Assets/Fonts/CascadiaMono-OFL.txt') $licenses
    Get-ChildItem $app -Filter '*.pdb' -Recurse | Remove-Item
    # API documentation files (X.xml next to X.dll) are for developers, not for running the app.
    Get-ChildItem $app -Filter '*.xml' | Where-Object { Test-Path (Join-Path $app ($_.BaseName + '.dll')) } | Remove-Item
    # ZipFile, not Compress-Archive: Windows PowerShell 5.1's Compress-Archive writes backslash paths.
    [IO.Compression.ZipFile]::CreateFromDirectory($app, (Join-Path $out "$($v.Name).zip"), [IO.Compression.CompressionLevel]::Optimal, $true)
    Remove-Item -Recurse -Force $stage
}

$sums = Get-ChildItem $out -Filter '*.zip' | Sort-Object Name | ForEach-Object {
    '{0}  {1}' -f (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant(), $_.Name
}
# LF line ends, so `sha256sum -c` works too (it reads a CR as part of the file name).
[IO.File]::WriteAllText((Join-Path $out 'SHA256SUMS.txt'), ($sums -join "`n") + "`n", [Text.Encoding]::ASCII)
Get-ChildItem $out | ForEach-Object { '{0,-60} {1,8:N1} MB' -f $_.Name, ($_.Length / 1MB) }
