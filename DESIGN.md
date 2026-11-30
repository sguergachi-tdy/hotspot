# Hotspot design

Prioritize signal over noise. Show what is wrong, the evidence, and a useful action. Omit routine background status and redundant explanations.

## Live is glanceable

- Lead with the suspected bottleneck and the app or resource involved. Say when the cause is unknown.
- Use at most one short line of evidence, such as `RAM at 92%`. Don't repeat the graphs as a list of readings or add MB totals, free space, or per-process breakdowns to that line.
- Keep one useful next step and at most one supporting clue. Don't hide important states such as an unresponsive app or an offline collector.
- For a power-mode diagnosis, make the next step a direct Best performance action. Change only the active AC or battery setting, confirm the effective mode, and offer Windows Power settings if it was not applied.
- In Live and incident reports, keep the next step and its `Also:` line close together as one group, separate from the evidence.
- Apply the same rules when scrubbing the Live graphs. Use graphs for values and trends. Keep the detailed evidence in saved incident reports.
- Live graphs always show Memory and CPU, regardless of the bottleneck or hovered time. A faint band behind each trace shows its full 0-100% scale; the band does not represent usage. Labels stay grey, including when focused. Values that display as 98% or higher turn red; otherwise, readings above 80% turn yellow. This display rule does not change bottleneck detection.
- Use grey dotted lines to estimate across gaps bounded by recorded readings on each Live graph. Dots do not create readings or extend beyond the recorded values.
- Avoid redundant labels. Percentage graphs need only a resource name and current value, not a 0-100% range or an instructional caption. Both Live plots start one grid step after the wider resource label, keeping their time axes aligned. In the lane above both plots, mark a one-sample bottleneck with a small dot and a sustained one with a line. Break the line at a recording gap or a change in cause. Bottleneck marks have no hover tooltip. One continuous playhead starts at the centre of the lane and spans Memory and CPU. It sits at the right edge in subtle grey in Live and brightens when reviewing a recorded point. The value sits just right of the playhead, with only room for "100%".
- Lay out Live like a diagnostic meter: show the current diagnosis, any Not responding warning and its Kill action, then Last incident and the Memory/CPU graphs. Show capture progress or errors below Last incident when there is no warning or Kill result; opening the incident viewer confirms a successful capture. Reserve one status row even when empty. Use spare space above Last incident for the warning when it fits; a longer diagnosis can move Last incident down within the reserved space without moving the graphs or resizing the popup. Keep the 16 px bottleneck lane above Memory and 24 px above the buttons.
- Put Capture now first and the power-mode action beside it in a fixed bottom control strip with no divider rule. Neither button moves when the power action is hidden. Hide the power action and its recommendation if Best performance is already saved for the active source, including while reviewing an incident. Do not add a background power-mode status sentence or replace another diagnosis's useful next step with one.
- Size title-bar pin and close glyphs to match the app title text while preserving their existing click-target size.
- In the incident viewer, replace the main measurements with only the five additional measurements when the user presses the down arrow. Pressing the up arrow restores the main set. Keep the arrow borderless, immediately below the last metric label on the left, and give it a plain screen-reader name.
