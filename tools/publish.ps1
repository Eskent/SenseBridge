# Builds the portable release zips (SPEC §14.4) into dist/:
#   SenseBridge-<v>-win-x64.zip                      self-contained + ReadyToRun: runs on a clean Windows
#   SenseBridge-<v>-win-x64-requires-dotnet10.zip    framework-dependent: small, needs the .NET 10 Desktop Runtime
# plus SHA256SUMS.txt. Each holds the window, the background process, the CLI (sensebridge.exe), a "Panic restore"
# shortcut and licenses/ with every license text. Usage: pwsh tools/publish.ps1 -Version 0.1.0-preview.1
param(
    [string]$Version = '0.0.0-local',
    [string]$Out = 'dist'
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$root = Split-Path -Parent $PSScriptRoot
$out = if ([IO.Path]::IsPathRooted($Out)) { $Out } else { Join-Path $root $Out }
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
    # Window first, then the host and the CLI on top of it: each executable keeps its own runtime config.
    foreach ($project in 'src/SenseBridge.App', 'src/SenseBridge.Host', 'src/SenseBridge.Cli') {
        dotnet publish (Join-Path $root $project) -c Release -r win-x64 --self-contained $sc `
            -p:PublishReadyToRun=true -p:Version=$Version -o $app --nologo
        if ($LASTEXITCODE -ne 0) { throw "publish $project failed" }
    }
    foreach ($required in 'SenseBridge.App.exe', 'SenseBridge.Host.exe', 'SenseBridge.Host.dll', 'sensebridge.exe', 'hidapi.dll', 'tray/tray-usb-dark.ico') {
        if (-not (Test-Path (Join-Path $app $required))) { throw "$required missing in $($v.Name)" }
    }
    # Undoes every system change, also when the window does not start (the same as the tray's Panic restore).
    $panic = "@echo off`r`nrem Undoes every system change SenseBridge made: hidden controllers, a muted microphone.`r`n" +
             "start `"`" `"%~dp0SenseBridge.Host.exe`" --panic-restore`r`n"
    [IO.File]::WriteAllText((Join-Path $app 'Panic restore.cmd'), $panic, [Text.Encoding]::ASCII)

    $licenses = Join-Path $app 'licenses'
    New-Item -ItemType Directory $licenses -Force | Out-Null
    Copy-Item (Join-Path $root 'LICENSE') (Join-Path $licenses 'SenseBridge-LICENSE.txt')
    Copy-Item (Join-Path $root 'THIRD_PARTY.md') $licenses
    Copy-Item (Join-Path $root 'licenses/*') $licenses
    Copy-Item (Join-Path $root 'src/SenseBridge.App/Assets/Fonts/CascadiaMono-OFL.txt') $licenses
    Copy-Item (Join-Path $root 'native/win-x64/hidapi-LICENSE-bsd.txt') $licenses
    & (Join-Path $PSScriptRoot 'licenses.ps1') -Out $licenses
    if ($v.SelfContained) {
        # The .NET runtime ships inside this zip: its license and third-party notices go with it.
        $dotnet = Split-Path -Parent (Get-Command dotnet).Source
        Copy-Item (Join-Path $dotnet 'LICENSE.txt') (Join-Path $licenses 'dotnet-LICENSE.txt')
        Copy-Item (Join-Path $dotnet 'ThirdPartyNotices.txt') (Join-Path $licenses 'dotnet-ThirdPartyNotices.txt')
    }
    Get-ChildItem $app -Filter '*.pdb' -Recurse | Remove-Item
    # API documentation files (X.xml next to X.dll) are for developers, not for running the app.
    Get-ChildItem $app -Filter '*.xml' | Where-Object { Test-Path (Join-Path $app ($_.BaseName + '.dll')) } | Remove-Item
    # Entry by entry with "/" (the ZIP rule): Windows PowerShell 5.1 writes "\" with Compress-Archive and with
    # ZipFile.CreateFromDirectory alike, which other unzip tools turn into file names. The folder is the zip's root.
    $zip = [IO.Compression.ZipFile]::Open((Join-Path $out "$($v.Name).zip"), [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($file in Get-ChildItem $app -Recurse -File) {
            $entry = 'SenseBridge/' + $file.FullName.Substring($app.Length).TrimStart('\').Replace('\', '/')
            [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $file.FullName, $entry, [IO.Compression.CompressionLevel]::Optimal)
        }
    }
    finally {
        $zip.Dispose()
    }
    Remove-Item -Recurse -Force $stage
}

$sums = Get-ChildItem $out -Filter '*.zip' | Sort-Object Name | ForEach-Object {
    '{0}  {1}' -f (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant(), $_.Name
}
# LF line ends, so `sha256sum -c` works too (it reads a CR as part of the file name).
[IO.File]::WriteAllText((Join-Path $out 'SHA256SUMS.txt'), ($sums -join "`n") + "`n", [Text.Encoding]::ASCII)
Get-ChildItem $out | ForEach-Object { '{0,-60} {1,8:N1} MB' -f $_.Name, ($_.Length / 1MB) }
