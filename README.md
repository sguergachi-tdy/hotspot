# Hotspot

Finds what makes Windows feel slow (mouse lag, hitches, slow app launches) and names the
culprit: a process, a driver, memory pressure, the disk, or "unknown stall".

* **`hotspotd.exe`** (C++, no dependencies beyond Windows): a LocalSystem service that samples once a second.
* **`HotspotTray.exe`** (C# WinForms, no NuGet packages): the tray icon and hotspot flyout.

## What it measures

| Signal | How | Points at |
|---|---|---|
| Stall canaries | Two threads (time-critical / normal) on high-resolution timers; lateness of their wakeups | DPC/ISR or power-state stalls / CPU contention |
| Driver DPC/ISR time | Private ETW kernel session (needs SYSTEM) | The specific `.sys` driver |
| Per-process CPU, hard faults, I/O, private memory | `NtQuerySystemInformation` | The specific process |
| CPU / DPC / interrupt per core | `SystemProcessorPerformanceInformation` | Interrupt storms |
| Memory load, commit | `GlobalMemoryStatusEx` | Paging pressure |
| Disk latency and queue | `IOCTL_DISK_PERFORMANCE` | Disk saturation |
| Hung windows | Tray: `IsHungAppWindow` | "Not Responding" apps |

Bad seconds are grouped into **incidents** (in `incidents.jsonl`). When trouble starts, the
**adaptive deep capture** arms WPR in memory-only circular mode and saves an `.etl` file when a
stall happens. Open the file in Windows Performance Analyzer (WPA). Modes: Adaptive (default),
Always, Off.

## Build

Needs MSVC x64 build tools (VS 2019+) and the .NET 9 SDK.

```
build.cmd
```

This builds `bin\hotspotd.exe`, runs the unit tests (`bin\hotspot_tests.exe`), and publishes `bin\HotspotTray.exe`.

## Install / run

From an elevated prompt:

```
bin\hotspotd.exe install     :: auto-start service, restart on failure, crash dumps
bin\hotspotd.exe uninstall
```

The service starts the tray in every interactive session and relaunches it if it crashes.
Choosing Exit in the tray menu keeps it closed until your next logon.

To try it without installing, run `bin\hotspotd.exe console`, then `bin\HotspotTray.exe`.
Without admin rights, the driver trace and WPR capture are unavailable, and the app shows this.

Data, logs and captures are in `%ProgramData%\Hotspot` (service) or `%LOCALAPPDATA%\Hotspot` (console).

## Robustness and cost

* The service restarts itself on failure (SCM recovery); the tray reconnects with backoff.
* Every subsystem fails independently. For example, if ETW is denied, the driver section shows "off" and everything else keeps working.
* The service pauses its own driver trace if it uses more than 3% of one core for 30 s.
* Logs, captures and incidents are size-capped and rotated.
* The pipe (`\\.\pipe\Hotspot`) accepts local clients only, and users cannot create server instances.

## Limitations

* The driver trace and WPR need the service running as SYSTEM (or console mode run elevated).
* GPU stalls are not measured directly; they show up as an "unknown stall".
* Viewing `.etl` captures requires WPA (Windows Performance Toolkit).
