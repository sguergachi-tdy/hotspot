using System.Diagnostics;
using System.Globalization;
using System.Text;
using GitHub.Copilot;

namespace Hotspot.Tray;

/// <summary>An investigation so far: the answer text, every streamed character including the model's visible thinking,
/// and the output tokens Copilot reports once a model call completes (null until then).</summary>
internal readonly record struct InvestigationProgress(string Answer, int StreamedChars, long? OutputTokens);

/// <summary>
/// Asks Copilot, through the Copilot SDK and its bundled CLI runtime, to explain one saved incident.
/// The session has no tools: the model sees only the measured digest in the prompt and cannot read files, run commands, or change the machine.
/// The answer is a short plain-text report (SUMMARY, LIKELY CAUSES, EVIDENCE, BLIND SPOTS, NEXT STEPS) with "- " bullets.
/// </summary>
internal static class CopilotInvestigator
{
    /// <summary>The model the user chose for investigations.</summary>
    public const string Model = "claude-sonnet-5.5";
    /// <summary>High reasoning keeps diagnostic depth without max effort's excessive waits and token use.</summary>
    public const string ReasoningEffort = "high";
    /// <summary>The model and effort as shown in the report.</summary>
    public const string DisplayName = "Claude Sonnet 5.5 / high";
    /// <summary>Upper bound for one answer, including reasoning over the saved timeline.</summary>
    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromMinutes(10);
    /// <summary>Process rows per ranked list in each second's digest line; deeper ranks rarely change the answer.</summary>
    private const int TopRows = 3;
    private const double BytesPerMb = 1024 * 1024;
    /// <summary>Samples are one second apart; a longer step than this means seconds are missing from the timeline.</summary>
    private const long MissingSampleMs = 1500;

    /// <summary>
    /// Teaches the model what each signal means and what Hotspot cannot see, so a quiet timeline still yields ranked
    /// suspects instead of "nothing found", and asks for a short bulleted report that reads well in the monospaced answer box.
    /// </summary>
    private const string Instructions =
        """
        You are a Windows responsiveness analyst inside Hotspot, a tray tool that records one-second samples around UI stalls.
        Explain the incident from its measurements. Findings are suspicions, not proof. Never invent numbers.

        How to read the data:
        - wake = how late a normal-priority (app) and a high-priority (critical) timer thread woke. App wake over about 50 ms is felt as lag. Critical wake over a few ms points below the process level: DPCs/ISRs, drivers, power state.
        - High cpu with a dominant process = CPU contention. High hard faults with low free RAM or high commit = paging. High disk latency or queue = storage.
        - gpu = busiest GPU engine (and its type); near 100 during lag points at the top GPU process or the display driver. clock = CPU speed as % of base clock; low clock may mean normal power saving, over 100 is turbo. Low clock alone never proves throttling. -1 = not measured for any added counter.
        - cpu limit = Windows' guaranteed performance as % of nominal, not actual speed. Below 100 indicates a policy/platform restriction that may involve power budget or cooling, NOT proof of thermal throttling. limit flags are raw opaque Windows values: do not decode them or invent a thermal cause. CPU temperature is not measured.
        - busiest cpu = busiest logical CPU; near 100 with lower total CPU suggests local saturation, not which process caused it. cpu queue = instantaneous ready threads waiting, excluding running threads; compare with logical CPUs. One queue spike does not prove sustained contention.
        - pages in/out = pages read to resolve hard faults / written to free physical RAM per second. Reads include mapped files and executables, not only pagefile. Correlate with low RAM, high commit, disk latency and wakes before blaming memory pressure; page counts are not fault counts.
        - For GPU memory, compare dedicated use with capacity and engine activity on the same GPU. Thread switches are system-wide; high rates alone are normal. Kernel RAM is nonpageable Windows and driver memory, not proof of a leak. Pending writes are changed RAM awaiting storage; check write delay before blaming storage.
        - High wake with low cpu, normal dpc/isr, calm disk, moderate gpu and a normal clock means the cause is outside what Hotspot measures: an untraced driver, firmware (SMI), CPU idle-state exits, or a storage or file-system stall (antivirus/EDR filter drivers, Group Policy, a slow disk). Rank these by the evidence instead of saying nothing was found.
        - Disk latency counts only completed I/O, so an I/O that hangs for seconds may not show at all.
        - A GAP line means Hotspot itself could not sample or save for that long. That usually means a system-wide storage or file-system stall, a near-total freeze, or sleep. Treat it as strong evidence.
        - A second with no process lists means the process query was still running; it is not proof that no process was busy.
        - When the driver trace is off, missing driver rows prove nothing.

        Reply in plain text for a monospaced box. No markdown: no #, *, backticks or tables. Use exactly these sections, in this order, each label on its own line in capitals, then a blank line between sections:
        SUMMARY: one or two short sentences: the most likely cause and your confidence (high, medium or low).
        LIKELY CAUSES: up to three lines starting "- ", most likely first, each "cause (confidence): why".
        EVIDENCE: two to five lines starting "- ", each with the specific t+ times and numbers.
        BLIND SPOTS: one or two lines starting "- ": what Hotspot did not measure that could change the answer.
        NEXT STEPS: two or three lines starting "- ": concrete checks, such as the Windows Event Viewer System log at the incident time (disk, stornvme/storahci, Ntfs, Kernel-Power, WHEA, display driver), Reliability Monitor, or a Hotspot capture run as admin for a WPR trace and driver timings.
        Keep it under 250 words and keep each bullet to one or two short lines. Never suggest disabling security software or editing the registry.
        """;

    /// <summary>
    /// Streams an answer for <paramref name="prompt"/>, reporting progress through <paramref name="partial"/> (on an SDK thread) as answer or thinking text
    /// arrives and when token usage is reported, and returns the final answer. Throws when Copilot is unavailable, the user is not signed in, or <paramref name="cancel"/> fires.
    /// </summary>
    public static async Task<string> InvestigateAsync(string prompt, Action<InvestigationProgress> partial, CancellationToken cancel)
    {
        var clock = Stopwatch.StartNew();
        await using var client = new CopilotClient(new CopilotClientOptions { WorkingDirectory = Path.GetTempPath() });
        await client.StartAsync(cancel);
        await using CopilotSession session = await client.CreateSessionAsync(new SessionConfig
        {
            Model = Model,
            ReasoningEffort = ReasoningEffort,
            Streaming = true,
            AvailableTools = [],
            SkipCustomInstructions = true,
            SystemMessage = new SystemMessageConfig { Mode = SystemMessageMode.Replace, Content = Instructions },
        }, cancel);
        var text = new StringBuilder();
        int streamed = 0;
        long? inputTokens = null, outputTokens = null;
        void Stream(string? delta, bool answer)
        {
            InvestigationProgress progress;
            lock (text)
            {
                if (answer) text.Append(delta);
                streamed += delta?.Length ?? 0;
                progress = new(text.ToString(), streamed, outputTokens);
            }
            partial(progress);
        }
        using IDisposable answering = session.On<AssistantMessageDeltaEvent>(delta => Stream(delta.Data.DeltaContent, answer: true));
        using IDisposable thinking = session.On<AssistantReasoningDeltaEvent>(delta => Stream(delta.Data.DeltaContent, answer: false));
        using IDisposable usage = session.On<AssistantUsageEvent>(used =>
        {
            if (used.Data.OutputTokens is not long output) return;
            lock (text)
            {
                outputTokens = (outputTokens ?? 0) + output;
                inputTokens = (inputTokens ?? 0) + (used.Data.InputTokens ?? 0);
            }
            Stream(null, answer: false);
        });
        AssistantMessageEvent? reply = await session.SendAndWaitAsync(new MessageOptions { Prompt = prompt }, AnswerTimeout, cancel);
        string answer;
        lock (text) answer = (reply?.Data.Content is { Length: > 0 } content ? content : text.ToString()).Trim();
        lock (text)
            TrayLog.Write($"investigate: {Model}/{ReasoningEffort} answered in {clock.ElapsedMilliseconds} ms ({answer.Length} chars, {streamed} streamed, " +
                $"tokens in {inputTokens?.ToString(CultureInfo.InvariantCulture) ?? "?"} out {outputTokens?.ToString(CultureInfo.InvariantCulture) ?? "?"})");
        return answer.Length > 0 ? answer : throw new InvalidOperationException("Copilot returned an empty answer");
    }

    /// <summary>The incident's summary, findings and peaks, then one compact line per saved second, all in invariant units.</summary>
    public static string Prompt(ServiceMessage incident, IReadOnlyList<ServiceMessage> seconds)
    {
        var prompt = new StringBuilder();
        prompt.AppendLine(CultureInfo.InvariantCulture,
            $"Incident {IncidentPresentation.When(incident.Start)}, {IncidentPresentation.Duration(incident)}, {(incident.Marked ? "captured by the user" : "detected automatically")}.");
        prompt.AppendLine(CultureInfo.InvariantCulture,
            $"Peak app wake delay {incident.PeakNormalLateMs:0} ms; peak critical wake delay {incident.PeakRtLateMs:0.0} ms. Summary: {incident.Summary}");
        prompt.AppendLine("Suspected findings, ranked:");
        foreach (FindingRow f in incident.Findings) prompt.AppendLine(CultureInfo.InvariantCulture, $"- [{f.Severity}] {f.Category}: {f.Culprit}: {f.Detail.Trim()}");
        if (incident.Findings.Count == 0) prompt.AppendLine("- none");
        if (seconds.Count == 0) return prompt.AppendLine("No per-second timeline was saved.").ToString();
        prompt.AppendLine(seconds.Any(s => s.DriverTrace)
            ? "Driver trace: on (per-driver DPC/ISR timings listed when present)."
            : "Driver trace: off (needs admin), so no per-driver timings were measured.");
        prompt.AppendLine(CultureInfo.InvariantCulture,
            $"Per-second samples ({seconds.Count}); t is seconds from incident start; wake = timer wake delay (app / critical); core int = busiest core's DPC+ISR share; disk -1 = not measured:");
        prompt.AppendLine("Windows drive readings do not identify the pagefile location or prove that low space caused the lag.");
        for (int i = 0; i < seconds.Count; i++)
        {
            if (i > 0 && seconds[i].Time - seconds[i - 1].Time > MissingSampleMs)
                prompt.AppendLine(CultureInfo.InvariantCulture,
                    $"GAP {(seconds[i].Time - seconds[i - 1].Time) / 1000.0:0.0} s with no samples between t{Offset(seconds[i - 1], incident.Start)} and t{Offset(seconds[i], incident.Start)}");
            prompt.AppendLine(Digest(seconds[i], incident.Start));
        }
        return prompt.ToString();
    }

    /// <summary>One saved second as a single line: system signals, then the ranked processes and drivers behind them.</summary>
    private static string Digest(ServiceMessage s, long start)
    {
        var line = new StringBuilder();
        string hardFaults = s.HardFaults < 0 ? "not measured" : s.HardFaults.ToString("0", CultureInfo.InvariantCulture) + "/s";
        line.Append(CultureInfo.InvariantCulture,
            $"t{Offset(s, start)} {s.Health}{(s.Stall ? " STALL" : "")} wake {s.NormalLateMs:0.0}/{s.RtLateMs:0.0}ms cpu {s.Cpu:0}% clock {s.CpuPerformance:0}% " +
            $"gpu {s.Gpu:0}%{(s.GpuEngine.Length > 0 ? " " + s.GpuEngine : "")} " +
            $"busiest cpu {s.MaxCoreCpu:0}% cpu limit {s.CpuPerformanceLimit:0}% limit flags {s.CpuLimitFlags:0} " +
            $"cpu queue {s.ProcessorQueue:0}/{s.LogicalProcessors} logical CPUs pages in/out {s.PagesInput:0}/{s.PagesOutput:0}/s " +
            $"p-cores/e-cores {s.PerformanceCoreBusy:0}/{s.EfficiencyCoreBusy:0}% power mode {(s.PowerMode.Length > 0 ? s.PowerMode : "unknown")} " +
            $"dpc {s.Dpc:0.0}% isr {s.Isr:0.0}% core int {s.MaxCoreInterrupt:0}% ram {s.MemoryLoad:0}% free {s.AvailableMb:0}MB commit {s.Commit:0}% " +
            $"hard faults {hardFaults} disk {s.DiskLatencyMs:0.0}ms q{s.DiskQueue:0.0} | {IncidentPresentation.ResourceReadings(s)}");
        Append(line, "cpu", s.TopCpu, p => $"{p.Cpu:0.0}%");
        Append(line, "gpu", s.TopGpu, p => $"{p.Gpu:0.0}%");
        Append(line, "faults", s.TopHardFaults, p => $"{p.HardFaults:0}/s");
        Append(line, "io", s.TopIo, p => $"{p.IoBytes / BytesPerMb:0.0}MB/s");
        Append(line, "private", s.TopMemory, p => $"{p.PrivateBytes / BytesPerMb:0}MB");
        if (s.Drivers.Count > 0)
            line.Append(" | drivers ").AppendJoin(", ", s.Drivers.Take(TopRows).Select(d => string.Create(CultureInfo.InvariantCulture, $"{d.Name} {d.MaxMs:0.00}ms")));
        foreach (FindingRow f in s.Findings) line.Append(CultureInfo.InvariantCulture, $" | finding {f.Category} {f.Culprit}");
        return line.ToString();
    }

    /// <summary>Seconds from incident start, signed, as in "+5" or "-12".</summary>
    private static string Offset(ServiceMessage s, long start) => ((s.Time - start) / 1000.0).ToString("+0;-0", CultureInfo.InvariantCulture);

    /// <summary>Appends one ranked process list, if any, as "label name value, ...".</summary>
    private static void Append(StringBuilder line, string label, List<ProcessRow> rows, Func<ProcessRow, FormattableString> value)
    {
        if (rows.Count == 0) return;
        line.Append(" | ").Append(label).Append(' ')
            .AppendJoin(", ", rows.Take(TopRows).Select(p => $"{p.Name} {FormattableString.Invariant(value(p))}"));
    }
}
