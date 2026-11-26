# Hotspot

Finds what makes Windows feel slow (mouse lag, hitches, slow app launches) and names the
culprit: a process, a driver, memory pressure, the disk, or "unknown stall".

* **`hotspotd.exe`** (C++, no dependencies beyond Windows): the collector. It samples once a second and runs per-user (no admin) or as a LocalSystem service.
* **`HotspotTray.exe`** (C# WinForms, with the GitHub Copilot SDK): the tray icon and hotspot flyout.

## What it measures

| Signal | How | Points at |
|---|---|---|
| Stall canaries | Two threads (time-critical / normal) on high-resolution timers; lateness of their wakeups | DPC/ISR or power-state stalls / CPU contention |
| Driver DPC/ISR time | Private ETW kernel session (needs SYSTEM) | The specific `.sys` driver |
| Per-process CPU, hard faults, I/O, private memory | `NtQuerySystemInformation` (each snapshot used for one second only; a late query shows "not measured" rather than repeating old numbers) | The specific process |
| GPU engine load, per process | PDH `\GPU Engine(*)\Utilization Percentage` (no admin) | A GPU-heavy app or the display driver |
| GPU memory | PDH `\GPU Adapter Memory(*)\Dedicated Usage`, matched to the same adapter's DXGI capacity (no admin) | A busy GPU running out of its own memory; not available on shared-memory-only GPUs |
| CPU clock | PDH `\Processor Information(_Total)\% Processor Performance` (no admin; % of base speed) | Reduced speed; not proof of thermal throttling |
| CPU performance limit | PDH `% Performance Limit` and raw `Performance Limit Flags` (no admin) | Windows policy or platform restrictions; not proof of overheating |
| Busiest CPU core (logical) | Existing per-processor CPU time deltas (no extra OS query) | A busy logical core hidden by low total CPU use |
| CPU queue | PDH `\System\Processor Queue Length`, alongside logical CPU count (no admin) | Ready threads waiting for CPU time; an instantaneous snapshot, not an interval average |
| Thread switches | PDH `\System\Context Switches/sec` (no admin) | CPU scheduling pressure when many threads are also waiting |
| Paging traffic | PDH `\Memory\Pages Input/sec` and `Pages Output/sec` (no admin) | Disk-backed page reads and writes to free RAM; reads include mapped files, not just pagefile |
| Kernel RAM | PDH `\Memory\Pool Nonpaged Bytes` (no admin) | RAM that Windows and drivers cannot give back by paging; high use is not proof of a leak |
| Pending writes | PDH `\Memory\Modified Page List Bytes` with `\PhysicalDisk(_Total)\Avg. Disk sec/Write` (no admin) | Data waiting in RAM while disk writes take longer |
| Windows drive space | `GetDiskFreeSpaceEx` and PDH `\LogicalDisk(<Windows drive>)\Avg. Disk sec/Transfer` (no admin) | Low free space alongside slow requests to the same drive |
| Power mode | `PowerRegisterForEffectivePowerModeNotifications` (Windows 10 1809+, no admin) | Energy saver or Best power efficiency slowing the CPU; a clue only while lag is measured |
| Performance / efficiency core use | `GetSystemCpuSetInformation` core classes plus per-core CPU time (hybrid CPUs only, no admin) | Busy efficiency cores while performance cores sit idle; a clue, not per-app core placement |
| CPU / DPC / interrupt per core | `SystemProcessorPerformanceInformation` | Interrupt storms |
| Memory load, commit | `GlobalMemoryStatusEx` | Paging pressure |
| Disk latency and queue | `IOCTL_DISK_PERFORMANCE` | Disk saturation |
| Hung windows | Tray: `IsHungAppWindow` | "Not Responding" apps |

When Live sees Windows below Best performance (Energy saver, Best power efficiency or Balanced), or a power-mode diagnosis appears, and Best performance is not already saved for the active source, Windows 11 23H2 and newer can switch to Best performance without admin. The button changes only the active AC or battery setting, confirms the effective mode, and offers Power & battery settings if Windows does not apply it. Best performance may use more battery.

Bad seconds are grouped into **incidents** (in `incidents.jsonl`). Each incident also saves a
**timeline**: every one-second sample from 30 s before it to its end, as
`captures\incident-<start>-<end>.jsonl` (newest 50 kept). Click an incident in the flyout to see it:
the suspected culprit above aligned graphs of wake delay, CPU, CPU clock, GPU, DPC/ISR, memory, paging and
disk latency. If you feel lag the detector missed, press
**Capture now** (Ctrl+Alt+L): the last minute becomes a "marked" incident with its own timeline,
without the automatic incidents' extra lead-in. The incident viewer opens automatically once it is
saved. Automatic incidents and recent incidents replayed on reconnect do not open the viewer. If
the collector is still loading or disconnects before completion, wait for it to reconnect and try
**Capture now** again.
With admin, the **adaptive deep capture** also arms WPR in memory-only circular mode and saves an
`.etl` file when a stall happens. Open the file in Windows Performance Analyzer (WPA). Modes:
Adaptive (default), Always, Off.

## Read the bottleneck

The UI is dark, borderless, and monospaced (Cascadia Mono, falling back to Consolas),
with an eight-point spacing grid and distinct culprit, evidence, and metadata type.
Window icons use Segoe Fluent Icons, falling back to Segoe MDL2 Assets on older Windows versions.
See [DESIGN.md](DESIGN.md) for what belongs in Live versus an incident report.

* **Live status**: left-click the tray icon for the current bottleneck and next step, then **Last incident**
  (click it to open its report). Any **Not responding** warning appears below the incident and above the graphs.
  The bottom graphs show the last minute of RAM use and the
  CPU use. These two graphs never switch resources. Labels stay grey. Values that display as 98% or
  higher turn red. Otherwise, readings above 80% turn yellow and lower or missing readings stay grey.
  Grey dotted lines estimate the trend between recorded samples across gaps. They aren't readings you can review.
  Only the resource name and current percentage
  are labelled, without redundant 0-100% ranges. Move the pointer anywhere across the graph area
  to preview the readings and diagnosis at that time. The continuous playhead runs from the bottleneck
  lane through both graphs. It brightens while reviewing and sits at the right edge in subtle grey in Live.
  Move off the graph to return to Live. Above Memory and CPU, a dot marks a one-sample bottleneck and
  a line shows how long the same bottleneck lasted. Click a mark or use the arrow keys to keep a sample
  selected, then press Esc or End to return to Live.
  The popup always docks to the notification-area corner,
  directly above the taskbar, sized for that monitor's DPI before it appears. The separate **Capture now** button saves and opens a report;
  it is an action, not a page. **Live / History / Top causes** are underlined page selectors.
  The pin beside Close keeps the popup on top of other windows and open when you click elsewhere,
  including while an incident report is open. The pin fills in when active. Click it again to unpin.
  Diagnosis, graph labels, incident rows, and status share the same text origin.
  Vertical spacing is measured between visible text, not control boxes: lines in an item sit one line
  apart, items add 8 px, sections add 16 px, and a heading sits as close to its content as a line.
  One-line labels center their text so box slack never adds hidden space; empty diagnosis lines
  collapse upward rather than leaving gaps between lines. Live uses one short reading, such as `RAM at 92%`.
  Full evidence, including available RAM and process private memory, stays in the incident report.
  A small gap separates the evidence from the next step and its tightly grouped **Also:** line.
  Line heights come from each font's measured rendered height
  (plus half a grid step of leading, rounded up to the grid), so no text box is shorter than its
  glyphs at any DPI. Live follows a diagnostic-meter layout: the diagnosis and **Last incident**
  with its status appear above the Memory/CPU graphs.
  The reserved warning row and bottleneck lane provide the spacing before Memory, without an extra
  section gap. The button row has a 24 px top gap.
  **Capture now** and the power action sit side by side in a fixed bottom control strip with no
  divider rule. The row stays put when the power action is hidden.
  Live and incident review hide the power button and recommendation when Best performance is already
  saved for the active source, without adding a background status message. Other next steps stay
  focused on the current diagnosis.
  Live updates never move the buttons or incident row, shift the graphs, or resize the popup.
  All text is monospaced. Graph values use fixed-width slots and diagnosis text uses normal spacing.
  When a monitor is connected, disconnected or rescaled, the popup rebuilds its width at the new DPI and
  re-docks above the tray, unless you are dragging it.
  **`[ kill ]`**, right-aligned on the character grid with the value column, sits at the right of the suspect's name when the live diagnosis blames one specific user
  process (never "system", "Process not identified", a driver, the Windows System process, or Hotspot itself).
  It is muted at rest; on hover or keyboard focus it eases in over 140 ms (text turns red,
  corner marks draw in, and the word decodes through terminal glyphs, locking in letter by letter; pressing
  clamps the marks in, with no fill behind it), or jumps straight there when Windows animations are off. The first click arms it:
  the button reads `[ confirm ]` and the next-step line becomes the prompt `$ kill -9 PID name`, with the
  evidence in its tooltip and accessible description. A second click within five seconds ends that process;
  Esc, the timeout, hiding the popup or a changed suspect disarm it. The kill targets the PID and checks its
  creation time and image name first, so a reused PID is refused, and critical, protected, elevated or other
  users' processes are refused (the tray runs without admin). The result prints in place — `killed PID name`,
  or `kill: reason` in red — and every attempt is logged to `tray.log`. **Last incident** offers the same
  `[ kill ]` on its heading line while that incident's suspect (same PID, creation time and image) is still
  running; its prompt and result replace the heading. A yellow **Not responding** line under the current
  bottleneck offers the same two-step action when the window's owning process can be identified.
  Incident reports never offer kill.
  **History** switches
  the same tray popup in place to search the newest 50 incidents, retained across restarts. Each row shows
  how long ago it happened ("5 min ago", "3 hrs ago") under its time. **Files** and **Clear** follow the last
  visible row or status message without reserving space for empty rows or messages.
  **Clear** (beside **Files**) asks for a second click within five seconds, then has the collector delete
  every incident: its in-memory list, `incidents.jsonl` and `.1`, and the `captures\incident-*.jsonl` timelines.
  WPR traces (`.etl`) are kept. History empties only once the collector confirms.
  **Top causes** ranks every culprit across the whole saved incident log (`incidents.jsonl` and its rotated
  `.1` file in the collector's data folder, re-read in the background each time the tab opens), by total
  disrupted time, then incident count, then recency. Each row shows the total time, the culprit's most frequent
  mechanism, its incident count and when it was last seen; captures with nothing measured are not counted.
  Whole rows fit above the history summary without changing the popup size; short rankings keep the summary next to the list.
  Choosing a cause shows its incidents in History (which holds only the newest 50, so older ones are counted but not listed).
  **Live** switches back without moving or resizing the popup; search and selection are preserved.
  Only opening an incident creates a report window. Click a row or use arrows and Enter;
  Ctrl+F searches. Each window stays cloaked until every control has painted its first frame,
  and each control draws into its own back buffer, so opening, closing, and scrolling never paint
  piecemeal, while a hover or live update repaints only what changed (well under the 8 ms frame
  budget of a 120 Hz display); keyboard navigation and screen-reader
  access are retained. Saved history stays available offline.
* **Controls**: actions are outlined buttons; hover fills the surface, press darkens it, and keyboard
  focus draws a bright outline. Page selectors underline on hover and in accent when selected.
* **Incident report**: the diagnosis sits above aligned small multiples. Hover to inspect a second,
  click to pin it, or focus the chart and use Left/Right, Home, and End. The diagnosis follows that
  same second, immediately, with an accent crosshair and aligned values. Click a pinned
  second again, press Escape, or (when unpinned) move off the chart to return to the incident overview.
  Under the inspected time (or "Saved peaks") the report shows how long ago it was to the second ("5m 07s ago"), ticking while it stays open.
  In Saved peaks, a dotted line marks the incident start and the shaded band shows its duration.
  Values show independent peaks including the lead-in, not one simultaneous moment.
  Hover a graph's info icon or label to see its scale, what it measures, and what a high reading (**If High:**) can mean.
  **More signals** shows GPU memory, kernel RAM, thread switches, pending writes, and free space on the Windows drive alongside wake delay.
  **Main signals** returns to the original graphs without moving the selected second.
  **Copy report** includes all ranked findings. **Files** opens saved captures.
* **Investigate** (incident report) asks Copilot (Claude Sonnet 5.5, high reasoning) to explain the
  incident, through the Copilot SDK and its bundled CLI runtime. It sends only a text digest: the
  ranked findings, peaks, and one line per saved second (system signals plus the top processes and
  drivers). The session has no tools, so the model cannot read files, run commands, or change the
  machine. A progress line under the answer heading shows the stage (ANALYZING until text arrives, then
  WRITING, and finally DONE, STOPPED or FAULT), an amber scanner sweeping a short row of meter cells, and a
  fixed-width elapsed time and output-token count, centered as one compact group; with Windows animations off
  only the clock moves. The count is an estimate marked `~` (streamed answer and thinking text, about four
  characters per token) until Copilot reports the real output tokens, which then replace it. The answer area opens only when the first text arrives, and the answer types in
  behind a block cursor as a short plain-text report: SUMMARY, then "- " bullets under LIKELY CAUSES (with confidence),
  EVIDENCE, BLIND SPOTS and NEXT STEPS. The prompt explains what each signal means and what Hotspot cannot see, marks
  missing seconds as GAP lines and says when the driver trace was off, so a quiet timeline still gets ranked suspects;
  it is a suggestion to verify, not a diagnosis. High reasoning reduces the waiting and token use compared
  with max effort, but may give less depth. An investigation still has a ten-minute time limit; the button
  becomes **Stop** while it runs, and closing the report cancels it. Errors (for example, not signed in
  to Copilot) show in red on the status line and in `tray.log`. Copying a report keeps the failure reason
  visible until you retry; timeouts explicitly offer a retry. You must be signed in to GitHub Copilot.
  The bundled runtime adds about 125 MB to `bin`.

Additional CPU-limit, busiest-core, ready-queue and paging-traffic findings require measured wake delay;
paging traffic also requires high RAM use or commit. They name the system mechanism, not an unrelated top process.
The ten graph lanes stay compact: a leading CPU-limit finding uses the clock lane, busiest-core or queue
uses the CPU lane, and paging traffic uses the paging lane, each with its own label and units.
The extra resource counters are sampled every second, even without lag. Live flags them only as
supporting clues during measured wake delay:

* **GPU memory:** at least 90% of dedicated capacity and an engine on that GPU at least 25% busy.
  The chart tracks whichever dedicated GPU is closest to full; it does not measure a per-app memory budget.
* **Thread switches:** at least 5,000 switches per second per logical CPU, more waiting threads than logical CPUs,
  and delayed normal-priority work.
* **Kernel RAM:** at least 512 MB and 10% of all RAM, with overall RAM at least 90% used.
* **Pending writes:** at least 256 MB and 5% of all RAM waiting to be written, with disk writes averaging at least 25 ms.
* **Possible disk thrashing:** the Windows drive has 10 GB and 10% free or less, requests to that drive average
  at least 25 ms, RAM use or memory commitments are high, and Windows reads and writes at least 1,000 memory pages
  per second in each direction during lag. This does not identify the pagefile drive or prove that freeing space will fix the lag.

These are clues, not proof of a graphics stall, driver leak, or a specific app or drive causing lag.
Select a second and **Copy report** for all added values; Copilot also receives them for every saved second.
Older captures and unsupported counters show not measured, never a healthy zero.
Hotspot does not collect CPU temperature or decode the platform-specific limit flags.
Thermal-zone temperature/reason counters are not readable on every PC. The exact thermal/power reason remains
unconfirmed: a low clock is not proof of throttling, and a reduced Windows performance guarantee is not proof of heat.

Findings are suspected, not proof of cause. High usage alone does not implicate a process.
Unidentified lag stays unidentified; interrupt load means DPC/ISR, not ordinary per-core CPU use.
Every graph labels its own range and uses elapsed time. Gaps and `n/a` mean not measured,
never healthy zero. The shaded interval marks the incident. Capture failures remain visible
even when Windows suppresses notifications. No processes are ended automatically.

The newest 50 timeline files are kept. Metadata may outlive its file; the report explains
unavailable timelines rather than inventing data. Escape closes a report or dismisses the live
popup; drag the header to move a window and its edges to resize.

## Build

Needs MSVC x64 build tools (VS 2019 16.7 or later), the .NET 9 SDK, PowerShell, and network
access on first build (NuGet restores the Copilot SDK).

```
build.cmd
```

This builds `bin\hotspotd.exe`, publishes `bin\HotspotTray.exe`, and runs the collector and tray
tests (the tray checks use a private desktop, so their windows cannot steal focus; copy-report checks
overwrite Windows' shared clipboard). Changed C++ files and their actual header dependents are
compiled in parallel; unchanged objects and .NET outputs are reused. Both test suites still run
on every build, in parallel. The tray tests reference the actual tray assembly rather than compiling
its source twice; mismatched outputs are rebuilt before testing. A Git revision change also rebuilds
both so their embedded version stays current. If Git is unavailable in a checkout, the build warns
and rebuilds those outputs rather than reusing an uncertain version. There are no test-only
production functions. A clean build takes longer.

To build without replacing a running installation, choose a separate output directory:

```
set "HOTSPOT_BIN=%CD%\bin-staging"
build.cmd
set "HOTSPOT_BIN="
```

Builds share `obj` and the tray's intermediate files, so do not run two builds at once.
After an isolated build, `powershell -NoProfile -File tests\build-smoke.ps1` checks incremental
dependencies and missing-output recovery, reusing one MSVC setup for all checks. Add
`-CheckFailure` to also verify that a failing suite fails the build while the other suite still
runs, and that mismatched tray outputs are repaired.

## Run (no admin needed)

### One-click installer

Run `Hotspot.Desktop-win-Setup.exe`. It installs Hotspot for the current user without admin, adds
Desktop and Start-menu shortcuts, and starts the tray. The .NET runtime, collector and Copilot runtime
are bundled; no separate .NET installation is needed. Uninstall through Windows **Installed apps**.
Captures and logs stay in `%LOCALAPPDATA%\Hotspot` after uninstall. The application itself is installed
separately in `%LOCALAPPDATA%\Hotspot.Desktop` so uninstall cannot erase incident history.

To produce an installer from source (same build prerequisites as above):

```
package.cmd -Version 1.0.0
```

This builds and tests in `obj\installer-build`, publishes a clean self-contained Windows x64 payload,
then runs the pinned Velopack tool (Squirrel's successor). Distribute `Releases\Hotspot.Desktop-win-Setup.exe`;
the other generated packages are for future updates and portable use. Increment the three-part version
for each release. Packaging checks verify the archive's bundled runtime and required binaries, matching
tray/collector hashes, excluded test/debug files, and fast-exit install/update/uninstall hooks without installing.
Add `-CopyToDesktop` to also replace **Hotspot Setup.exe** on your Desktop after those checks pass.
This only refreshes the installer; it does not install or restart Hotspot.
No update server or automatic update checks are configured.
The installer is unsigned, so Windows may show an unknown-publisher/SmartScreen warning.
Exit a previously running portable/development copy before installing or launching the installed copy:
Hotspot permits only one tray per session, and an existing collector is reused rather than replaced.

### Portable/development build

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
* Every subsystem fails independently. Without ETW, per-driver names are unavailable; overall interrupt measurements and timelines still work.
* The service pauses its own driver trace if it uses more than 3% of one core for 30 s.
* Logs, captures and incidents are size-capped and rotated.
* Incident files are saved on a background thread, so a stalled disk cannot pause sampling. A save over 1 s is
  logged in `hotspotd.log` as `storage stall: ... took N ms`. The incident reaches the tray after its timeline is saved.
  At most 32 saves wait behind a stalled disk; more are dropped and logged, so memory stays bounded. If
  `incidents.jsonl` cannot be rotated or appended, that is logged, and it never grows past its cap.
* The per-process list runs on its own thread. Under heavy load with many processes, Windows can take over a second
  to list them; the sample waits up to 250 ms (plus any scheduling delay) and uses the last list (up to 3 s old
  from the start of its query, otherwise none), so a slow process query alone does not stop sampling.
  When no process-rate sample is available, paging is shown as not measured, not zero. Sleep,
  scheduling, storage or other slow system calls can still cause gaps. Queries over 1 s are logged as
  `slow process query`, at most once a minute.
* Measured cost (5 min, 20-thread PC): collector about 1.3% of one core and 3 MB private memory; tray 0.2% hidden and
  0.8% with the popup open, about 15-25 MB. Handles, threads and GDI/USER objects stay flat.
* Logs live in `%LOCALAPPDATA%\Hotspot` (the service uses its own data folder). `hotspotd.log` records start and stop
  with the reason (service stop, Windows shutdown, sign-out, console close), an `alive: N samples taken` line each
  minute, `sampling paused N ms` when a tick runs more than a second late, and `slow tick` when a tick wakes over
  300 ms late or runs for over 300 ms (rate-limited separately for ticks above and below 1 s, with how late it woke
  and how long the system sample took). Rate-limited `slow system sample` lines
  break out time spent on CPU, memory, process and disk queries. `tray.log` records tray start and exit,
  Exit from the menu, Windows session ending, collector connect and disconnect, and fatal errors. A process ended
  from outside (Task Manager, security software) cannot log its own end: the last `alive` line dates it to the minute.
  The tray test run logs to its own temporary folder, not your `tray.log`.
* The pipe (`\\.\pipe\Hotspot`) accepts local clients only, and users cannot create server instances.

## Limitations

* Without admin, the driver trace and WPR are unavailable. DPC/ISR load still shows per core (not per driver), and incident timelines are still saved.
  GPU load and CPU clock still work. Still out of reach without admin: per-driver timings, wait chains and stacks, CPU idle-state exits and firmware (SMI) stalls.
* GPU and slow-clock findings are raised only while wakes are late, so a game or video at full GPU does not by itself count as lag.
* Viewing `.etl` captures requires WPA (Windows Performance Toolkit).
