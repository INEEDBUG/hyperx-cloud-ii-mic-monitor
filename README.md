# HyperX Cloud II Passive Microphone Monitor

A low-overhead, read-only Windows diagnostic monitor for intermittent microphone loss on the HyperX Cloud II USB sound card (`VID_03F0`, `PID_0B92`).

The project was built to answer a specific engineering question: when playback remains available but microphone capture becomes silent, did Windows lose the device, did the audio endpoint change, or did the capture path stall while the device stayed online?

## Design goals

- Observe the real Core Audio capture endpoint and sessions instead of inferring microphone use from process presence.
- Never open an audio recording stream.
- Never reset the device, change drivers, or apply an automatic repair.
- Open HID interfaces with shared read access only; interfaces that cannot be shared are skipped.
- Preserve the 60 seconds before and after a candidate event for later analysis.
- Run without a visible window or focus changes during games.

## What it records

- `IAudioMeterInformation` peak level every 750 ms.
- `IAudioSessionManager2` capture-session state every 2 seconds.
- PnP, USB power and Windows Audio service state every 30 seconds.
- Selected Windows Event Log changes.
- Shared-read HID input reports when available.
- Rolling JSONL logs with a 60-minute retention window.

No microphone audio is captured or stored. Logs can still contain process names, device paths and Windows event XML, so review them before sharing.

## Repository layout

- `src/HyperXMicMonitor.cs` — monitor implementation.
- `Build-Monitor.ps1` — builds a local unsigned WinExe with the .NET Framework compiler included in Windows.
- `Install-HyperXMonitor.ps1` — builds, installs a logon task and enables one diagnostic Event Log channel while saving its prior state.
- `Analyze-HyperXMic.ps1` — summarizes the most recent preserved incident or rolling window.
- `Uninstall-HyperXMonitor.ps1` — removes the task and restores Event Log settings; generated files are removed only with `-RemoveGeneratedFiles`.
- `tests/Test-MonitorSource.ps1` — static safety and feature-contract checks.

## Requirements

- Windows 10 or Windows 11 x64.
- Windows PowerShell 5.1.
- .NET Framework 4.x compiler at `%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe`.
- Administrator approval for installation because the installer enables a diagnostic Event Log channel and creates a scheduled task.

## Build and test

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\tests\Test-MonitorSource.ps1
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Build-Monitor.ps1
```

## Install

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Install-HyperXMonitor.ps1
```

After a suspected fault:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Analyze-HyperXMic.ps1
```

Uninstall while preserving generated evidence:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Uninstall-HyperXMonitor.ps1
```

Remove generated binaries, logs, reports and state as well:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Uninstall-HyperXMonitor.ps1 -RemoveGeneratedFiles
```

## Optional machine-specific probes

The public build contains no workstation-specific USB topology. Optional PnP probes can be enabled with environment variables:

- `HYPERX_AUDIO_ENDPOINT`
- `HYPERX_DEVICE_INSTANCE`
- `HYPERX_USB_AUDIO_INSTANCE`
- `HYPERX_HID_INSTANCE`
- `HYPERX_ROOT_HUB_INSTANCE`
- `HYPERX_HOST_CONTROLLER_INSTANCE`
- `HYPERX_ENDPOINT_EVENT_MARKER`

The main product instance defaults to `USB\VID_03F0&PID_0B92\00000000`; interface, root-hub and controller probes default to `not_configured`.

## Measured overhead

On the original Windows 11 workstation, a 45-second game-process run measured approximately 0.0058% total CPU, 34.9 MB working set and 44.5 KB/minute of log growth. These figures are a single-machine observation, not a universal benchmark.

## Limitations

- Candidate incidents are evidence-preservation triggers, not automatic diagnoses.
- The physical 7.1 button's HID report mapping remains unverified.
- Device names and interfaces can differ by firmware revision and Windows localization.
- The locally built executable is not digitally signed.

This is an independent diagnostic project and is not affiliated with or endorsed by HyperX or HP.

## Developers

- **INEEDBUG** — product owner, requirements, key engineering decisions, acceptance and release.
- **OpenAI Codex** — AI development collaborator for implementation, refactoring, testing, documentation and release engineering.
- **Hermes Agent** — AI development collaborator for diagnostic reasoning, workflow design and project iteration.

See [`AUTHORS.md`](AUTHORS.md) for the attribution policy.
