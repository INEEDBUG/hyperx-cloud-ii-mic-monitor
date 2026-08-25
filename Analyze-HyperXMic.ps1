[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$rolling = Join-Path $root 'Logs\Rolling'
$incidents = Join-Path $root 'Logs\Incidents'
$reports = Join-Path $root 'Reports'
New-Item -ItemType Directory -Path $reports -Force | Out-Null

function Read-JsonLines([string[]]$Files) {
    foreach ($file in $Files) {
        if (-not (Test-Path $file)) { continue }
        $stream = $reader = $null
        try {
            $stream = [IO.File]::Open($file, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::ReadWrite)
            $reader = [IO.StreamReader]::new($stream, [Text.Encoding]::UTF8, $true)
            while (-not $reader.EndOfStream) {
                $line = $reader.ReadLine()
                if ([string]::IsNullOrWhiteSpace($line)) { continue }
                try { $line | ConvertFrom-Json } catch { }
            }
        } finally {
            if ($reader) { $reader.Dispose() } elseif ($stream) { $stream.Dispose() }
        }
    }
}

$latestIncident = Get-ChildItem -LiteralPath $incidents -Directory -ErrorAction SilentlyContinue |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1

if ($latestIncident) {
    $meta = Get-Content -LiteralPath (Join-Path $latestIncident.FullName 'incident.json') -Raw | ConvertFrom-Json
    $trigger = [datetimeoffset]::Parse($meta.trigger).LocalDateTime
    $sourceDir = $latestIncident.FullName
    $reason = ($meta.reasons -join ', ')
} else {
    $sourceDir = $rolling
    $events = @(Read-JsonLines @(Get-ChildItem "$rolling\events-*.jsonl" -ErrorAction SilentlyContinue | Select-Object -ExpandProperty FullName))
    $marker = $events | Where-Object { $_.type -in 'hid_input_report','incident_pending' } |
        Sort-Object { [datetimeoffset]::Parse($_.time) } -Descending | Select-Object -First 1
    if ($marker) { $trigger = [datetimeoffset]::Parse($marker.time).LocalDateTime; $reason = "rolling marker: $($marker.type)" }
    else { $trigger = Get-Date; $reason = 'No preserved incident; analyzing latest two minutes.' }
}

$from = $trigger.AddSeconds(-60)
$to = $trigger.AddSeconds(60)
$sampleFiles = @(Get-ChildItem "$sourceDir\samples-*.jsonl" -ErrorAction SilentlyContinue | Select-Object -ExpandProperty FullName)
$eventFiles = @(Get-ChildItem "$sourceDir\events-*.jsonl" -ErrorAction SilentlyContinue | Select-Object -ExpandProperty FullName)
$samples = @(Read-JsonLines $sampleFiles | Where-Object {
    $t = [datetimeoffset]::Parse($_.time).LocalDateTime; $t -ge $from -and $t -le $to
})
$events = @(Read-JsonLines $eventFiles | Where-Object {
    $t = [datetimeoffset]::Parse($_.time).LocalDateTime; $t -ge $from -and $t -le $to
})

$intervals = @($samples.interval_ms | Where-Object { $_ -gt 0 } | Sort-Object)
function Percentile($a, [double]$p) {
    if (-not $a -or $a.Count -eq 0) { return $null }
    return [math]::Round([double]$a[[math]::Min($a.Count-1,[math]::Floor(($a.Count-1)*$p))],3)
}
$peaks = @($samples.peak | Where-Object { $_ -ge 0 })
$nonzero = @($peaks | Where-Object { $_ -gt 0.0005 }).Count
$hid = @($events | Where-Object type -eq 'hid_input_report')
$sessionChanges = @($events | Where-Object type -eq 'capture_sessions_changed')
$stateChanges = @($events | Where-Object type -eq 'slow_state_changed')
$windowsEvents = @($events | Where-Object type -eq 'windows_event')

$lines = [Collections.Generic.List[string]]::new()
$lines.Add('HyperX Cloud II microphone timeline analysis')
$lines.Add("Generated: $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss.fff zzz')")
$lines.Add("Trigger: $($trigger.ToString('yyyy-MM-dd HH:mm:ss.fff'))")
$lines.Add("Reason: $reason")
$lines.Add("Window: $($from.ToString('HH:mm:ss.fff')) through $($to.ToString('HH:mm:ss.fff'))")
$lines.Add('')
$lines.Add("Samples: $($samples.Count); valid peak samples: $($peaks.Count); non-zero peak samples: $nonzero")
if ($peaks.Count) { $lines.Add("Peak min/max: $([math]::Round(($peaks|Measure-Object -Minimum).Minimum,6)) / $([math]::Round(($peaks|Measure-Object -Maximum).Maximum,6))") }
$lines.Add("Sampling interval ms p50/p95/max: $(Percentile $intervals .5) / $(Percentile $intervals .95) / $(if($intervals.Count){[math]::Round($intervals[-1],3)})")
$lines.Add("HID reports: $($hid.Count); session changes: $($sessionChanges.Count); device/service changes: $($stateChanges.Count); Windows events: $($windowsEvents.Count)")
$lines.Add('')
$lines.Add('Timeline events:')
foreach ($e in $events | Sort-Object { [datetimeoffset]::Parse($_.time) }) {
    $extra = switch ($e.type) {
        'hid_input_report' { " bytes=$($e.bytes)" }
        'capture_sessions_changed' { " sessions=" + (($e.sessions | ForEach-Object { "$($_.Pid):$($_.Process):$($_.State)" }) -join ';') }
        'windows_event' { " $($e.provider) id=$($e.id) level=$($e.level) exact=$($e.exact_hyperx)" }
        'incident_pending' { " reason=$($e.reason)" }
        default { '' }
    }
    $lines.Add("$($e.time) $($e.type)$extra")
}
$lines.Add('')
$lines.Add('Interpretation note: candidate markers are evidence-preservation triggers, not automatic fault diagnoses.')

$out = Join-Path $reports ("Analysis-{0}.txt" -f (Get-Date -Format 'yyyy-MM-dd_HH-mm-ss'))
[IO.File]::WriteAllLines($out, $lines, [Text.UTF8Encoding]::new($false))
$lines
Write-Host "`nSaved: $out"
