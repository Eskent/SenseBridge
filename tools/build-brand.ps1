# Rebuilds every brand asset in assets/brand from code (SPEC §9.5): SVG, PNG, ICO, tray icons, brand board.
# Usage:  pwsh tools/build-brand.ps1      (or: powershell -ExecutionPolicy Bypass -File tools/build-brand.ps1)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
dotnet run --project (Join-Path $root 'tools/SenseBridge.BrandGen') -c Release -- $root
if ($LASTEXITCODE -ne 0) { throw "BrandGen failed ($LASTEXITCODE)" }
