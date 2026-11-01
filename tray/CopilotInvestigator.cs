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
/// </summary>
internal static class CopilotInvestigator
{
    /// <summary>The model the user chose for investigations.</summary>
    public const string Model = "claude-sonnet-5.5";
    /// <summary>Highest reasoning effort; an investigation is rare and worth the wait.</summary>
    public const string ReasoningEffort = "max";
    /// <summary>The model and effort as shown in the report.</summary>
    public const string DisplayName = "Claude Sonnet 5.5 / max";
    /// <summary>Upper bound for one answer; max reasoning over a full timeline took about four minutes in practice.</summary>
    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromMinutes(10);
    /// <summary>Process rows per ranked list in each second's digest line; deeper ranks rarely change the answer.</summary>
    private const int TopRows = 3;
    private const double BytesPerMb = 1024 * 1024;

    /// <summary>Keeps the answer short, plain, and honest about what the data can and cannot show.</summary>
    private const string Instructions =
        "You are a Windows responsiveness analyst inside Hotspot, a tray tool that records one-second samples around UI stalls. " +
        "Explain the incident you are given using only its measurements. Findings are suspicions, not proof; say when the data cannot decide. " +
        "Reply in plain text with no markdown, at most 180 words, in exactly three parts, each starting on its own line: " +
        "'Likely cause:' one or two sentences; 'Evidence:' the specific numbers and times that support it; " +
        "'Next steps:' two or three concrete actions the user can take. Never suggest disabling security software or editing the registry.";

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
        prompt.AppendLine(CultureInfo.InvariantCulture,
            $"Per-second samples ({seconds.Count}); t is seconds from incident start; wake = timer wake delay (app / critical); core int = busiest core's DPC+ISR share; disk -1 = not measured:");
        foreach (ServiceMessage s in seconds) prompt.AppendLine(Digest(s, incident.Start));
        return prompt.ToString();
    }

    /// <summary>One saved second as a single line: system signals, then the ranked processes and drivers behind them.</summary>
    private static string Digest(ServiceMessage s, long start)
    {
        var line = new StringBuilder();
        line.Append(CultureInfo.InvariantCulture,
            $"t{(s.Time - start) / 1000.0:+0;-0} {s.Health}{(s.Stall ? " STALL" : "")} wake {s.NormalLateMs:0.0}/{s.RtLateMs:0.0}ms cpu {s.Cpu:0}% " +
            $"dpc {s.Dpc:0.0}% isr {s.Isr:0.0}% core int {s.MaxCoreInterrupt:0}% ram {s.MemoryLoad:0}% free {s.AvailableMb:0}MB commit {s.Commit:0}% " +
            $"hard faults {s.HardFaults:0}/s disk {s.DiskLatencyMs:0.0}ms q{s.DiskQueue:0.0}");
        Append(line, "cpu", s.TopCpu, p => $"{p.Cpu:0.0}%");
        Append(line, "faults", s.TopHardFaults, p => $"{p.HardFaults:0}/s");
        Append(line, "io", s.TopIo, p => $"{p.IoBytes / BytesPerMb:0.0}MB/s");
        Append(line, "private", s.TopMemory, p => $"{p.PrivateBytes / BytesPerMb:0}MB");
        if (s.Drivers.Count > 0)
            line.Append(" | drivers ").AppendJoin(", ", s.Drivers.Take(TopRows).Select(d => string.Create(CultureInfo.InvariantCulture, $"{d.Name} {d.MaxMs:0.00}ms")));
        foreach (FindingRow f in s.Findings) line.Append(CultureInfo.InvariantCulture, $" | finding {f.Category} {f.Culprit}");
        return line.ToString();
    }

    /// <summary>Appends one ranked process list, if any, as "label name value, ...".</summary>
    private static void Append(StringBuilder line, string label, List<ProcessRow> rows, Func<ProcessRow, FormattableString> value)
    {
        if (rows.Count == 0) return;
        line.Append(" | ").Append(label).Append(' ')
            .AppendJoin(", ", rows.Take(TopRows).Select(p => $"{p.Name} {FormattableString.Invariant(value(p))}"));
    }
}
