---
name: Hotspot
description: A Windows tray tool that measures lag as it happens and shows the bottleneck, the evidence, and one useful action.
colors:
  panel-black: "#141619"
  graphite-surface: "#1D2025"
  slate-rule: "#30353D"
  frost-text: "#E6E9EF"
  ash-muted: "#A3ACB9"
  warm-amber: "#E6B56C"
  high-usage-yellow: "#F6D66A"
  danger-red: "#F06258"
  tray-good: "#2EA043"
  tray-warn: "#E3A008"
  tray-bad: "#D1242F"
  tray-offline: "#8C8C8C"
typography:
  title:
    fontFamily: "Cascadia Mono, Consolas, monospace"
    fontSize: "16pt"
    fontWeight: 700
    lineHeight: "measured glyph height + 4px, rounded up to 8px"
  recommendation:
    fontFamily: "Cascadia Mono, Consolas, monospace"
    fontSize: "14pt"
    fontWeight: 700
    lineHeight: "measured glyph height + 4px, rounded up to 8px"
  body:
    fontFamily: "Cascadia Mono, Consolas, monospace"
    fontSize: "10pt"
    fontWeight: 400
    lineHeight: "measured glyph height + 4px, rounded up to 8px"
  meta:
    fontFamily: "Cascadia Mono, Consolas, monospace"
    fontSize: "9pt"
    fontWeight: 400
    lineHeight: "measured glyph height + 4px, rounded up to 8px"
  icon:
    fontFamily: "Segoe Fluent Icons, Segoe MDL2 Assets"
    fontSize: "9pt"
    fontWeight: 400
rounded:
  none: "0px"
spacing:
  grid: "8px"
  item-gap: "8px"
  section-gap: "16px"
  action-gap: "24px"
  window-padding: "48px 24px 16px 24px"
components:
  button-action:
    backgroundColor: "{colors.panel-black}"
    textColor: "{colors.frost-text}"
    typography: "{typography.body}"
    rounded: "{rounded.none}"
    padding: "0 8px"
    height: "32px"
  button-action-hover:
    backgroundColor: "{colors.graphite-surface}"
    textColor: "{colors.frost-text}"
  button-action-pressed:
    backgroundColor: "{colors.slate-rule}"
  button-action-disabled:
    textColor: "{colors.ash-muted}"
  button-capture:
    backgroundColor: "{colors.panel-black}"
    textColor: "{colors.warm-amber}"
    rounded: "{rounded.none}"
    height: "32px"
  tab:
    backgroundColor: "{colors.panel-black}"
    textColor: "{colors.ash-muted}"
    typography: "{typography.body}"
    padding: "0"
    height: "32px"
  tab-checked:
    textColor: "{colors.frost-text}"
  command-kill:
    backgroundColor: "{colors.panel-black}"
    textColor: "{colors.ash-muted}"
    typography: "{typography.meta}"
  command-kill-armed:
    textColor: "{colors.danger-red}"
  search-field:
    backgroundColor: "{colors.graphite-surface}"
    textColor: "{colors.frost-text}"
    typography: "{typography.body}"
    rounded: "{rounded.none}"
    height: "40px"
---

# Design System: Hotspot

This file describes the installed Hotspot 1.2.6 interface (build `1.2.6+f66987c`). Values come from the tray source: `DarkUi.cs`, `TerminalButton.cs`, `KillCommand.cs`, `FlyoutForm.cs`, `IncidentPresentation.cs`, `IncidentHistoryView.cs`, `TopCauses.cs`, `TimelineForm.cs`, `TimelineChart.cs`, `ScanIndicator.cs` and `TrayContext.cs`.

Rules are labelled:

- **Reusable**: the visual system. Apply it to other tools.
- **Hotspot-specific**: behaviour that depends on what Hotspot measures. Keep it in Hotspot.

## Overview

**Creative North Star: "The Bench Instrument at the Prompt"**

Hotspot is two things in equal measure: a compact diagnostic instrument, like a meter on a test bench, and a restrained command-line tool. It reads one value, names one cause, and offers one action. Everything else waits in the incident report.

Tone: utilitarian, direct, spartan, terminal. Clarity above all, with extremely precise typography. Layout comes from spacing, accurate spacing and white space, not boxes. A single monospace face carries the hierarchy through size, weight and colour. Lines are measured, never guessed, so text never clips. Colour is rare: Warm amber marks what matters now, and red appears only for destructive intent.

Prioritize signal over noise. Show what is wrong, the evidence, and a useful action. Omit routine background status and redundant explanations.

**Key Characteristics:**

- One monospace family at four sizes; no second typeface.
- Dark, flat surfaces with 1px rules and square corners; no shadows, cards or gradients.
- An 8px grid; 8px between related items, 16px between sections.
- One accent, Warm amber, for headings, the active trace and the primary action.
- Commands written as text (`[ terminate ]`), armed by a first press and run by a second.
- Fixed window sizes: live data never resizes or reflows a window.

## Colors

A near-black instrument panel with cool grey text and a single warm signal colour.

### Primary

- **Warm amber** (`warm-amber`): the only accent. Diagnosis headings, page headings in Top causes, the checked tab's 2px underline, keyboard-focused tab labels, graph traces, bottleneck marks, the relevant lane in an incident report, the selected time, highlighted incident names, the pinned icon, the Capture now text and outline, the Copilot answer heading, and the armed Clear confirmation.

### Secondary

- **High-usage yellow** (`high-usage-yellow`): a live graph reading above 80% that does not reach the red level.
- **Danger red** (`danger-red`): destructive intent and failures only. A terminate command while hovered, focused, armed or failed; a reading that displays as 98% or more; error text in the incident report. Never shown at rest.

### Neutral

- **Panel black** (`panel-black`): window background and the rest state of every button.
- **Graphite surface** (`graphite-surface`): the faint 0-100% band behind each graph, the incident span in reports, button hover fill, the search field, menu selection, and hover shading on cause rows.
- **Slate rule** (`slate-rule`): 1px window edges, button outlines, menu separators, the scroll marker, pressed fill, focus shading on cause rows, the Live playhead, and hovered tab underline.
- **Frost text** (`frost-text`): primary text, evidence, names, and the outline of a keyboard-focused button.
- **Ash muted** (`ash-muted`): labels, metadata, the window title, next steps, `Also:` clues, unchecked tabs, dotted estimates, disabled controls, and the playhead while reviewing.

### Hotspot-specific: tray icon

The tray icon is a "heat target" (a ring and a filled core) drawn at the system small-icon size in a status colour: **tray-good**, **tray-warn**, **tray-bad** or **tray-offline**. These four colours appear only in the icon.

### Named Rules

**The One Signal Rule.** *Reusable.* Warm amber is the only accent. If everything is amber, nothing is: use it for the current answer, the current trace and the primary action.

**The Red Means Destroy Rule.** *Reusable.* Red marks destructive intent, failure, or a reading at the limit. It never decorates and never appears on a control at rest.

**The Display Is Not Detection Rule.** *Hotspot-specific.* The yellow and red graph readings are a display rule only. They do not change how bottlenecks are detected.

## Typography

**Body Font:** Cascadia Mono, falling back to Consolas when Cascadia Mono is not installed.
**Icon Font:** Segoe Fluent Icons, falling back to Segoe MDL2 Assets, drawn at the meta size.

**Character:** One terminal face for everything. Hierarchy comes from size, weight, colour and space, not from mixing families.

### Hierarchy

- **Title** (bold, 16pt): the implicated app or resource in a diagnosis.
- **Bottleneck status** (bold, 14pt): the current system bottleneck and any recommendation in Top causes.
- **Body** (regular, 10pt): evidence, list names, buttons, tabs and search text.
- **Meta** (regular, 9pt): the window title, diagnosis heading, next step, clues, row details, terminate commands, the power action, and icons.

### Line height

Each line is the measured glyph height plus 4px, rounded up to the 8px grid. A label is never shorter than one measured line. Single-line text ends in an ellipsis; wrapped text ends in an ellipsis instead of cut glyphs. Diagnosis evidence wraps to at most two lines.

### Named Rules

**The Measured Line Rule.** *Reusable.* Never hard-code a line height. Measure the font at the current display scale, add 4px, and snap to the grid, so text is never clipped at any DPI.

**The One Face Rule.** *Reusable.* Use one monospace family. Change size, weight or colour before adding a typeface, a box or a divider.

## Layout

**Reusable:**

- Everything sits on an 8px grid, scaled to the display. Related items are 8px apart; sections are 16px apart. When space is tight, a section gap may shrink to 8px, never below.
- Group with white space and type hierarchy, not with cards, panels or dividers.
- Windows have a fixed content padding of 24px left and right, 48px top (the title row) and 16px bottom.
- Hovering the window title text adds ` / <version>` (for example `hotspot / 1.2.8`) in the same style; it is drawn in place, not as a tooltip, and the empty drag area beside the title does not show it.
- Reserve space for the longest supported content. Live updates change text, not window size.
- Fit whole rows only; never show a partly visible row.
- Right-align times, values and commands on the text grid.

**Hotspot-specific:**

- **Live popup.** 480px wide (432px minimum), docked at the tray corner with 8px clearance. Order, top to bottom: diagnosis; status row (Not responding, with its terminate command); `Last incident / <time>`; one recent incident row; a 16px bottleneck lane; the Memory graph (48px); the CPU graph (48px); a 24px gap; the action strip.
- **Incident report.** 816 × 648px, minimum 680 × 656px.
- **Other windows.** Minimum 384 × 256px.

## Elevation & Depth

No shadows, no blur, no gradients. Depth is tonal: Graphite surface sits one step above Panel black, and Slate rule draws 1px edges. Windows are borderless with a 1px Slate rule perimeter. A window stays hidden until fully painted, and the Windows show and hide animations are turned off, so it appears complete in one frame.

**The Flat Panel Rule.** *Reusable.* Surfaces are flat at rest. Graphite surface appears only as a band behind data, as an input field, or as a response to hover.

## Shapes

Square corners everywhere (0px radius). Borders are 1px. Graph marks are the only round shapes: a 2px-radius dot for a one-sample bottleneck and a round-capped line for a sustained one. Terminate commands use 4px corner registration marks instead of a box.

## Components

### Buttons

*Reusable.* A quiet outlined rectangle.

- **Shape:** square, 1px Slate rule outline, at least 32px tall, 8px padding left and right, 8px apart; width rounded up to the 8px grid.
- **States:** rest is Panel black; hover fills Graphite surface and the outline turns Ash muted; pressed while hovered fills Slate rule; keyboard focus draws a Frost text outline; disabled text and outline are Ash muted.
- **Primary (Capture now):** Warm amber text and outline; reads `Saving...` while saving.
- **Icon buttons:** title-bar pin and close are 32px targets, 16px from the right edge and 8px apart, last in tab order. Glyphs match the 9pt title. The pinned icon is Warm amber and its screen-reader name is `Unpin`.

### Commands (`[ terminate ]`)

*Reusable.* A destructive action written as a terminal command, not a button.

- **Rest:** bracketed text in Ash muted, no box, right-aligned on the text grid, with width reserved for its widest word.
- **Hover:** eases in over 140ms with four 4px corner marks, while the word briefly decodes through terminal glyphs. Pressing pulls the marks 2px inward. No fill.
- **Arm, then run:** the first press arms the command at once in Danger red and prints `$ terminate -9 <pid> <name>`. A second press within 5 seconds runs it; Esc cancels; the result shows for 6 seconds. Failure text is Danger red.
- **Motion:** only the return to rest eases. When Windows animation effects are off, every state is drawn immediately.
- **Companion hover:** *Hotspot-specific.* For the top memory user, hovering the app name or the command highlights the name and command in Warm amber; once armed, the command is red.

### Tabs

*Reusable.* Underlined page selectors with no box: Live, History and Top causes.

- Unchecked labels are Ash muted; checked or hovered labels are Frost text.
- The checked tab has a 2px Warm amber underline; hovering shows a Slate rule underline; pressing shows Ash muted.
- Keyboard focus turns the label Warm amber.
- Tabs sit side by side with no added padding or margin; the button's own text padding, rounded to the grid, leaves 16px between labels, and that gap stays clickable.

### Inputs / Fields

*Reusable.* The search field is a Graphite surface strip, 40px tall, with no border, a search icon in a 32px left area and a `Search` placeholder. Ctrl+F focuses it; Down or Enter moves into the list.

### Lists

*Reusable.* Two-line rows with no grid lines or row boxes.

- **Line 1:** name in body text; time right-aligned in a 128px column, 16px from the name.
- **Line 2:** 9pt detail; age right-aligned.
- **Gaps:** 16px between rows, shrinking to 8px when space is tight.
- **Scroll:** a 1px Slate rule marker at least 16px tall replaces the Windows scrollbar.
- **Highlight:** incident names turn Warm amber; cause rows take neutral shading (Graphite surface on hover, Slate rule on focus). Details turn Frost text when highlighted.
- **Keyboard:** arrows, Home, End, Page Up, Page Down and Enter.

### Graphs

*Reusable.* Sparklines as instruments, not charts.

- Grey label, a Graphite surface band for the full 0-100% scale, and a Warm amber trace. The band is the scale, not usage.
- One 1px playhead: Slate rule at the right edge in Live, Ash muted while reviewing a past point. The value sits just right of it, with room for `100%` only.
- Gaps between recorded readings are bridged with grey dotted lines (1px dash, 3px space). Dots never create readings or extend beyond recorded values.
- Readings display in Ash muted; above 80% in High-usage yellow; 98% or more in Danger red; `n/a` when not measured.
- No axis captions, no 0-100% labels, no instructions.

### Menus

*Reusable.* The tray menu uses the same dark palette: Graphite surface for the selected item and Slate rule for borders and separators.

### Hotspot-specific: Tray menu

- **Check for updates** checks GitHub Releases on demand and reports whether Hotspot is up to date, an update is ready, or the check failed. It shares any check already in progress. Manual and background checks leave monitoring running. Downloaded updates install on the next start. Checking for updates requires a copy managed by the updater.

### Hotspot-specific: Live is glanceable

- Lead with the suspected bottleneck and the app or resource involved. Say when the cause is unknown.
- Use at most one short line of evidence, such as `RAM at 92%`. Don't repeat the graphs as a list of readings or add MB totals, free space, or per-process breakdowns to that line.
- When memory pressure is the diagnosis, keep the top memory user close below `Close apps you don't need.` Name the app with the largest private allocation, and show its private pages currently in RAM as a percentage of total physical RAM in parentheses after the name when measured. Keep it as context, not as the diagnosed cause. Show the app name in Frost text; when the two-step terminate command is available, hovering the name or command highlights both in Warm amber. Confirmation stays red.
- For CPU contention, a busy core, or work waiting for CPU, show the busiest process's share of CPU capacity across all logical processors. Don't repeat its name if it is already the diagnosed app.
- Keep one useful next step and at most one supporting clue. Don't hide important states such as an unresponsive app or an offline collector.
- For a power-mode diagnosis, make the next step a direct Best performance action. Change only the active AC or battery setting, confirm the effective mode, and offer Windows Power settings if it was not applied.
- In Live and incident reports, keep the next step and its `Also:` line close together as one group, separate from the evidence.
- Apply the same rules when scrubbing the Live graphs. Use graphs for values and trends. Keep the detailed evidence in saved incident reports.
- Live graphs always show Memory and CPU, regardless of the bottleneck or hovered time. Labels stay grey, including when focused.
- Both Live plots start one grid step after the wider resource label, keeping their time axes aligned. In the lane above both plots, mark a one-sample bottleneck with a small dot and a sustained one with a line. Break the line at a recording gap or a change in cause. Bottleneck marks have no hover tooltip. The playhead starts at the centre of the lane and spans Memory and CPU.
- Lay out Live like a diagnostic meter: the current diagnosis, any Not responding warning and its terminate command, then Last incident and the Memory and CPU graphs. Put the saved incident's exact time after `Last incident /`; do not show the relative age in the incident row (screen readers hear it with the heading). Use the same small text size and line height for the diagnosis heading and recommendation so their line gaps stay even. Put the status row's spare space after Not responding so the warning is clearly separated from Last incident. Show capture progress or errors below Last incident when there is no warning or termination result; opening the incident viewer confirms a successful capture. Reserve one status row even when empty. Use spare space above Last incident for the warning when it fits; a longer diagnosis can move Last incident down within the reserved space without moving the graphs or resizing the popup.
- Put Capture now first and the power-mode control beside it in a fixed bottom control strip with no divider rule. Keep the control visible while Live is open: show Set Best performance when the saved or effective mode needs changing, and show a disabled Best performance on placeholder when that mode is already enabled. Keep the same state while hovering or reviewing a graph. Put Task Manager at the right edge, available even when monitoring is offline. Do not replace another diagnosis's useful next step with the power-mode status.
- Live states read `Disconnected / reconnecting`, `Measurements delayed` (after 10 seconds without data) and `Loading...`. Leaving Live disarms any terminate command.

### Hotspot-specific: Bottleneck evidence

- Rank findings that can delay the measured late thread ahead of unexplained stalls, unconfirmed resource load, and the wake-delay symptom. Within each group, rank severity first, then the reading relative to its warning threshold.
- Ordinary CPU contention can explain a normal-priority thread's delay, not the high-priority test thread's delay. Power mode alone, high RAM or commit use, slow storage, and GPU load do not explain a stalled test thread. Keep an unidentified stall visible when no matching mechanism was measured.
- For storage delay, Hotspot names the process with the busiest I/O and its share of measured process I/O in parentheses, and Live may offer the terminate command for it. Process I/O counts every device, including network, so it is not disk-only and is not proof that the process caused the delay. Hotspot has no tooltips, so never rely on hover text for this caveat.
- For memory pressure, name memory as the resource; the largest private allocation is context only. GPU process readings must match the same adapter and engine as the reported GPU load.
- Keep extra power, core-type, graphics-memory, thread-switching, kernel-memory, pending-write, and Windows-drive-space clues. Their presence does not establish a cause by itself. Retain the worst measured severity even when the displayed finding list is shortened.

### Hotspot-specific: History

- Each row reads `<who>` and `<when>`, then `<what> / <duration>[ / capture]` and its age.
- App and mouse freezes appear as separate incidents, with sub-second durations shown in milliseconds. The app duration measures from the first missed foreground-window probe through the next reply (or the last timeout if the window closes or loses focus); it is not the exact moment the app stopped or resumed. The report shows what the app's main window thread was waiting on when Windows can tell, or `Cause not identified`. Apps running as administrator can't be inspected.
- Mouse incidents require delayed relative input or a brief delivery gap during movement, followed by a catch-up jump. Stopping and resuming normal movement is not a freeze, though a sudden flick after a pause can resemble a catch-up jump. The report distinguishes late input from a burst after a gap; Raw Input cannot identify the driver or device fault, prove that the visible cursor stopped, or detect a freeze that leaves no catch-up evidence.
- Status lines: `No incidents yet`, `No matches`, `Offline / saved incidents available`. Show the status line only when it has text.
- Actions: Files and Clear. Clear arms `Confirm clear` in Warm amber for 5 seconds and states `Keeps WPR traces` (the Windows Performance Recorder files stay on disk).

### Hotspot-specific: Top causes

- Label the recommendation `Current System Bottleneck` and the ranked list `Top Bottleneck`, both in Warm amber, with a section-sized gap between them. Keep cause names in Frost text and use neutral shading for hover and keyboard focus. Show every current bottleneck state in larger, bold display text, with an Ash muted subtitle for its incident count and duration. Count the same distinct saved incidents as the list; until 30, show progress (`n of 30`). After 30, compare the total duration of each recorded cause, and describe a possible upgrade only when the leading cause supports one. A missing log, tied causes, or unsupported findings must not produce an invented hardware recommendation. Clearing history clears the recommendation too.
- Rank causes by total disrupted time, then count, then most recent. Selecting a cause filters History.

### Hotspot-specific: Incident report

- The title row reads `hotspot / <time> / <duration>` in 9pt Ash muted.
- Actions: History, Copy report, Files, and Investigate (Stop while running).
- The chart has ten main lanes (App wake, Critical wake, CPU, CPU clock, GPU, DPC/ISR, Memory, Paging, Core interrupts, Disk). An arrow button below the last label swaps to five more (GPU memory, Kernel RAM, Thread switches, Pending writes, Drive free); the up arrow restores the main set. The arrow is borderless, immediately below the last metric label on the left, with a plain screen-reader name.
- 144px label column; 72px right-aligned value column, then each lane's plotted range (`0-<max>`) in Ash muted, because lanes mix units; each lane at least 24px. The relevant lane is Warm amber; others are Ash muted. Signal definitions and ranges also go to screen readers.
- The incident span is shaded Graphite surface, with a dotted guide at its start. The header shows `Saved peaks` or the selected time in Warm amber.
- The Copilot answer sits under a `copilot / <name>` heading in Warm amber, with a scan indicator: 24 cells of 4 × 10px, 2px apart, swept in Warm amber every 1.6 seconds. The answer types out behind a block cursor that blinks every 530ms. Its note reads `Suggested by Copilot from the saved measurements; verify before acting`.
- Copied reports are headed `Suspected findings, not proof of cause`.

## Do's and Don'ts

### Do:

- **Do** separate groups with 8px and 16px of white space and a change in type size or colour. *(Reusable)*
- **Do** measure every line at the current display scale and snap it to the 8px grid. *(Reusable)*
- **Do** reserve space for the longest state so live text never resizes a window. *(Reusable)*
- **Do** ask for a second press, within a short window, before anything destructive, and let Esc cancel. *(Reusable)*
- **Do** give every control a keyboard path and a plain screen-reader name; describe what a destructive control keeps and removes. *(Reusable)*
- **Do** respect the Windows setting that turns animation effects off. *(Reusable)*
- **Do** call findings suspected, and qualify activity clues next to the claim. *(Hotspot-specific)*

### Don't:

- **Don't** use cards, panels, shadows, gradients or rounded corners to build layout. *(Reusable)*
- **Don't** add a second typeface, a second accent, or red on a control at rest. *(Reusable)*
- **Don't** add axis captions, 0-100% labels or instructions to a graph. *(Reusable)*
- **Don't** clip glyphs or show a partly visible row. *(Reusable)*
- **Don't** add tooltips, including the tray icon's hover text; anything worth reading belongs on screen or in a report. *(Reusable)*
- **Don't** present usage or I/O activity as proof that an app caused a delay; name it as a clue and say so next to the name. *(Hotspot-specific)*
- **Don't** invent a hardware upgrade from tied, missing or unsupported findings. *(Hotspot-specific)*
