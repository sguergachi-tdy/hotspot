# Hotspot design

Prioritize signal over noise. Show what is wrong, the evidence, and a useful action. Omit routine background status and redundant explanations.

## Tray menu

- **Check for updates** checks GitHub Releases on demand and reports whether Hotspot is up to date, an update is ready, or the check failed. It shares any check already in progress. Manual and background checks leave monitoring running. Downloaded updates install on the next start. Checking for updates requires a copy managed by the updater.

## Bottleneck evidence

- Rank findings that can delay the measured late thread ahead of unexplained stalls, unconfirmed resource load, and the wake-delay symptom. Within each group, rank severity first, then the reading relative to its warning threshold.
- Ordinary CPU contention can explain a normal-priority thread's delay, not the high-priority test thread's delay. Power mode alone, high RAM or commit use, slow storage, and GPU load do not explain a stalled test thread. Keep an unidentified stall visible when no matching mechanism was measured.
- Name system memory and storage as resources, not a guessed app. The largest allocation and busiest process I/O are supporting context; process I/O includes network and other devices. GPU process readings must match the same adapter and engine as the reported GPU load.
- Keep extra power, core-type, graphics-memory, thread-switching, kernel-memory, pending-write, and Windows-drive-space clues. Their presence does not establish a cause by itself. Retain the worst measured severity even when the displayed finding list is shortened.

## Live is glanceable

- Lead with the suspected bottleneck and the app or resource involved. Say when the cause is unknown.
- Use at most one short line of evidence, such as `RAM at 92%`. Don't repeat the graphs as a list of readings or add MB totals, free space, or per-process breakdowns to that line.
- When memory pressure is the diagnosis, keep the top memory user close below `Close apps you don't need.` Name the app with the largest private allocation, and show its private pages currently in RAM as a percentage of total physical RAM in parentheses after the name when measured. Keep it as context, not as the diagnosed cause. Show the app name in white; when the two-step Kill action is available, hovering the name or button highlights both in orange. Confirmation stays red.
- For CPU contention, a busy core, or work waiting for CPU, show the busiest process's share of CPU capacity across all logical processors. Don't repeat its name if it is already the diagnosed app.
- Keep one useful next step and at most one supporting clue. Don't hide important states such as an unresponsive app or an offline collector.
- For a power-mode diagnosis, make the next step a direct Best performance action. Change only the active AC or battery setting, confirm the effective mode, and offer Windows Power settings if it was not applied.
- In Live and incident reports, keep the next step and its `Also:` line close together as one group, separate from the evidence.
- Apply the same rules when scrubbing the Live graphs. Use graphs for values and trends. Keep the detailed evidence in saved incident reports.
- Live graphs always show Memory and CPU, regardless of the bottleneck or hovered time. A faint band behind each trace shows its full 0-100% scale; the band does not represent usage. Labels stay grey, including when focused. Values that display as 98% or higher turn red; otherwise, readings above 80% turn yellow. This display rule does not change bottleneck detection.
- Use grey dotted lines to estimate across gaps bounded by recorded readings on each Live graph. Dots do not create readings or extend beyond the recorded values.
- Avoid redundant labels. Percentage graphs need only a resource name and current value, not a 0-100% range or an instructional caption. Both Live plots start one grid step after the wider resource label, keeping their time axes aligned. In the lane above both plots, mark a one-sample bottleneck with a small dot and a sustained one with a line. Break the line at a recording gap or a change in cause. Bottleneck marks have no hover tooltip. One continuous playhead starts at the centre of the lane and spans Memory and CPU. It sits at the right edge in subtle grey in Live and brightens when reviewing a recorded point. The value sits just right of the playhead, with only room for "100%".
- Lay out Live like a diagnostic meter: show the current diagnosis, any Not responding warning and its Kill action, then Last incident and the Memory/CPU graphs. Put the saved incident's exact time after `Last incident /`; show the relative age on hover over that heading, not in the incident row. Use the same small text size and line height for the diagnosis and recommendation so their line gaps stay even. Put the status row's spare space after Not responding so the warning is clearly separated from Last incident. Show capture progress or errors below Last incident when there is no warning or Kill result; opening the incident viewer confirms a successful capture. Reserve one status row even when empty. Use spare space above Last incident for the warning when it fits; a longer diagnosis can move Last incident down within the reserved space without moving the graphs or resizing the popup. Keep the 16 px bottleneck lane above Memory and 24 px above the buttons.
- Put Capture now first and the power-mode action beside it in a fixed bottom control strip with no divider rule. Put Task Manager at the right edge, available even when monitoring is offline. Keep Capture now and Task Manager in place when the power action is hidden. Hide the power action and its recommendation if Best performance is already saved for the active source, including while reviewing an incident. Do not add a background power-mode status sentence or replace another diagnosis's useful next step with one.
- Size title-bar pin and close glyphs to match the app title text while preserving their existing click-target size.
- In the incident viewer, replace the main measurements with only the five additional measurements when the user presses the down arrow. Pressing the up arrow restores the main set. Keep the arrow borderless, immediately below the last metric label on the left, and give it a plain screen-reader name.

## Top causes

- Label the recommendation `Current System Bottleneck` and the ranked list `Top Bottleneck`, both in yellow, with a section-sized gap between them. Keep cause names white and use neutral shading for hover and keyboard focus. Use larger, bold text for a supported suggestion and a muted grey subtitle for its incident count and duration. Count the same distinct saved incidents as the list; until 30, show progress. After 30, compare the total duration of each recorded cause, and describe a possible upgrade only when the leading cause supports one. A missing log, tied causes, or unsupported findings must not produce an invented hardware recommendation. Clearing history clears the recommendation too.

## History

- App and mouse freezes appear as separate incidents, with sub-second durations shown in milliseconds. The app duration measures from the first missed foreground-window probe through the next reply (or the last timeout if the window closes or loses focus); it is not the exact moment the app stopped or resumed. The report shows what the app's main window thread was waiting on when Windows can tell, or `Cause not identified`. Apps running as administrator can't be inspected.
- Mouse incidents require delayed relative input or a brief delivery gap during movement, followed by a catch-up jump. Stopping and resuming normal movement is not a freeze, though a sudden flick after a pause can resemble a catch-up jump. The report distinguishes late input from a burst after a gap; Raw Input cannot identify the driver or device fault, prove that the visible cursor stopped, or detect a freeze that leaves no catch-up evidence.
