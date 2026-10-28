# Hotspot

Finds what makes Windows feel slow (mouse lag, hitches, slow app launches) and names the
culprit: a process, a driver, memory pressure, the disk, or "unknown stall".

* **`hotspotd.exe`** (C++, no dependencies beyond Windows): the collector. It samples once a second and runs per-user (no admin) or as a LocalSystem service.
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

Bad seconds are grouped into **incidents** (in `incidents.jsonl`). Each incident also saves a
**timeline**: every one-second sample from 30 s before it to its end, as
`captures\incident-<start>-<end>.jsonl` (newest 50 kept). Click an incident in the flyout to see it:
a per-second verdict strip, small multiples of wake delay, CPU, DPC/ISR, memory, hard faults and
disk latency, and the processes that were hot. If you feel lag the detector missed, press
**Capture now** (Ctrl+Alt+L): the last minute becomes a "marked" incident with its own timeline,
and the incident viewer opens automatically once it is saved. Automatic incidents and recent
incidents replayed on reconnect do not open the viewer. If the collector is still loading or
disconnects before completion, wait for it to reconnect and try **Capture now** again.
With admin, the **adaptive deep capture** also arms WPR in memory-only circular mode and saves an
`.etl` file when a stall happens. Open the file in Windows Performance Analyzer (WPA). Modes:
Adaptive (default), Always, Off.

## Build

Needs MSVC x64 build tools (VS 2019+) and the .NET 9 SDK.

```
build.cmd
```

This builds `bin\hotspotd.exe`, runs the collector unit tests (`bin\hotspot_tests.exe`), publishes
`bin\HotspotTray.exe`, and runs the tray capture-lifecycle tests (which briefly open test viewers).

## Run (no admin needed)

Run `bin\HotspotTray.exe`. That's it:

* The tray starts the per-user collector (`hotspotd.exe user`) and restarts it if it dies.
* The collector restarts the tray if the tray crashes. If you choose **Exit** in the tray menu, the collector exits too.
* On first run, the tray adds itself to sign-in startup (`HKCU\...\Run`). To turn this off, untick **Start at sign-in**.

Data, logs and incident timelines are in `%LOCALAPPDATA%\Hotspot`.

## Optional: install as a service (admin)

The service adds per-driver DPC/ISR attribution and WPR traces. From an elevated prompt:

```
bin\hotspotd.exe install     :: auto-start service, restart on failure, crash dumps
bin\hotspotd.exe uninstall
```

The service starts the tray in every interactive session and relaunches it if it crashes.
Choosing Exit in the tray menu keeps it closed until your next logon. The tray uses the service
when it is running, and never starts a per-user collector next to it. Service data is in
`%ProgramData%\Hotspot`. `bin\hotspotd.exe console` runs the collector in the foreground for debugging.

## Robustness and cost

* The tray and per-user collector keep each other alive, with backoff. The service restarts itself on failure (SCM recovery).
* Every subsystem fails independently. For example, if ETW is denied, the driver section explains why and everything else keeps working.
* The service pauses its own driver trace if it uses more than 3% of one core for 30 s.
* Logs, captures and incidents are size-capped and rotated.
* The pipe (`\\.\pipe\Hotspot`) accepts local clients only, and users cannot create server instances.

## Limitations

* Without admin, the driver trace and WPR are unavailable. DPC/ISR load still shows per core (not per driver), and incident timelines are still saved.
* GPU stalls are not measured directly; they show up as an "unknown stall".
* Viewing `.etl` captures requires WPA (Windows Performance Toolkit).
