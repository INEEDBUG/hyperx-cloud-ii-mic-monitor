[CmdletBinding()]
param([switch]$Elevated, [switch]$RemoveGeneratedFiles)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$settingsPath = Join-Path $root 'install-settings.json'
$taskName = 'HyperX Cloud II Mic Monitor'

$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    if ($Elevated) { throw 'Administrator elevation was not granted.' }
    $args = @('-NoProfile','-ExecutionPolicy','Bypass','-File',('"' + $PSCommandPath + '"'),'-Elevated')
    if ($RemoveGeneratedFiles) { $args += '-RemoveGeneratedFiles' }
    $p = Start-Process powershell.exe -Verb RunAs -ArgumentList $args -Wait -PassThru
    if ($p.ExitCode -ne 0) { throw "Elevated uninstaller failed with exit code $($p.ExitCode)." }
    return
}

if (Test-Path $settingsPath) {
    $settings = Get-Content -LiteralPath $settingsPath -Raw | ConvertFrom-Json
    if ($settings.TaskName) { $taskName = $settings.TaskName }
}

Get-Process HyperXMicMonitor -ErrorAction SilentlyContinue | Stop-Process -Force
& schtasks.exe /Delete /TN $taskName /F 2>$null | Out-Null

if ($settings) {
    foreach ($channel in $settings.Channels) {
        $enabled = if ($channel.WasEnabled) { 'true' } else { 'false' }
        & wevtutil.exe sl $channel.Name "/e:$enabled" "/ms:$($channel.MaximumSizeInBytes)"
    }
}

if ($RemoveGeneratedFiles) {
    foreach ($relative in @('bin','Logs','Reports','install-settings.json','monitor-status.json')) {
        $path = Join-Path $root $relative
        if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Recurse -Force }
    }
}
Write-Host 'Uninstalled: task and monitor stopped; changed Event Log settings restored.'
if (-not $RemoveGeneratedFiles) {
    Write-Host 'Generated logs, reports and binaries were preserved. Re-run with -RemoveGeneratedFiles to remove them.'
}
