# Verifies native/win-x64/hidapi.dll against the committed SHA-256 (SPEC §6: CI checks the hash).
# Exit code 0 = match, 1 = mismatch or missing file.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$dll = Join-Path $root 'native/win-x64/hidapi.dll'
$expectedFile = Join-Path $root 'native/win-x64/hidapi.dll.sha256'
if (-not (Test-Path $dll) -or -not (Test-Path $expectedFile)) {
    Write-Error "hidapi.dll or its .sha256 file is missing"
    exit 1
}
$expected = ((Get-Content $expectedFile -Raw).Trim() -split '\s+')[0].ToUpperInvariant()
$actual = (Get-FileHash -Algorithm SHA256 $dll).Hash.ToUpperInvariant()
if ($actual -ne $expected) {
    Write-Error "hidapi.dll hash mismatch: expected $expected, got $actual"
    exit 1
}
Write-Host "hidapi.dll SHA-256 OK ($actual)"
