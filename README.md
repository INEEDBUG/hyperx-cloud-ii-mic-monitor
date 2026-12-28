# HyperX Cloud II Passive Microphone Monitor

**Still hear the game, but nobody can hear you?** This Windows monitor builds a timeline of microphone dropouts on the HyperX Cloud II USB sound card.

![Illustration of a microphone dropout. The input peak falls silent briefly and then returns.](docs/images/overview.svg)

[Build](#build-before-installing) · [Capture a dropout](#capture-the-next-dropout) · [Read the timeline](#what-the-timeline-contains) · [Uninstall](#remove-the-monitor)

Check whether the device disappeared, the capture endpoint changed or the input level fell while the audio session stayed active. The background monitor reads levels and device state without recording audio, taking focus, resetting devices or trying to repair them.

**Target hardware** · HyperX Cloud II USB sound card (`VID_03F0`, `PID_0B92`)

## Build before installing

Use Windows 10 or 11 x64 and Windows PowerShell 5.1. The build uses the .NET Framework 4.x C# compiler at `%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe`. Run these from the repository root to check the source and build the unsigned Windows executable.

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\tests\Test-MonitorSource.ps1
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Build-Monitor.ps1
```

The [build script](Build-Monitor.ps1) creates `bin\HyperXMicMonitor.exe`. The [static checks](tests/Test-MonitorSource.ps1) cover source-level safety and feature expectations.

## Capture the next dropout

1. Run the [installer](Install-HyperXMonitor.ps1) and approve the administrator prompt. It builds the executable if needed, creates and starts a logon task, and saves the previous settings for the Windows Driver Frameworks event channel before enabling it if needed.

   ```powershell
   powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Install-HyperXMonitor.ps1
   ```

2. After a suspected dropout, leave the monitor running for at least another minute so it can finish preserving any candidate incident. Run the [analyzer](Analyze-HyperXMic.ps1).

   ```powershell
   powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Analyze-HyperXMic.ps1
   ```

3. Open the generated `Reports\Analysis-*.txt`. It summarizes the latest saved incident or recent rolling data and lines up peak levels, session changes and device events. An active session with sustained low levels can flag a window for manual diagnosis.

## What the timeline contains

| Signal | How it is sampled |
| --- | --- |
| Core Audio capture endpoint and peak level | Peak samples every 750 ms through `IAudioMeterInformation` |
| Capture-session state | Every 2 seconds through `IAudioSessionManager2` |
| Plug and Play, USB power and Windows Audio services | Every 30 seconds, with extra checks after selected events |
| Windows events and HID input | Selected event channels and shared-read HID interfaces when available |

Rolling JSONL logs have a 60-minute retention window. A candidate incident preserves up to 60 seconds on either side of the trigger. HID interfaces that cannot be opened with shared read access are skipped. Logs and reports can contain process names, timestamps, device paths, endpoint identifiers and Windows event XML. Review and redact them before sharing. [Security and privacy details](SECURITY.md)

## Remove the monitor

The [uninstaller](Uninstall-HyperXMonitor.ps1) stops the monitor, removes the task and restores saved Event Log settings. It preserves logs, reports and binaries by default.

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Uninstall-HyperXMonitor.ps1
```

To remove the generated binaries, logs, reports and state as well, add `-RemoveGeneratedFiles`.

## Device options and limits

The public build uses `HyperX Virtual Surround Sound` as the default endpoint name and `USB\VID_03F0&PID_0B92\00000000` as the main device instance. Firmware and Windows localization can affect names and interfaces. Interface, root hub and controller probes report `not_configured` until configured. The HID report mapping of the physical 7.1 button remains unverified.

<details>
<summary>Optional environment variables</summary>

- `HYPERX_AUDIO_ENDPOINT`
- `HYPERX_DEVICE_INSTANCE`
- `HYPERX_USB_AUDIO_INSTANCE`
- `HYPERX_HID_INSTANCE`
- `HYPERX_ROOT_HUB_INSTANCE`
- `HYPERX_HOST_CONTROLLER_INSTANCE`
- `HYPERX_ENDPOINT_EVENT_MARKER`

</details>

On the original Windows 11 workstation, a 45-second run alongside a game measured about 0.0058% total CPU, a 34.9 MB working set and 44.5 KB/minute of log growth. Figures reflect that single workstation and run.

[Monitor source](src/HyperXMicMonitor.cs) · [Release packaging script](Package-Release.ps1) · [Project ownership](AUTHORS.md)

INEEDBUG owns the project, requirements, key engineering decisions, acceptance and release. This independent diagnostic project has no affiliation with or endorsement from HyperX or HP.
