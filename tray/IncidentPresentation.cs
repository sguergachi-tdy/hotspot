namespace Hotspot.Tray;

/// <summary>Short answers grounded in collector findings, never inferred from top usage alone.</summary>
internal static class IncidentPresentation
{
    private const long MsPerSecond = 1000;
    /// <summary>Preserves the analyzer's ranked cause, preferring a resource finding over a symptom.</summary>
    public static FindingRow? Cause(ServiceMessage message) =>
        message.Findings.FirstOrDefault(f => f.Category is not ("latency" or "stall")) ?? message.Findings.FirstOrDefault();

    /// <summary>Names the implicated process or driver; an unexplained stall never acquires a guessed culprit.</summary>
    public static string Who(ServiceMessage message) => Cause(message) is { } finding
        ? finding.Culprit == "unknown" ? "Unknown cause" : finding.Culprit == "system"
            ? finding.BlamesProcess ? "Process not identified" : "Cause not identified" : finding.Culprit
        : message.Stall ? "Unknown cause" : "No bottleneck detected";

    /// <summary>Names the mechanism, not the top process's activity.</summary>
    public static string What(ServiceMessage message) => Cause(message)?.Category switch
    {
        "cpu" => "CPU contention", "memory" => "Memory pressure", "disk" => "Storage delay",
        "driver" => "Driver stall", "interrupts" => "Interrupt pressure",
        "latency" => "Wake delay", "stall" => "Unidentified stall", _ => message.Stall ? "Unidentified stall" : "No measured issue"
    };

    /// <summary>Shows the actual measured evidence; the qualification stays short and adjacent to the claim.</summary>
    public static string Evidence(ServiceMessage message) => Cause(message)?.Detail
        ?? (message.Stall ? "Lag measured; cause unidentified." : "No measured pressure.");

    /// <summary>Offers a reversible next step, never a suggestion to terminate system or driver processes.</summary>
    public static string NextStep(ServiceMessage message) => Cause(message)?.Category switch
    {
        "cpu" => "Check its workload or priority.",
        "memory" => "Reduce memory use; check paging.",
        "disk" => "Pause heavy I/O; check the drive.",
        "driver" or "interrupts" => "Check the driver or connected device.",
        "stall" or "latency" => "Check drivers, GPU, and power settings.",
        _ => ""
    };

    /// <summary>Includes the date for older incidents, seconds for same-day diagnosis.</summary>
    public static string When(long unixMs)
    {
        DateTime time = DateTimeOffset.FromUnixTimeMilliseconds(unixMs).LocalDateTime;
        return time.ToString(time.Date == DateTime.Today ? "HH:mm:ss" : "MMM d HH:mm");
    }

    /// <summary>Formats the inclusive one-second incident window.</summary>
    public static string Duration(ServiceMessage incident) => Span(DurationMs(incident));

    /// <summary>The incident's inclusive length in milliseconds; a one-sample incident lasted one second.</summary>
    public static long DurationMs(ServiceMessage incident) => Math.Max(0, incident.End - incident.Start) + MsPerSecond;

    /// <summary>Formats a length as m:ss, adding hours only when needed, so totals beyond an hour stay correct.</summary>
    public static string Span(long ms)
    {
        TimeSpan span = TimeSpan.FromMilliseconds(Math.Max(0, ms));
        return span.TotalHours >= 1 ? $"{(int)span.TotalHours}:{span:mm\\:ss}" : span.ToString(@"m\:ss");
    }

    /// <summary>How long ago <paramref name="unixMs"/> was, in the largest whole unit: "just now", "5 min ago", "3 hrs ago", "2 days ago".</summary>
    public static string Age(long unixMs, long nowUnixMs)
    {
        TimeSpan age = TimeSpan.FromMilliseconds(Math.Max(0, nowUnixMs - unixMs));
        return age.TotalMinutes < 1 ? "just now"
            : age.TotalHours < 1 ? $"{(int)age.TotalMinutes} min ago"
            : age.TotalDays < 1 ? $"{(int)age.TotalHours} {((int)age.TotalHours == 1 ? "hr" : "hrs")} ago"
            : $"{(int)age.TotalDays} {((int)age.TotalDays == 1 ? "day" : "days")} ago";
    }

    /// <summary>How long ago <paramref name="unixMs"/> was, to the second: "42s ago", "5m 07s ago", "3h 04m 12s ago", "2d 03h 04m 12s ago". Lower units are zero-padded so the text keeps its width as it ticks.</summary>
    public static string ExactAge(long unixMs, long nowUnixMs)
    {
        TimeSpan age = TimeSpan.FromMilliseconds(Math.Max(0, nowUnixMs - unixMs));
        string text = age.TotalMinutes < 1 ? $"{age.Seconds}s"
            : age.TotalHours < 1 ? $"{age.Minutes}m {age.Seconds:00}s"
            : age.TotalDays < 1 ? $"{age.Hours}h {age.Minutes:00}m {age.Seconds:00}s"
            : $"{(int)age.TotalDays}d {age.Hours:00}h {age.Minutes:00}m {age.Seconds:00}s";
        return $"{text} ago";
    }

    /// <summary>Uses the highest-priority finding to choose the one relevant resource graph.</summary>
    public static SignalMetric Resource(ServiceMessage message) => Cause(message)?.Category switch
    {
        "cpu" => SignalMetric.Cpu,
        "memory" => Cause(message)!.Detail.Contains("fault", StringComparison.OrdinalIgnoreCase)
            ? SignalMetric.Paging : Cause(message)!.Detail.StartsWith("commit", StringComparison.OrdinalIgnoreCase) ? SignalMetric.Commit : SignalMetric.Memory,
        "disk" => SignalMetric.Disk,
        "driver" or "interrupts" => SignalMetric.CoreInterrupts,
        _ => SignalMetric.Cpu
    };
}

/// <summary>A labeled signal with a stable minimum scale; unavailable values are NaN, never zero.</summary>
internal sealed record SignalMetric(string Label, Func<ServiceMessage, double> Value, double Floor, Func<double, string> Format)
{
    public static readonly SignalMetric AppWake = new("App wake", s => s.NormalLateMs, 50, v => $"{v:0}ms");
    public static readonly SignalMetric CriticalWake = new("Critical wake", s => s.RtLateMs, 10, v => $"{v:0.0}ms");
    public static readonly SignalMetric Cpu = new("CPU", s => s.Cpu, 100, v => $"{v:0}%");
    public static readonly SignalMetric DpcIsr = new("DPC + ISR", s => s.Dpc + s.Isr, 25, v => $"{v:0.0}%");
    public static readonly SignalMetric Memory = new("Memory", s => s.MemoryLoad, 100, v => $"{v:0}%");
    public static readonly SignalMetric Commit = new("Commit", s => s.Commit, 100, v => $"{v:0}%");
    public static readonly SignalMetric Paging = new("Paging", s => s.HardFaults, 1000, v => $"{v:0}/s");
    public static readonly SignalMetric CoreInterrupts = new("Core interrupts", s => s.MaxCoreInterrupt, 25, v => $"{v:0.0}%");
    public static readonly SignalMetric Disk = new("Disk", s => s.DiskLatencyMs < 0 ? double.NaN : s.DiskLatencyMs, 50, v => $"{v:0}ms");
}

/// <summary>One diagnosis: mechanism, implicated actor, measured evidence, and a short reversible next step.
/// Live, a suspect attributed to one specific process also gets a terminal-style kill command that must be confirmed.</summary>
internal sealed class DiagnosisView : UserControl
{
    /// <summary>Evidence wraps to at most this many lines; longer text ends in an ellipsis.</summary>
    private const int MaxEvidenceLines = 2;
    /// <summary>How long an armed kill waits for its confirming activation.</summary>
    private const int ConfirmMs = 5000;
    /// <summary>How long a kill's result stays on the next-step line.</summary>
    private const int OutputMs = 6000;
    private const string KillText = "kill", ConfirmText = "confirm";
    private readonly Label _what = new DarkLabel();
    private readonly Label _who = new DarkLabel { AutoEllipsis = true };
    private readonly Label _evidence = new DarkLabel { AutoEllipsis = true };
    private readonly Label _next = new DarkLabel { AutoEllipsis = true };
    private readonly TerminalButton _kill = new() { Text = KillText, WidestText = ConfirmText, Visible = false };
    private readonly System.Windows.Forms.Timer _confirmTimer = new() { Interval = ConfirmMs };
    private readonly System.Windows.Forms.Timer _outputTimer = new() { Interval = OutputMs };
    private readonly Font _nameFont = DarkUi.Mono(DarkUi.TitlePt, FontStyle.Bold);
    private readonly Font _meta = DarkUi.Mono(DarkUi.MetaPt);
    private readonly ToolTip _tip = new() { InitialDelay = 0, ReshowDelay = 0, UseAnimation = false, UseFading = false };
    private ServiceMessage? _message;
    private string? _state;
    /// <summary>The live suspect that may be killed, or null when there is none or this view shows history.</summary>
    private FindingRow? _target;
    /// <summary>The suspect a first activation armed; only this exact instance can be killed by the confirming one.</summary>
    private FindingRow? _armed;
    /// <summary>The suspect being killed right now, while the attempt runs off the UI thread.</summary>
    private FindingRow? _killing;
    private KillResult? _output;

    /// <summary>Builds a compact, accessible text hierarchy without paragraphs or raw telemetry tables.</summary>
    public DiagnosisView()
    {
        AutoScaleMode = AutoScaleMode.Inherit;
        Padding = new Padding(0, 0, 0, DarkUi.SectionGap);
        BackColor = DarkUi.Background;
        ForeColor = DarkUi.Text;
        _who.Font = _nameFont;
        _what.Font = _meta;
        _next.Font = _meta;
        _kill.Font = _meta;
        _what.ForeColor = DarkUi.Accent;
        _evidence.ForeColor = DarkUi.Text;
        _next.ForeColor = DarkUi.Muted;
        // Killing cannot be undone, so the first activation only arms it and prints the exact command; a second one within the window runs it.
        _kill.Click += (_, _) => { if (_armed is null) Arm(); else Confirm(); };
        _kill.KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape && _armed is not null) { Disarm(); e.Handled = true; } };
        _confirmTimer.Tick += (_, _) => Disarm();
        _outputTimer.Tick += (_, _) => { _outputTimer.Stop(); _output = null; Render(); };
        VisibleChanged += (_, _) => { if (!Visible) Disarm(); };
        Controls.Add(_kill);
        Controls.Add(_next);
        Controls.Add(_evidence);
        Controls.Add(_who);
        Controls.Add(_what);
    }

    /// <summary>Updates one ranked diagnosis; full evidence remains available on hover and in copied reports.
    /// Only a <paramref name="live"/> diagnosis offers to kill its suspect, and a changed suspect disarms a pending kill.</summary>
    public void ShowDiagnosis(ServiceMessage? message, string? state = null, bool live = false)
    {
        _message = message;
        _state = state;
        FindingRow? cause = live && message is not null ? IncidentPresentation.Cause(message) : null;
        _target = ProcessKiller.CanTarget(cause) ? cause : null;
        if (_armed is not null && !SameInstance(_armed, _target)) Disarm();
        else Render();
    }

    /// <summary>Whether two findings blame the same process instance.</summary>
    private static bool SameInstance(FindingRow a, FindingRow? b) => b is not null && a.Pid == b.Pid && a.Created == b.Created;

    /// <summary>The shell command a confirmed kill runs, printed as the prompt.</summary>
    private static string Command(FindingRow target) => $"$ kill -9 {target.Pid} {target.Culprit}";

    /// <summary>Arms the kill and prints its exact command where the next step was, directly under the suspect's evidence.</summary>
    private void Arm()
    {
        if (_target is null) return;
        _armed = _target;
        _output = null;
        _outputTimer.Stop();
        _confirmTimer.Start();
        Render();
    }

    /// <summary>Returns the command to rest without acting.</summary>
    private void Disarm()
    {
        _confirmTimer.Stop();
        _armed = null;
        Render();
    }

    /// <summary>Kills the armed instance off the UI thread, then prints the result like a shell would.</summary>
    private async void Confirm()
    {
        FindingRow? target = _armed;
        _confirmTimer.Stop();
        _armed = null;
        if (target is null) return;
        _killing = target;
        Render();
        KillResult result = await Task.Run(() => ProcessKiller.Kill(target));
        if (IsDisposed) return;
        _killing = null;
        _output = result;
        _outputTimer.Stop();
        _outputTimer.Start();
        Render();
    }

    /// <summary>Fills the lines from the current diagnosis and kill state.</summary>
    private void Render()
    {
        ServiceMessage? message = _message;
        bool suspected = message is not null && IncidentPresentation.Cause(message)?.Category is "cpu" or "memory" or "disk" or "driver" or "interrupts";
        _what.ForeColor = message is not null && (message.Findings.Count > 0 || message.Stall) ? DarkUi.Accent : DarkUi.Muted;
        _what.Text = _state ?? (message is null ? "Connecting..." : message.Findings.Count == 0 && !message.Stall ? ""
            : $"{IncidentPresentation.What(message)}{(suspected ? " / suspected" : "")}");
        _who.Text = message is null ? "Waiting for data" : IncidentPresentation.Who(message);
        _evidence.Text = message is null ? "" : IncidentPresentation.Evidence(message);
        FindingRow? prompt = _armed ?? _killing;
        _next.Text = prompt is not null ? Command(prompt) : _output?.Message ?? (message is null ? "" : IncidentPresentation.NextStep(message));
        _next.ForeColor = prompt is not null || _output is { Killed: true } ? DarkUi.Text : _output is not null ? DarkUi.Danger : DarkUi.Muted;
        bool offer = _target is not null || _killing is not null;
        if (_kill.Visible != offer) _kill.Visible = offer;
        _kill.Enabled = _killing is null;
        _kill.Armed = _armed is not null;
        _kill.Text = _armed is not null ? ConfirmText : KillText;
        if (_target is not null)
        {
            _kill.AccessibleName = _armed is not null ? $"Confirm kill {_target.Culprit} PID {_target.Pid}" : $"Kill {_target.Culprit} PID {_target.Pid}";
            _kill.AccessibleDescription = _target.Detail.Trim();
            _tip.SetToolTip(_kill, _armed is not null ? "Activate again to end it; Esc cancels" : $"End {_target.Culprit} (PID {_target.Pid}); asks first");
        }
        _tip.SetToolTip(_who, _who.Text);
        _tip.SetToolTip(_evidence, _evidence.Text);
        AccessibleDescription = $"{_what.Text}. {_who.Text}. {_evidence.Text}. {_next.Text}";
        Arrange();
    }

    /// <summary>Stacks the non-empty lines top-down at measured line heights inside a block that always reserves every line,
    /// with evidence wrapped to two, so a changing diagnosis never resizes the block or moves anything below it.
    /// The kill command shares the suspect's line at its right edge. Placement is explicit rather than docked:
    /// toggling visibility inside a dock pass leaves stale offsets that clip the last line.</summary>
    private void Arrange()
    {
        int metaLine = DarkUi.LineHeight(_meta, DeviceDpi);
        int reserved = Padding.Vertical + 2 * metaLine + DarkUi.LineHeight(_nameFont, DeviceDpi) + MaxEvidenceLines * DarkUi.LineHeight(_evidence.Font, DeviceDpi);
        if (Height != reserved) Height = reserved;
        int width = ClientSize.Width, y = Padding.Top;
        foreach (Label label in (Label[])[_what, _who, _evidence, _next])
        {
            bool shown = label.Text.Length > 0;
            if (label.Visible != shown) label.Visible = shown;
            if (!shown) continue;
            bool wraps = label == _evidence && width > 0 && TextRenderer.MeasureText(label.Text, label.Font, Size.Empty,
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width > width;
            int height = (wraps ? MaxEvidenceLines : 1) * DarkUi.LineHeight(label.Font, DeviceDpi);
            int labelWidth = width;
            if (label == _who && _kill.Visible)
            {
                _kill.FitTo(height);
                _kill.Location = new Point(width - _kill.Width, y);
                labelWidth = Math.Max(0, _kill.Left - DarkUi.Scale(DarkUi.ItemGap, DeviceDpi));
            }
            label.SetBounds(0, y, labelWidth, height);
            y += height;
        }
    }

    /// <summary>Rewraps evidence and restacks the lines whenever the view's width changes.</summary>
    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        Arrange();
    }

    /// <summary>Releases the owned type, timers, and tooltip resources.</summary>
    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing) { _tip.Dispose(); _confirmTimer.Dispose(); _outputTimer.Dispose(); _nameFont.Dispose(); _meta.Dispose(); }
    }
}