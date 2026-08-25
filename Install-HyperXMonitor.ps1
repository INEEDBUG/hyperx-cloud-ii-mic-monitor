[CmdletBinding()]
param([switch]$Elevated)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$taskName = 'HyperX Cloud II Mic Monitor'
$exe = Join-Path $root 'bin\HyperXMicMonitor.exe'
$settings = Join-Path $root 'install-settings.json'

$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    if ($Elevated) { throw 'Administrator elevation was not granted.' }
    $args = @('-NoProfile','-ExecutionPolicy','Bypass','-File',('"' + $PSCommandPath + '"'),'-Elevated')
    $p = Start-Process powershell.exe -Verb RunAs -ArgumentList $args -Wait -PassThru
    if ($p.ExitCode -ne 0) { throw "Elevated installer failed with exit code $($p.ExitCode)." }
    return
}

if (-not (Test-Path $exe)) {
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $root 'Build-Monitor.ps1')
    if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
}

$channelsToEnable = @('Microsoft-Windows-DriverFrameworks-UserMode/Operational')
$saved = if (Test-Path $settings) {
    @((Get-Content -LiteralPath $settings -Raw | ConvertFrom-Json).Channels)
} else {
    @(
        foreach ($name in $channelsToEnable) {
            $log = Get-WinEvent -ListLog $name -ErrorAction Stop
            [pscustomobject]@{ Name=$name; WasEnabled=[bool]$log.IsEnabled; MaximumSizeInBytes=[long]$log.MaximumSizeInBytes }
        }
    )
}
foreach ($name in $channelsToEnable) {
    $log = Get-WinEvent -ListLog $name -ErrorAction Stop
    if (-not $log.IsEnabled) {
        & wevtutil.exe sl $name /e:true /ms:8388608
        if ($LASTEXITCODE -ne 0) { throw "Unable to enable Event Log channel: $name" }
    }
}
[pscustomobject]@{
    InstalledAt=(Get-Date).ToString('o'); TaskName=$taskName; Channels=$saved
} | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $settings -Encoding UTF8

$taskCommand = '"' + $exe + '"'
& schtasks.exe /Create /TN $taskName /SC ONLOGON /TR $taskCommand /RL LIMITED /F | Out-Host
if ($LASTEXITCODE -ne 0) { throw 'Unable to create logon scheduled task.' }

Get-Process HyperXMicMonitor -ErrorAction SilentlyContinue | Stop-Process -Force
& schtasks.exe /Run /TN $taskName | Out-Host
if ($LASTEXITCODE -ne 0) { throw 'Task was created but could not be started.' }
Write-Host "Installed and started: $taskName"
