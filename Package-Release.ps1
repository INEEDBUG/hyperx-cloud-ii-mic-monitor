[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$version = (Get-Content -LiteralPath (Join-Path $root 'VERSION') -Raw).Trim()
$dist = Join-Path $root 'dist'
$archive = Join-Path $dist "hyperx-cloud-ii-mic-monitor-v$version-windows-x64.zip"
$manifest = Join-Path $dist 'SHA256SUMS.txt'
$stage = Join-Path $env:TEMP ('hyperx-release-' + [guid]::NewGuid().ToString('N'))

if (-not (Test-Path -LiteralPath $dist)) {
    New-Item -ItemType Directory -Path $dist | Out-Null
}

& powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $root 'tests\Test-MonitorSource.ps1')
if ($LASTEXITCODE -ne 0) { throw 'Static safety test failed.' }
& powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $root 'Build-Monitor.ps1')
if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }

New-Item -ItemType Directory -Path (Join-Path $stage 'bin') -Force | Out-Null
try {
    foreach ($relative in @(
        'Analyze-HyperXMic.ps1', 'Build-Monitor.ps1', 'Install-HyperXMonitor.ps1',
        'Uninstall-HyperXMonitor.ps1', 'README.md', 'SECURITY.md', 'AUTHORS.md', 'VERSION'
    )) {
        Copy-Item -LiteralPath (Join-Path $root $relative) -Destination (Join-Path $stage $relative)
    }
    Copy-Item -LiteralPath (Join-Path $root 'bin\HyperXMicMonitor.exe') -Destination (Join-Path $stage 'bin\HyperXMicMonitor.exe')
    if (Test-Path -LiteralPath $archive) { Remove-Item -LiteralPath $archive -Force }
    Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $archive -CompressionLevel Optimal
    $hash = (Get-FileHash -Algorithm SHA256 -LiteralPath $archive).Hash.ToLowerInvariant()
    "$hash  $([IO.Path]::GetFileName($archive))" | Set-Content -LiteralPath $manifest -Encoding ascii
    Write-Host "Release artifact: $archive"
    Write-Host "Checksums: $manifest"
} finally {
    if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
}
