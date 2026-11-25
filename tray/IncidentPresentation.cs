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
        "gpu" => "GPU load", "power" => "Slow CPU clock",
        "cpu-limit" => "CPU restricted", "cpu-core" => "Busy CPU core", "cpu-queue" => "CPU work waiting", "paging" => "Paging pressure",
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
        "gpu" => "Check the GPU-heavy app or display driver.",
        "power" => "Use a faster power mode; check cooling.",
        "cpu-limit" => "Check power policy and cooling; heat is unconfirmed.",
        "cpu-core" or "cpu-queue" => "Check busy threads and background work.",
        "paging" => "Reduce memory use; check storage activity.",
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
        "gpu" => SignalMetric.Gpu,
        "power" => SignalMetric.CpuClock,
        "cpu-limit" => SignalMetric.CpuLimit,
        "cpu-core" => SignalMetric.CoreCpu,
        "cpu-queue" => SignalMetric.CpuQueue,
        "paging" => SignalMetric.PageTraffic,
        "driver" or "interrupts" => SignalMetric.CoreInterrupts,
        _ => SignalMetric.Cpu
    };
}

/// <summary>A labeled signal with a stable minimum scale; unavailable values are NaN, never zero.</summary>
internal sealed record SignalMetric(string Label, Func<ServiceMessage, double> Value, double Floor, Func<double, string> Format, string Help, bool LowerIsWorse = false)
{
    /// <summary>The worst finite saved value; a reduced performance guarantee is worse, not a higher one.</summary>
    public double Worst(IEnumerable<ServiceMessage> samples)
    {
        IEnumerable<double> values = samples.Select(Value).Where(double.IsFinite).DefaultIfEmpty(double.NaN);
        return LowerIsWorse ? values.Min() : values.Max();
    }

    public static readonly SignalMetric AppWake = new("App wake", s => s.NormalLateMs, 50, v => $"{v:0}ms",
        "How late a normal-priority timer woke up. High means apps may feel laggy; low means little wake delay was measured.");
    public static readonly SignalMetric CriticalWake = new("Critical wake", s => s.RtLateMs, 10, v => $"{v:0.0}ms",
        "How late a high-priority timer woke up. High may point to drivers or power management; low means little critical wake delay was measured.");
    public static readonly SignalMetric Cpu = new("CPU", s => s.Cpu, 100, v => $"{v:0}%",
        "CPU use across all cores. High use may make apps wait; low overall use can still hide a busy core.");
    public static readonly SignalMetric CpuClock = new("CPU clock", s => s.CpuPerformance < 0 ? double.NaN : s.CpuPerformance, 100, v => $"{v:0}%",
        "Average CPU speed compared with its base speed. Low speed may slow work; high speed makes a slow clock less likely, but neither proves why.");
    public static readonly SignalMetric CpuLimit = new("CPU limit", s => s.CpuPerformanceLimit < 0 ? double.NaN : s.CpuPerformanceLimit, 100, v => $"{v:0}%",
        "Windows-reported guaranteed CPU performance compared with base speed. A low guarantee may limit performance; a high one makes this less likely, not certain.", LowerIsWorse: true);
    public static readonly SignalMetric CoreCpu = new("Busy CPU core", s => s.MaxCoreCpu < 0 ? double.NaN : s.MaxCoreCpu, 100, v => $"{v:0}%",
        "Usage of the busiest CPU core (logical core). High use may cause lag even if total CPU use is low; low use makes a busy core less likely.");
    public static readonly SignalMetric CpuQueue = new("CPU queue", s => s.ProcessorQueue < 0 ? double.NaN : s.ProcessorQueue, 1, v => $"{v:0}",
        "Threads ready to run but waiting for a CPU core, measured at one instant. A consistently high queue may cause delays; a low queue suggests less waiting.");
    public static readonly SignalMetric PageTraffic = new("Page traffic",
        s => s.PagesInput < 0 || s.PagesOutput < 0 ? double.NaN : s.PagesInput + s.PagesOutput, 1000, v => $"{v:0}/s",
        "Memory pages read from or written to disk per second, including mapped files. High traffic with low available memory may slow apps; low traffic makes paging pressure less likely.");
    public static readonly SignalMetric Gpu = new("GPU", s => s.Gpu < 0 ? double.NaN : s.Gpu, 100, v => $"{v:0}%",
        "Use of the busiest part of the graphics processor (GPU). High use may delay graphics; low use makes GPU load less likely to be the bottleneck.");
    public static readonly SignalMetric DpcIsr = new("DPC + ISR", s => s.Dpc + s.Isr, 25, v => $"{v:0.0}%",
        "CPU time spent handling device interrupts and deferred driver work. High use may delay apps; a low average can hide a busy core.");
    public static readonly SignalMetric Memory = new("Memory", s => s.MemoryLoad, 100, v => $"{v:0}%",
        "The percentage of physical RAM in use. High use can cause disk waits when memory is tight; low use makes RAM pressure less likely.");
    public static readonly SignalMetric Commit = new("Commit", s => s.Commit, 100, v => $"{v:0}%",
        "Memory backed by RAM or the page file, as a percentage of the limit. High use may prevent apps from allocating memory; low use makes this less likely.");
    public static readonly SignalMetric Paging = new("Paging", s => s.HardFaults < 0 ? double.NaN : s.HardFaults, 1000, v => $"{v:0}/s",
        "Hard page faults per second: memory data needed from disk. High rates may delay apps; low rates make this less likely.");
    public static readonly SignalMetric CoreInterrupts = new("Core interrupts", s => s.MaxCoreInterrupt, 25, v => $"{v:0.0}%",
        "CPU time spent on interrupts and deferred driver work on the busiest logical core. High use may delay work on that core; low use makes this less likely.");
    public static readonly SignalMetric Disk = new("Disk", s => s.DiskLatencyMs < 0 ? double.NaN : s.DiskLatencyMs, 50, v => $"{v:0}ms",
        "The slowest drive's average time to finish a disk operation. High latency may slow apps waiting for storage; low latency makes disk waits less likely.");
}

/// <summary>One diagnosis: mechanism, implicated actor, measured evidence, and a short reversible next step.
/// Live, a suspect attributed to one specific process also gets a terminal-style kill command that must be confirmed.</summary>
internal sealed class DiagnosisView : UserControl
{
    /// <summary>Evidence wraps to at most this many lines; longer text ends in an ellipsis.</summary>
    private const int MaxEvidenceLines = 2;
    private readonly Label _what = new DarkLabel();
    private readonly Label _who = new DarkLabel { AutoEllipsis = true };
    private readonly Label _evidence = new DarkLabel { AutoEllipsis = true };
    private readonly Label _next = new DarkLabel { AutoEllipsis = true };
    private readonly KillCommand _kill = new();
    private readonly Font _nameFont = DarkUi.Mono(DarkUi.TitlePt, FontStyle.Bold);
    private readonly Font _meta = DarkUi.Mono(DarkUi.MetaPt);
    private readonly ToolTip _tip = new() { InitialDelay = 0, ReshowDelay = 0, UseAnimation = false, UseFading = false };
    private ServiceMessage? _message;
    private string? _state;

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
        _kill.Button.Font = _meta;
        _what.ForeColor = DarkUi.Accent;
        _evidence.ForeColor = DarkUi.Text;
        _next.ForeColor = DarkUi.Muted;
        _kill.Changed += Render;
        VisibleChanged += (_, _) => { if (!Visible) _kill.Disarm(); };
        Controls.Add(_kill.Button);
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
        // SetTarget re-renders through Changed.
        _kill.SetTarget(live && message is not null ? IncidentPresentation.Cause(message) : null);
    }

    /// <summary>Fills the lines from the current diagnosis and kill state.</summary>
    private void Render()
    {
        ServiceMessage? message = _message;
        bool suspected = message is not null && IncidentPresentation.Cause(message)?.Category is "cpu" or "memory" or "disk" or "gpu" or "power" or "driver" or "interrupts"
            or "cpu-limit" or "cpu-core" or "cpu-queue" or "paging";
        _what.ForeColor = message is not null && (message.Findings.Count > 0 || message.Stall) ? DarkUi.Accent : DarkUi.Muted;
        _what.Text = _state ?? (message is null ? "Connecting..." : message.Findings.Count == 0 && !message.Stall ? ""
            : $"{IncidentPresentation.What(message)}{(suspected ? " / suspected" : "")}");
        _who.Text = message is null ? "Waiting for data" : IncidentPresentation.Who(message);
        _evidence.Text = message is null ? "" : IncidentPresentation.Evidence(message);
        _next.Text = _kill.Line ?? (message is null ? "" : IncidentPresentation.NextStep(message));
        _next.ForeColor = _kill.Line is not null ? _kill.LineColor : DarkUi.Muted;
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
            if (label == _who && _kill.Button.Visible)
            {
                _kill.Button.FitTo(height);
                _kill.Button.Location = new Point(width - _kill.Button.Width, y);
                labelWidth = Math.Max(0, _kill.Button.Left - DarkUi.Scale(DarkUi.ItemGap, DeviceDpi));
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
        if (disposing) { _tip.Dispose(); _kill.Dispose(); _nameFont.Dispose(); _meta.Dispose(); }
    }
}