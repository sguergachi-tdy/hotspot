using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Hotspot.Tray;

/// <summary>Short answers grounded in collector findings, never inferred from top usage alone.</summary>
internal static class IncidentPresentation
{
    private const long MsPerSecond = 1000;
    private const long BytesPerMb = 1024 * 1024;
    /// <summary>Preserves the analyzer's ranked cause, preferring a resource finding over the wake-delay symptom; an unexplained stall outranks unconfirmed load.</summary>
    public static FindingRow? Cause(ServiceMessage message) =>
        message.Findings.FirstOrDefault(f => f.Category != "latency") ?? message.Findings.FirstOrDefault();

    /// <summary>Turns the largest private-memory process into a guarded kill target, not a diagnosed cause.</summary>
    public static FindingRow? TopMemoryTarget(ServiceMessage message) =>
        message.TopMemory.FirstOrDefault() is { } process
            ? new FindingRow
            {
                Category = "memory",
                Culprit = process.Name,
                Pid = process.Pid,
                Created = process.Created,
                Detail = $"Private memory: {process.PrivateBytes / BytesPerMb:N0} MB."
            }
            : null;

    /// <summary>Shows the relevant top process's measured share without changing the suspected cause.</summary>
    public static (string Text, int MemoryNameStart) LiveTopProcess(ServiceMessage message)
    {
        FindingRow? cause = Cause(message);
        bool memory = cause?.Category == "memory";
        if (!memory && cause?.Category is not ("cpu" or "cpu-core" or "cpu-queue")) return ("", -1);
        ProcessRow? process = (memory ? message.TopMemory : message.TopCpu).FirstOrDefault();
        if (process is null) return (memory ? "Top memory user: Not identified" : "", -1);

        double? percent = !memory ? process.Cpu
            : process.PrivateWorkingSetBytes >= 0 && message.TotalMemoryMb > 0 && double.IsFinite(message.TotalMemoryMb)
                ? 100.0 * process.PrivateWorkingSetBytes / BytesPerMb / message.TotalMemoryMb : null;
        string prefix = memory ? "Top memory user: " : "Top CPU user: ";
        string usage = "";
        if (percent is double value && value is >= 0 and <= 100)
        {
            const double smallestReading = 0.1;
            string reading = value is > 0 and < smallestReading ? $"<{smallestReading:0.#}" : $"{value:0.#}";
            usage = memory ? $"({reading}%)" : $"{reading}% of CPU";
        }
        if (!memory && process.Pid > 0 && process.Pid == cause?.Pid)
            return (usage.Length > 0 ? prefix + usage : "", -1);

        string name = string.IsNullOrWhiteSpace(process.Name) ? $"PID {process.Pid}" : process.Name;
        if (memory) return ($"{prefix}{name}{(usage.Length > 0 ? $" {usage}" : "")}", prefix.Length);
        if (usage.Length > 0) prefix += $"{usage} / ";
        return (prefix + name, -1);
    }

    /// <summary>Names the implicated process or driver; an unexplained stall never acquires a guessed culprit.</summary>
    public static string Who(ServiceMessage message)
    {
        FindingRow? finding = Cause(message);
        if (finding is null) return message.Stall ? "Unknown cause" : "No bottleneck detected";
        string culprit = finding.Culprit == "unknown" ? "Unknown cause" : finding.Culprit == "system"
            ? finding.BlamesProcess ? "Process not identified" : "Cause not identified" : finding.Culprit;
        return finding.Category == "disk" && finding.BlamesProcess && double.IsFinite(finding.ProcessIoSharePercent) &&
            finding.ProcessIoSharePercent is >= 0 and <= 100
            ? $"{culprit} ({finding.ProcessIoSharePercent:0}%)" : culprit;
    }

    /// <summary>Explains that the storage percentage is an activity clue, not proof of disk-delay causation.</summary>
    public static string WhoTooltip(ServiceMessage message) =>
        Cause(message) is { Category: "disk", ProcessIoSharePercent: >= 0 and <= 100 } finding &&
        double.IsFinite(finding.ProcessIoSharePercent)
            ? "Read/write rates are process I/O counters, not disk-only. The % is its share of measured process I/O; activity is not proof it caused the delay."
            : Who(message);

    /// <summary>Names the mechanism, not the top process's activity.</summary>
    public static string What(ServiceMessage message) =>
        Mechanism(Cause(message)?.Category) ?? (message.Stall ? "Unidentified stall" : "No measured issue");

    /// <summary>Short name of one finding category, or null for an unknown category.</summary>
    private static string? Mechanism(string? category) => category switch
    {
        "cpu" => "CPU contention", "memory" => "Memory pressure", "disk" => "Storage delay",
        "gpu" => "GPU load", "power" => "Slow CPU clock",
        "cpu-limit" => "CPU restricted", "cpu-core" => "Busy CPU core", "cpu-queue" => "CPU work waiting", "paging" => "Paging pressure",
        "power-mode" => "Power saving mode", "core-type" => "Efficiency cores busy",
        "gpu-memory" => "GPU memory near full", "kernel-ram" => "Kernel RAM pressure",
        "thread-switches" => "Frequent thread switches", "pending-writes" => "Memory waiting on disk",
        "disk-space" => "Low drive space may add lag",
        "driver" => "Driver stall", "interrupts" => "Interrupt pressure",
        "app-freeze" => "App not responding", "mouse-freeze" => "Mouse input stalled",
        "latency" => "Wake delay", "stall" => "Unidentified stall", _ => null
    };

    /// <summary>Only a known cause, not a bare symptom, is displayed as suspected.</summary>
    public static bool IsSuspected(ServiceMessage message) =>
        Cause(message) is { Category: not ("latency" or "stall") } cause && Mechanism(cause.Category) is not null;

    /// <summary>Other measured clues for the same lag, without repeating the headline.</summary>
    public static string Clues(ServiceMessage message, int maxClues = int.MaxValue)
    {
        string? headline = Mechanism(Cause(message)?.Category);
        IEnumerable<string> others = message.Findings
            .Where(f => f.Category is not ("latency" or "stall"))
            .OrderByDescending(f => f.Category == "disk-space")
            .Select(f => Mechanism(f.Category)).OfType<string>()
            .Where(name => name != headline).Distinct();
        string list = string.Join(", ", others.Take(maxClues));
        return list.Length == 0 ? "" : $"Also: {list}";
    }

    /// <summary>Shows the actual measured evidence; the qualification stays short and adjacent to the claim.</summary>
    public static string Evidence(ServiceMessage message)
    {
        if (Cause(message) is not { } cause)
            return message.Stall ? "Lag measured. Cause unidentified." : "No measured pressure.";

        string detail = Regex.Replace(cause.Detail.Trim(), " {2,}", " ");
        if (cause.Category == "memory")
        {
            // Saved captures carry the old, padded RAM sentence rather than structured evidence.
            Match saved = Regex.Match(detail, @"^RAM ([0-9]+)% used \( ?([0-9]+) MB free\); largest user (?:not identified|([0-9]+ MB))$");
            if (saved.Success)
            {
                detail = $"RAM is {saved.Groups[1].Value}% full ({saved.Groups[2].Value} MB free).";
                if (saved.Groups[3].Success)
                    detail += $" Process private memory: {saved.Groups[3].Value}.";
            }
            detail = detail.Replace(". Process private memory: ", ".\nProcess private memory: ", StringComparison.Ordinal);
        }
        return detail.Replace(';', ',');
    }

    /// <summary>Shows one reading for the suspected bottleneck. Detailed evidence belongs in the incident report.</summary>
    public static string LiveEvidence(ServiceMessage message)
    {
        FindingRow? cause = Cause(message);
        if (cause?.Category is "driver" or "power-mode" or "kernel-ram" or "pending-writes" ||
            ResourceFor(cause) is not { } metric) return "";
        double value = metric.Value(message);
        if (!double.IsFinite(value) || value < 0) return "";
        string reading = metric.Format(value);
        return metric switch
        {
            _ when metric == SignalMetric.Memory => $"RAM at {reading}",
            _ when metric == SignalMetric.Commit => $"Committed memory at {reading} of limit",
            _ when metric == SignalMetric.Disk => $"Disk requests: {value:0} ms",
            _ when metric == SignalMetric.Cpu => $"CPU at {reading}",
            _ when metric == SignalMetric.Gpu => $"GPU at {reading}",
            _ when metric == SignalMetric.CpuClock => $"CPU at {reading} of base speed",
            _ when metric == SignalMetric.CpuLimit => $"CPU limited to {reading} of base speed",
            _ when metric == SignalMetric.DriveFree => $"{reading} free on Windows drive",
            _ => $"{metric.Label}: {reading}"
        };
    }

    /// <summary>Offers a reversible next step, never a suggestion to terminate system or driver processes.</summary>
    public static string NextStep(ServiceMessage message) => Cause(message)?.Category switch
    {
        "cpu" => "Check its workload or priority.",
        "memory" => "Close apps you don't need.",
        "disk" => "Pause heavy disk activity and check the drive.",
        "gpu" => "Check the GPU-heavy app or display driver.",
        "power" => "Try a faster power mode and check cooling.",
        "cpu-limit" => "Check power settings and cooling.",
        "cpu-core" or "cpu-queue" => "Check busy threads and background work.",
        "paging" => "Free up RAM and check disk activity.",
        "power-mode" => "Set Windows power mode to Best performance.",
        "core-type" => "Bring the slow app to the front and check power mode.",
        "gpu-memory" => "Close a GPU-heavy app or lower texture quality.",
        "kernel-ram" => "Check drivers if this RAM use keeps growing.",
        "thread-switches" => "Pause CPU-heavy background work.",
        "pending-writes" => "Pause large writes and check disk activity.",
        "disk-space" => "Free up space on the Windows drive.",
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

    /// <summary>Shows short freezes in milliseconds rather than rounding them to a whole second.</summary>
    public static string Duration(ServiceMessage incident)
    {
        long duration = DurationMs(incident);
        return incident.Freeze.Length == 0 ? Span(duration) : FreezeDuration(duration);
    }

    /// <summary>Formats a measured freeze without rounding sub-second events to zero.</summary>
    public static string FreezeDuration(long ms) =>
        ms < MsPerSecond ? $"{ms} ms" : ms < 60 * MsPerSecond ? $"{ms / (double)MsPerSecond:0.0} s" : Span(ms);

    /// <summary>Collector samples include their final second; freeze timestamps bound the observation directly.</summary>
    public static long DurationMs(ServiceMessage incident) =>
        Math.Max(0, incident.End - incident.Start) + (incident.Freeze.Length == 0 ? MsPerSecond : 0);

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
    public static SignalMetric Resource(ServiceMessage message) => ResourceFor(Cause(message)) ?? SignalMetric.Cpu;

    /// <summary>Maps a finding to its recorded signal, if it has one.</summary>
    private static SignalMetric? ResourceFor(FindingRow? cause) => cause?.Category switch
    {
        "cpu" => SignalMetric.Cpu,
        "memory" => cause.Detail.Contains("fault", StringComparison.OrdinalIgnoreCase)
            ? SignalMetric.Paging : cause.Detail.StartsWith("commit", StringComparison.OrdinalIgnoreCase) ? SignalMetric.Commit : SignalMetric.Memory,
        "disk" => SignalMetric.Disk,
        "gpu" => SignalMetric.Gpu,
        "power" => SignalMetric.CpuClock,
        "cpu-limit" => SignalMetric.CpuLimit,
        "cpu-core" => SignalMetric.CoreCpu,
        "cpu-queue" => SignalMetric.CpuQueue,
        "paging" => SignalMetric.PageTraffic,
        "power-mode" => SignalMetric.CpuClock,
        "core-type" => SignalMetric.EfficiencyCores,
        "gpu-memory" => SignalMetric.GpuMemory,
        "kernel-ram" => SignalMetric.KernelRam,
        "thread-switches" => SignalMetric.ThreadSwitches,
        "pending-writes" => SignalMetric.PendingWrites,
        "disk-space" => SignalMetric.DriveFree,
        "driver" or "interrupts" => SignalMetric.CoreInterrupts,
        _ => null
    };

    /// <summary>Recorded resource clues with their supporting measurements, without turning missing data into zero.</summary>
    public static string ResourceReadings(ServiceMessage sample)
    {
        static string Read(double value, string unit) =>
            value >= 0 ? value.ToString("0", CultureInfo.InvariantCulture) + unit : "not measured";
        string gpuMemory = sample.GpuMemoryUsedMb >= 0 && sample.GpuMemoryCapacityMb > 0
            ? $"{Read(sample.GpuMemoryUsedMb, "")} of {Read(sample.GpuMemoryCapacityMb, " MB")}"
            : "not measured";
        string ram = sample.TotalMemoryMb > 0 ? $" / {Read(sample.TotalMemoryMb, " MB total")}" : "";
        string drive = sample.WindowsDrive.Length == 0 ? "Windows drive" : $"Windows drive {sample.WindowsDrive}";
        return $"GPU memory {gpuMemory} (same GPU engine busy: {Read(sample.GpuMemoryEngineBusy, "%")}); " +
            $"kernel RAM {Read(sample.NonpagedPoolMb, " MB")}{ram}; thread switches {Read(sample.ContextSwitchesPerSec, "/s")}; " +
            $"pending writes {Read(sample.ModifiedPagesMb, " MB")} (average write delay: {Read(sample.DiskWriteLatencyMs, " ms")}); " +
            $"{drive} free: {Read(sample.WindowsDriveFreeMb, " MB")} ({Read(sample.WindowsDriveFreePercent, "%")}). " +
            $"Drive request time: {Read(sample.WindowsDriveLatencyMs, " ms")}.";
    }
}

/// <summary>A labeled signal with a stable minimum scale; unavailable values are NaN, never zero.</summary>
internal sealed record SignalMetric(string Label, Func<ServiceMessage, double> Value, double Floor, Func<double, string> Format,
    string Definition, string HighReading, bool LowerIsWorse = false)
{
    public const string HighReadingLabel = "If High:";
    public string Help => $"{Definition}\n{HighReadingLabel} {HighReading}";

    /// <summary>The worst finite saved value; a reduced performance guarantee is worse, not a higher one.</summary>
    public double Worst(IEnumerable<ServiceMessage> samples)
    {
        IEnumerable<double> values = samples.Select(Value).Where(double.IsFinite).DefaultIfEmpty(double.NaN);
        return LowerIsWorse ? values.Min() : values.Max();
    }

    public static readonly SignalMetric AppWake = new("App wake", s => s.NormalLateMs, 50, v => $"{v:0}ms",
        "How late a Hotspot test thread ran when it had to take turns with regular apps.",
        "Apps may be waiting for CPU time.");
    public static readonly SignalMetric CriticalWake = new("Critical wake", s => s.RtLateMs, 10, v => $"{v:0.0}ms",
        "How late a Hotspot test thread ran even though Windows gives it a turn before regular app threads.",
        "Drivers or CPU power saving may be causing delays.");
    public static readonly SignalMetric Cpu = new("CPU", s => s.Cpu, 100, v => $"{v:0}%",
        "CPU use across all cores.",
        "Apps may wait for CPU time; low total use can still hide one busy core.");
    public static readonly SignalMetric CpuClock = new("CPU clock", s => s.CpuPerformance < 0 ? double.NaN : s.CpuPerformance, 100, v => $"{v:0}%",
        "Average CPU speed, where 100% is the CPU's base speed.",
        "Speed is less likely to be the bottleneck; low speed can slow apps under load but is normal when idle.");
    public static readonly SignalMetric CpuLimit = new("CPU limit", s => s.CpuPerformanceLimit < 0 ? double.NaN : s.CpuPerformanceLimit, 100, v => $"{v:0}%",
        "How much CPU performance Windows says it can guarantee, where 100% is base speed.",
        "The limit is less likely to slow apps; a low limit can hold them back without telling you why.", LowerIsWorse: true);
    public static readonly SignalMetric CoreCpu = new("Busy CPU core", s => s.MaxCoreCpu < 0 ? double.NaN : s.MaxCoreCpu, 100, v => $"{v:0}%",
        "Use of the busiest CPU core, measured per hardware thread (logical core).",
        "One busy core can slow apps even when total CPU use is low.");
    public static readonly SignalMetric EfficiencyCores = new("Efficiency cores",
        s => s.EfficiencyCoreBusy < 0 ? double.NaN : s.EfficiencyCoreBusy, 100, v => $"{v:0}%",
        "Use of the CPU's slower, power-saving cores (only on CPUs that have two core types).",
        "Work may be stuck on slow cores, especially if the fast cores are mostly idle.");
    public static readonly SignalMetric CpuQueue = new("CPU queue", s => s.ProcessorQueue < 0 ? double.NaN : s.ProcessorQueue, 1, v => $"{v:0}",
        "How many threads are ready to run but still waiting for CPU time.",
        "Apps can slow down if threads keep waiting.");
    public static readonly SignalMetric PageTraffic = new("Page traffic",
        s => s.PagesInput < 0 || s.PagesOutput < 0 ? double.NaN : s.PagesInput + s.PagesOutput, 1000, v => $"{v:0}/s",
        "How many chunks of memory Windows reads from or writes to storage per second.",
        "Apps can slow down if RAM is also nearly full.");
    public static readonly SignalMetric Gpu = new("GPU", s => s.Gpu < 0 ? double.NaN : s.Gpu, 100, v => $"{v:0}%",
        "Use of the busiest part of the GPU, such as the part that draws graphics or plays video.",
        "Graphics may stutter.");
    public static readonly SignalMetric GpuMemory = new("GPU memory",
        s => s.GpuMemoryUsedMb < 0 || s.GpuMemoryCapacityMb <= 0 ? double.NaN : 100 * s.GpuMemoryUsedMb / s.GpuMemoryCapacityMb,
        100, v => $"{v:0}%",
        "How full the GPU's own memory is, shown for the GPU closest to full.",
        "Graphics may stutter when a busy GPU runs short of its own memory.");
    public static readonly SignalMetric KernelRam = new("Kernel RAM", s => s.NonpagedPoolMb < 0 ? double.NaN : s.NonpagedPoolMb,
        512, v => $"{v:0} MB", "RAM held by Windows and drivers that cannot be moved to disk.",
        "Apps may run short of RAM if Windows and drivers hold too much.");
    public static readonly SignalMetric ThreadSwitches = new("Thread switches",
        s => s.ContextSwitchesPerSec < 0 ? double.NaN : s.ContextSwitchesPerSec, 10000, v => $"{v:0}/s",
        "How often the CPU switches from one thread to another, across all cores.",
        "Apps may wait longer for CPU time if many threads are already waiting.");
    public static readonly SignalMetric PendingWrites = new("Pending writes", s => s.ModifiedPagesMb < 0 ? double.NaN : s.ModifiedPagesMb,
        256, v => $"{v:0} MB", "Changed data in RAM that Windows must save to disk before reusing that memory.",
        "Slow writes may hold up apps or delay freeing RAM.");
    public static readonly SignalMetric DriveFree = new("Drive free", s => s.WindowsDriveFreePercent is >= 0 and <= 100 ? s.WindowsDriveFreePercent : double.NaN,
        100, v => $"{v:0.0}%", "Free space on the Windows drive, where Windows may store memory it moves out of RAM.",
        "Drive space is less likely to be causing lag.", LowerIsWorse: true);
    public static readonly SignalMetric DpcIsr = new("DPC + ISR", s => s.Dpc + s.Isr, 25, v => $"{v:0.0}%",
        "Share of CPU time spent responding to devices and doing follow-up work for drivers.",
        "Driver work can delay apps; a low average can hide heavy driver work on one CPU core.");
    public static readonly SignalMetric Memory = new("Memory", s => s.MemoryLoad, 100, v => $"{v:0}%",
        "How much RAM is in use.",
        "Windows may rely on slower storage as RAM fills up.");
    public static readonly SignalMetric Commit = new("Commit", s => s.Commit, 100, v => $"{v:0}%",
        "Memory Windows has promised to back with RAM or space set aside on disk, as a share of its limit.",
        "Apps may not be able to get more memory.");
    public static readonly SignalMetric Paging = new("Paging", s => s.HardFaults < 0 ? double.NaN : s.HardFaults, 1000, v => $"{v:0}/s",
        "How many times per second a thread needs data from storage because it isn't in RAM.",
        "Apps may spend more time waiting for data.");
    public static readonly SignalMetric CoreInterrupts = new("Core interrupts", s => s.MaxCoreInterrupt, 25, v => $"{v:0.0}%",
        "The highest share of time any CPU core spent handling device signals and driver work, measured per hardware thread.",
        "Apps on that core can wait longer for CPU time.");
    public static readonly SignalMetric Disk = new("Disk", s => s.DiskLatencyMs < 0 ? double.NaN : s.DiskLatencyMs, 50, v => $"{v:0}ms",
        "Average time to finish a read or write on the slowest drive in the sample.",
        "Apps may wait longer to read or save files.");
}

/// <summary>One diagnosis: mechanism, implicated actor, measured evidence, and a short reversible next step.
/// Live also shows a guarded kill command for the largest private-memory process when memory pressure is the diagnosis.</summary>
internal sealed class DiagnosisView : UserControl
{
    /// <summary>Evidence wraps to at most this many lines; longer text ends in an ellipsis.</summary>
    private const int MaxEvidenceLines = 2;
    private const string SetBestPerformanceLabel = "&Set Best performance";
    private const string OpenPowerSettingsLabel = "&Open Power settings";
    /// <summary>Effective modes below Best performance; Live offers the switch while one is active.</summary>
    private static readonly string[] SlowerPowerModes = ["battery-saver", "best-efficiency", "balanced"];
    private readonly Label _what = new DarkLabel();
    private readonly Label _who = new DarkLabel { AutoEllipsis = true };
    private readonly Label _evidence = new DarkLabel { AutoEllipsis = true };
    private readonly Label _next = new DarkLabel(compact: true) { AutoEllipsis = true };
    private readonly Label _clues = new DarkLabel(compact: true) { AutoEllipsis = true };
    private readonly KillCommand _kill = new();
    private readonly KillCommand _topMemoryKill = new();
    private readonly DarkLabel _topProcess = new(compact: true) { AutoEllipsis = true };
    private readonly Button _powerModeButton;
    private Button? _captureButton;
    private readonly IPowerModeController _powerModeController;
    private readonly Font _nameFont = DarkUi.Mono(DarkUi.TitlePt, FontStyle.Bold);
    private readonly Font _meta = DarkUi.Mono(DarkUi.MetaPt);
    private readonly ToolTip _tip = new() { InitialDelay = 0, ReshowDelay = 0, UseAnimation = false, UseFading = false };
    private readonly bool _compact;
    private ServiceMessage? _message;
    private string? _state;
    private string? _powerModeFeedback;
    private bool _hasPowerModeFinding;
    private bool _livePowerModeFinding;
    private bool _bestPerformanceConfigured;
    private bool _reviewing;
    private bool _switchingPowerMode;
    private bool _openPowerSettings;
    private long _powerModeActionVersion;
    private int _topMemoryNameStart = -1;
    private bool _topProcessHovered;

    /// <summary>The height needed for the longest supported diagnosis, independent of which lines are shown.</summary>
    public int ReservedHeight { get; private set; }

    /// <summary>The contextual Best performance action, placed by the Live popup beneath Last incident.</summary>
    public Button PowerModeButton => _powerModeButton;

    /// <summary>Width needed to keep either power action label visible without resizing the popup.</summary>
    public int PowerModeActionWidth => PowerModeButtonWidth();

    /// <summary>Live sizes to its visible diagnosis while reserving window height independently.</summary>
    /// <param name="compact">Uses concise evidence and sizes to the lines currently shown.</param>
    /// <param name="powerModeController">Overrides the default Windows power-mode actions.</param>
    public DiagnosisView(bool compact = false, IPowerModeController? powerModeController = null)
    {
        _compact = compact;
        _powerModeController = powerModeController ?? new WindowsPowerModeController();
        _powerModeButton = DarkUi.Action(SetBestPerformanceLabel, SwitchPowerMode);
        _powerModeButton.AutoSize = false;
        _powerModeButton.MinimumSize = Size.Empty;
        _powerModeButton.Font = _meta;
        _powerModeButton.Size = new Size(PowerModeButtonWidth(), DarkUi.LineHeight(_meta, DeviceDpi));
        _powerModeButton.Visible = false;
        AutoScaleMode = AutoScaleMode.Inherit;
        Padding = new Padding(0, 0, 0, DarkUi.SectionGap);
        BackColor = DarkUi.Background;
        ForeColor = DarkUi.Text;
        _who.Font = _nameFont;
        _what.Font = _meta;
        _next.Font = _meta;
        _clues.Font = _meta;
        _kill.Button.Font = _meta;
        _topMemoryKill.Button.Font = _meta;
        _topMemoryKill.Button.HoverColor = DarkUi.Accent;
        _topProcess.Font = _meta;
        _powerModeButton.AccessibleDescription =
            "Changes Best performance for the current power source only. It may use more battery.";
        _what.ForeColor = DarkUi.Accent;
        _evidence.ForeColor = DarkUi.Text;
        _next.ForeColor = DarkUi.Muted;
        _clues.ForeColor = DarkUi.Muted;
        _kill.Changed += Render;
        _topMemoryKill.Changed += Render;
        _topProcess.MouseEnter += (_, _) => { _topProcessHovered = true; UpdateTopMemoryHighlight(); };
        _topProcess.MouseLeave += (_, _) => { _topProcessHovered = false; UpdateTopMemoryHighlight(); };
        _topProcess.VisibleChanged += (_, _) =>
        {
            if (!_topProcess.Visible) _topProcessHovered = false;
            UpdateTopMemoryHighlight();
        };
        _topMemoryKill.Button.MouseEnter += (_, _) => UpdateTopMemoryHighlight();
        _topMemoryKill.Button.MouseLeave += (_, _) => UpdateTopMemoryHighlight();
        VisibleChanged += (_, _) => { if (!Visible) { _kill.Disarm(); _topMemoryKill.Disarm(); } };
        Controls.Add(_powerModeButton);
        Controls.Add(_kill.Button);
        Controls.Add(_topMemoryKill.Button);
        Controls.Add(_topProcess);
        Controls.Add(_clues);
        Controls.Add(_next);
        Controls.Add(_evidence);
        Controls.Add(_who);
        Controls.Add(_what);
    }

    /// <summary>Marks this as Live and attaches its capture action; the popup positions both actions below Last incident.</summary>
    public void SetCaptureAction(Button capture)
    {
        _captureButton = capture;
        capture.TabIndex = 0;
        _powerModeButton.TabIndex = 1;
        Controls.Add(capture);
        Arrange();
    }

    /// <summary>Updates one ranked diagnosis; saved incident reports keep the full evidence.
    /// Only a <paramref name="live"/> diagnosis offers to kill its suspect, and a changed suspect disarms a pending kill.</summary>
    public void ShowDiagnosis(ServiceMessage? message, string? state = null, bool live = false, bool reviewing = false)
    {
        bool liveView = _captureButton is not null;
        bool belowBestPerformance = liveView && !reviewing && message is not null && SlowerPowerModes.Contains(message.PowerMode);
        bool hasPowerModeFinding = message is not null && (!liveView || !reviewing) &&
            (liveView && !string.IsNullOrEmpty(message.PowerMode)
                ? belowBestPerformance
                : IncidentPresentation.Cause(message)?.Category == "power-mode");
        _hasPowerModeFinding = hasPowerModeFinding;
        bool powerModeDiagnosis = message is not null && IncidentPresentation.Cause(message)?.Category == "power-mode";
        _bestPerformanceConfigured = (hasPowerModeFinding || powerModeDiagnosis) &&
            _powerModeController.IsBestPerformanceConfigured();
        // Hovering the graph or a brief disconnect must not erase the result of a switch.
        if (!reviewing && message is not null && hasPowerModeFinding != _livePowerModeFinding)
        {
            _livePowerModeFinding = hasPowerModeFinding;
            _powerModeFeedback = null;
            _openPowerSettings = false;
            _powerModeActionVersion++;
        }
        _message = message;
        _state = state;
        _reviewing = reviewing;
        // SetTarget re-renders through Changed.
        _kill.SetTarget(live && message is not null ? IncidentPresentation.Cause(message) : null);
        FindingRow? topMemory = message is not null && IncidentPresentation.Cause(message)?.Category == "memory"
            ? IncidentPresentation.TopMemoryTarget(message) : null;
        _topMemoryKill.SetTarget(live && topMemory is { } target &&
            ProcessKiller.CanTarget(target) && ProcessKiller.IsRunning(target) ? target : null);
    }

    /// <summary>Switches the active source, or opens Settings when Windows cannot apply the mode.</summary>
    private async void SwitchPowerMode()
    {
        if (_switchingPowerMode) return;
        if (_openPowerSettings)
        {
            try
            {
                _powerModeController.OpenSettings();
            }
            catch (Win32Exception error)
            {
                _powerModeFeedback = $"Couldn't open Windows Power settings (error {error.NativeErrorCode}).";
            }
            catch (InvalidOperationException)
            {
                _powerModeFeedback = "Couldn't open Windows Power settings.";
            }
            Render();
            return;
        }

        long actionVersion = _powerModeActionVersion;
        _switchingPowerMode = true;
        Render();
        PowerModeSwitchResult result;
        try
        {
            result = await _powerModeController.SetBestPerformanceAsync();
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
        {
            result = new(PowerModeSwitchStatus.Unavailable, "This version of Windows can't switch power modes here.");
        }
        catch (Win32Exception error)
        {
            result = new(PowerModeSwitchStatus.Failed, $"Windows couldn't switch power modes (error {error.NativeErrorCode}).");
        }
        catch (COMException error)
        {
            result = new(PowerModeSwitchStatus.Failed,
                $"Windows couldn't verify the change (error 0x{unchecked((uint)error.HResult):X8}).");
        }

        if (IsDisposed || _powerModeButton.IsDisposed) return;
        _switchingPowerMode = false;
        if (actionVersion != _powerModeActionVersion)
        {
            Render();
            return;
        }
        _openPowerSettings = result.Status != PowerModeSwitchStatus.Applied;
        _powerModeFeedback = result.Status == PowerModeSwitchStatus.Applied
            ? "Best performance is active."
            : result.Message ?? "Windows couldn't apply Best performance.";
        Render();
    }

    /// <summary>Fills the lines from the current diagnosis and kill state.</summary>
    private void Render()
    {
        ServiceMessage? message = _message;
        bool powerModeFinding = _hasPowerModeFinding;
        bool suspected = message is not null && IncidentPresentation.IsSuspected(message);
        _what.ForeColor = message is not null && (message.Findings.Count > 0 || message.Stall) ? DarkUi.Accent : DarkUi.Muted;
        string heading = _state ?? (message is null ? "Connecting..." : message.Findings.Count == 0 && !message.Stall ? ""
            : $"{IncidentPresentation.What(message)}{(suspected ? " / suspected" : "")}");
        _what.Text = _reviewing && message is not null
            ? $"{IncidentPresentation.When(message.Time)} / {(heading.Length == 0 ? "Reviewing" : heading)}" : heading;
        _who.Text = message is null ? "Waiting for data" : IncidentPresentation.Who(message);
        _evidence.Text = message is null ? "" : _compact ? IncidentPresentation.LiveEvidence(message) : IncidentPresentation.Evidence(message);
        string nextStep = message is null || (powerModeFinding || _bestPerformanceConfigured) &&
            IncidentPresentation.Cause(message)?.Category == "power-mode"
            ? "" : IncidentPresentation.NextStep(message);
        _next.Text = _kill.Line ?? _powerModeFeedback ?? nextStep;
        _next.ForeColor = _kill.Line is not null ? _kill.LineColor : DarkUi.Muted;
        string? topMemoryKillLine = _compact && message is not null &&
            IncidentPresentation.Cause(message)?.Category == "memory" ? _topMemoryKill.Line : null;
        (string topProcessText, _topMemoryNameStart) = !_compact || message is null ? ("", -1)
            : topMemoryKillLine is not null ? (topMemoryKillLine, -1) : IncidentPresentation.LiveTopProcess(message);
        _topProcess.Text = _topProcess.AccessibleDescription = topProcessText;
        _topProcess.ForeColor = topMemoryKillLine is not null ? _topMemoryKill.LineColor : DarkUi.Muted;
        _powerModeButton.Visible = powerModeFinding && !_bestPerformanceConfigured &&
            (_powerModeFeedback is null || _openPowerSettings);
        _powerModeButton.Enabled = !_switchingPowerMode;
        _powerModeButton.Text = _switchingPowerMode ? "Switching..." :
            _openPowerSettings ? OpenPowerSettingsLabel : SetBestPerformanceLabel;
        _powerModeButton.AccessibleDescription = _openPowerSettings
            ? "Open Windows Power & battery settings."
            : "Changes Best performance for the current power source only. It may use more battery.";
        _powerModeButton.AccessibleName = _openPowerSettings ? "Open Power settings" : "Set Best performance";
        _clues.Text = message is null || _state is not null ? "" : IncidentPresentation.Clues(message, _compact ? 1 : int.MaxValue);
        _tip.SetToolTip(_who, message is null ? _who.Text : IncidentPresentation.WhoTooltip(message));
        _tip.SetToolTip(_evidence, _evidence.Text);
        _tip.SetToolTip(_next, _next.Text);
        _tip.SetToolTip(_topProcess, _topProcess.Text);
        _tip.SetToolTip(_clues, _clues.Text);
        AccessibleDescription = string.Join(". ", new[] { _what.Text, _who.Text, _evidence.Text.Replace('\n', ' '), _next.Text,
                _topProcess.Text, _powerModeButton.Visible ? _powerModeButton.AccessibleDescription : "", _clues.Text }
            .Where(text => text.Length > 0).Select(text => text.TrimEnd('.')));
        Arrange();
        UpdateTopMemoryHighlight();
    }

    /// <summary>Pairs the process name with the available Kill action without colouring its caption or usage.</summary>
    private void UpdateTopMemoryHighlight()
    {
        TerminalButton button = _topMemoryKill.Button;
        bool available = _topMemoryNameStart >= 0 && button.Visible && button.Enabled && !button.Armed;
        button.SetCompanionHover(available && _topProcessHovered);
        _topProcess.SetSuffixColor(_topMemoryNameStart,
            available && (_topProcessHovered || button.Hover) ? DarkUi.Accent : DarkUi.Text);
    }

    /// <summary>Stacks non-empty lines at measured heights, with evidence wrapped to two lines.
    /// The kill command shares the suspect's line at its right edge. Placement is explicit rather than docked:
    /// toggling visibility inside a dock pass leaves stale offsets that clip the last line.</summary>
    private void Arrange()
    {
        int metaLine = DarkUi.LineHeight(_meta, DeviceDpi);
        int actionGap = DarkUi.Scale(DarkUi.Grid / 2, DeviceDpi);
        int followUpLine = _next.Text.Length > 0 && _clues.Text.Length > 0 && _kill.Line is null && _topMemoryKill.Line is null
            ? Math.Max(DarkUi.TextHeight(_meta), metaLine - actionGap) : metaLine;
        int wrappedEvidence = MaxEvidenceLines * Math.Max(_evidence.Font.Height, DarkUi.TextHeight(_evidence.Font)) + actionGap;
        int reservedEvidence = _compact ? DarkUi.LineHeight(_evidence.Font, DeviceDpi) + actionGap
            : Math.Max(MaxEvidenceLines * DarkUi.LineHeight(_evidence.Font, DeviceDpi), wrappedEvidence + actionGap);
        ReservedHeight = Padding.Vertical + (_compact ? 4 * metaLine - actionGap : 3 * metaLine) +
            DarkUi.LineHeight(_nameFont, DeviceDpi) +
            reservedEvidence;
        int width = ClientSize.Width, y = Padding.Top;
        foreach (Label label in (Label[])[_what, _who, _evidence, _next, _topProcess, _clues])
        {
            bool shown = label.Text.Length > 0;
            label.Visible = shown;
            if (_captureButton is null && label == _next && _powerModeButton.Visible)
            {
                int buttonWidth = PowerModeButtonWidth();
                int buttonLeft = shown ? width - buttonWidth : 0;
                _powerModeButton.SetBounds(buttonLeft, y, buttonWidth, metaLine);
                _powerModeButton.Visible = true;
                if (!shown) y += metaLine;
                else label.SetBounds(0, y, Math.Max(0, _powerModeButton.Left - actionGap), metaLine);
                y += shown ? metaLine : 0;
                continue;
            }
            if (!shown) continue;
            if (label == _next && _evidence.Text.Length > 0 && !_compact) y += actionGap;
            bool wraps = !_compact && label == _evidence && (label.Text.Contains('\n') || width > 0 &&
                TextRenderer.MeasureText(label.Text, label.Font, Size.Empty,
                    TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine).Width > width);
            int height = label == _next || label == _clues ? followUpLine
                : wraps ? wrappedEvidence : DarkUi.LineHeight(label.Font, DeviceDpi);
            int labelWidth = width;
            KillCommand? lineCommand = label == _who ? _kill : label == _topProcess ? _topMemoryKill : null;
            if (lineCommand is not null && lineCommand.Button.Visible)
            {
                lineCommand.Button.FitTo(height);
                lineCommand.Button.Location = new Point(width - lineCommand.Button.Width, y);
                labelWidth = Math.Max(0, lineCommand.Button.Left - DarkUi.Scale(DarkUi.ItemGap, DeviceDpi));
            }
            // Pull the recommendation toward the process row without changing the gap before Last incident.
            int inset = label == _next && _topProcess.Text.Length > 0 && _kill.Line is null
                ? Math.Clamp(height - DarkUi.TextHeight(_meta), 0, actionGap) : 0;
            label.SetBounds(0, y + inset, labelWidth, height - inset);
            y += height;
        }
        int heightNeeded = _compact ? y + Padding.Bottom : ReservedHeight;
        if (Height != heightNeeded) Height = heightNeeded;
    }

    /// <summary>Measures the widest power action at the current display scale.</summary>
    private int PowerModeButtonWidth()
    {
        int setWidth = TextRenderer.MeasureText(SetBestPerformanceLabel.Replace("&", "", StringComparison.Ordinal),
            _powerModeButton.Font).Width;
        int settingsWidth = TextRenderer.MeasureText(OpenPowerSettingsLabel.Replace("&", "", StringComparison.Ordinal),
            _powerModeButton.Font).Width;
        return Math.Max(setWidth, settingsWidth) + _powerModeButton.Padding.Horizontal;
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
        if (disposing) { _tip.Dispose(); _kill.Dispose(); _topMemoryKill.Dispose(); _nameFont.Dispose(); _meta.Dispose(); }
    }
}