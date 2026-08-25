$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$source = Get-Content -LiteralPath (Join-Path $root 'src\HyperXMicMonitor.cs') -Raw

$required = @(
    'IAudioMeterInformation',
    'IAudioSessionManager2',
    'GetPeakValue',
    'GetSessionEnumerator',
    'GENERIC_READ',
    'CM_Get_DevNode_Status',
    'QueryServiceStatusEx',
    'EventLogWatcher',
    'RetentionMinutes = 60',
    'SampleIntervalMs = 750'
)

foreach ($token in $required) {
    if (-not $source.Contains($token)) { throw "Missing required implementation token: $token" }
}
if ($source -notmatch 'FILE_SHARE_READ\s*\|\s*Native\.FILE_SHARE_WRITE') {
    throw 'HID shared-read flags are missing.'
}
if ($source -match 'GENERIC_WRITE|WriteFile\s*\(') {
    throw 'HID implementation must never request write access or send reports.'
}
foreach ($privatePattern in @(
    'C:\\Users\\[^\\]+',
    'USB\\ROOT_HUB30\\[0-9]+&',
    'PCI\\VEN_[0-9A-F]{4}&DEV_[0-9A-F]{4}.*\\[0-9]+&',
    '\{0\.0\.1\.00000000\}\.\{[0-9A-F-]{36}\}'
)) {
    if ($source -match $privatePattern) { throw "Machine-specific identifier pattern found: $privatePattern" }
}
'PASS: source safety and feature contract'
