namespace Hotspot.Tray;

/// <summary>One culprit's share of the whole incident history: how often and how long it caused trouble, and when it last did.</summary>
internal sealed record TopCause(string Name, string Mechanism, int Count, long TotalMs, long LastStart);

/// <summary>The compact facts ranking needs from one incident; full messages are not retained for thousands of saved incidents.</summary>
internal readonly record struct CauseSample(string Name, string Mechanism, long Start, long DurationMs,
    string Category = "", string Detail = "");

/// <summary>Advice and its supporting incident count, displayed separately when available.</summary>
internal readonly record struct BottleneckAdviceText(string Text, string Evidence = "", bool Prominent = false);

/// <summary>Ranks recurring and high-impact causes across every saved incident.</summary>
internal static class CauseRanking
{
    /// <summary>Reduces system incidents to their cause; an affected app or mouse does not identify a system bottleneck.</summary>
    public static CauseSample? Sample(ServiceMessage incident) =>
        incident.Freeze.Length != 0 || (IncidentPresentation.Cause(incident) is null && !incident.Stall) ? null
            : new CauseSample(IncidentPresentation.Who(incident), IncidentPresentation.What(incident), incident.Start,
                IncidentPresentation.DurationMs(incident), IncidentPresentation.Cause(incident)?.Category ?? "",
                IncidentPresentation.Cause(incident)?.Detail ?? "");

    /// <summary>Groups by culprit and orders by total disrupted time, so a frequent short stall and a rare long one are weighed by impact;
    /// count, then recency, break ties. The mechanism shown is the culprit's most frequent one.</summary>
    public static List<TopCause> Rank(IEnumerable<CauseSample> samples) => samples
        .GroupBy(s => s.Name)
        .Select(g => new TopCause(g.Key,
            g.GroupBy(s => s.Mechanism).OrderByDescending(m => m.Count()).ThenBy(m => m.Key, StringComparer.Ordinal).First().Key,
            g.Count(), g.Sum(s => s.DurationMs), g.Max(s => s.Start)))
        .OrderByDescending(c => c.TotalMs).ThenByDescending(c => c.Count).ThenByDescending(c => c.LastStart)
        .ToList();
}

/// <summary>Suggests a possible system improvement from the same saved incidents as Top causes.</summary>
internal static class BottleneckAdvice
{
    private const int MinimumIncidents = 30;

    /// <summary>Explains the recorded incident count and, when supported, the leading possible improvement.</summary>
    public static BottleneckAdviceText Describe(IReadOnlyCollection<CauseSample> samples, bool loaded, bool complete)
    {
        if (!loaded) return new("Loading saved incidents...");
        if (!complete) return new($"Saved history unavailable or incomplete. {samples.Count} incidents available.");
        if (samples.Count < MinimumIncidents)
            return new($"Collecting more samples to identify top system bottleneck... {samples.Count} of {MinimumIncidents} incidents");

        var groups = samples.GroupBy(Category).Select(g => new
        {
            Category = g.Key,
            Duration = g.Sum(s => s.DurationMs),
            Count = g.Count()
        }).OrderByDescending(g => g.Duration).ToArray();
        if (groups.Length > 1 && groups[0].Duration == groups[1].Duration)
            return new($"No clear main bottleneck across {samples.Count} incidents. Check the causes below.");

        var leading = groups[0];
        string suggestion = leading.Category switch
        {
            "ram" => "More RAM may help.",
            "paging" => "More RAM may help with memory paging.",
            "cpu-core" => "A CPU with faster single-core performance may help.",
            "cpu-queue" => "A CPU with more cores may help with waiting work.",
            "cpu" => "A faster CPU or more CPU cores may help.",
            "gpu" => "A faster GPU may help, depending on the busy GPU engine.",
            "gpu-memory" => "A GPU with more graphics memory may help.",
            "disk" => "Check storage activity before replacing the drive.",
            _ => "The saved incidents don't identify a hardware upgrade. Check the causes below."
        };
        return new(suggestion, $"{leading.Count} of {samples.Count} incidents / {IncidentPresentation.Span(leading.Duration)} total.",
            leading.Category is "ram" or "paging" or "cpu-core" or "cpu-queue" or "cpu" or "gpu" or "gpu-memory" or "disk");
    }

    /// <summary>Keeps RAM use distinct from commit and hard faults, which do not by themselves establish a RAM shortage.</summary>
    private static string Category(CauseSample sample) => sample.Category == "memory"
        ? sample.Detail.StartsWith("RAM", StringComparison.OrdinalIgnoreCase) ? "ram" : "memory-other"
        : sample.Category;
}

/// <summary>Reads the collector's rotating incident log, which retains far more than the newest incidents it replays on connect.</summary>
internal static class IncidentLog
{
    private const string LogName = "incidents.jsonl";
    private const string RotatedLogName = "incidents.jsonl.1";

    /// <summary>The collector's data directory: beside a known timeline's captures folder, else the console-mode or service location that has a log.</summary>
    public static string? FindDirectory(IEnumerable<ServiceMessage> incidents)
    {
        string? fromTimeline = incidents.Select(i => i.Timeline).FirstOrDefault(t => t.Length > 0) is { } timeline
            ? Path.GetDirectoryName(Path.GetDirectoryName(timeline)) : null;
        string[] candidates =
        [
            fromTimeline ?? "",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Hotspot"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Hotspot"),
        ];
        return candidates.FirstOrDefault(c => c.Length > 0 && (File.Exists(Path.Combine(c, LogName)) || File.Exists(Path.Combine(c, RotatedLogName))));
    }

    /// <summary>Reads the older rotated file first, then the current one, sharing access with the collector that is appending to it.
    /// Malformed lines are skipped; a malformed line or unreadable file makes the result incomplete rather than failing.</summary>
    public static (List<ServiceMessage> Incidents, bool Complete) Load(string directory)
    {
        var incidents = new List<ServiceMessage>();
        bool complete = true;
        foreach (string name in new[] { RotatedLogName, LogName })
        {
            string path = Path.Combine(directory, name);
            if (!File.Exists(path)) continue;
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                while (reader.ReadLine() is { } line)
                {
                    if (line.Length == 0) continue;
                    if (ServiceConnection.Parse(line) is { Type: "incident" } incident) incidents.Add(incident);
                    else complete = false;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                TrayLog.Write($"incident log unreadable: {e.Message}");
                complete = false;
            }
        }
        return (incidents, complete);
    }
}

/// <summary>Cause rows: culprit and total disrupted time, then mechanism, incident count and when it was last seen.</summary>
internal sealed class CauseList : RowList<TopCause>
{
    /// <summary>Names the list for assistive technology.</summary>
    public CauseList() : base("Top Bottleneck", accentHighlight: false) { }

    /// <inheritdoc/>
    protected override RowText Describe(TopCause cause) => new(
        cause.Name, $"{IncidentPresentation.Span(cause.TotalMs)} total",
        $"{cause.Mechanism} / {cause.Count} {(cause.Count == 1 ? "incident" : "incidents")}",
        $"seen {IncidentPresentation.Age(cause.LastStart, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())}");

    /// <inheritdoc/>
    protected override bool SameItem(TopCause a, TopCause b) => a.Name == b.Name;

    /// <inheritdoc/>
    protected override string Narrate(TopCause cause) =>
        $"{cause.Name}. {cause.Mechanism}. {cause.Count} incidents, {IncidentPresentation.Span(cause.TotalMs)} total. Last {IncidentPresentation.When(cause.LastStart)}";
}

/// <summary>Ranks every saved incident's culprit; choosing one shows its incidents in History.</summary>
internal sealed class TopCausesView : UserControl
{
    private const float SuggestionTitlePt = 14;
    private readonly CauseList _list = new();
    private readonly Label _status = new DarkLabel { Height = 24, AutoEllipsis = true, ForeColor = DarkUi.Muted };
    private readonly Label _mainHeading = new DarkLabel { Text = "Current System Bottleneck", ForeColor = DarkUi.Accent };
    private readonly Label _mainAdvice = new DarkLabel { ForeColor = DarkUi.Text };
    private readonly Label _mainEvidence = new DarkLabel { ForeColor = DarkUi.Muted };
    private readonly Label _rankingHeading = new DarkLabel { Text = "Top Bottleneck", ForeColor = DarkUi.Accent };
    private readonly Font _suggestionFont = DarkUi.Mono(SuggestionTitlePt, FontStyle.Bold);
    private readonly HashSet<(long Start, long End, bool Marked)> _known = [];
    private readonly List<CauseSample> _samples = [];
    private List<ServiceMessage> _live = [];
    private bool _loaded;
    private bool _loading;
    private bool _complete = true;
    private int _generation;

    /// <summary>Raised when a cause is chosen, with the culprit name to search History for.</summary>
    public event Action<string>? CauseChosen;

    /// <summary>Lays out the ranked list above one status line that states how much history it covers.</summary>
    public TopCausesView()
    {
        SuspendLayout();
        AutoScaleMode = AutoScaleMode.Inherit;
        BackColor = DarkUi.Background;
        ForeColor = DarkUi.Text;
        Dock = DockStyle.Fill;
        Controls.Add(_mainHeading);
        Controls.Add(_mainAdvice);
        Controls.Add(_mainEvidence);
        Controls.Add(_rankingHeading);
        Controls.Add(_list);
        Controls.Add(_status);
        _list.Activated += cause => CauseChosen?.Invoke(cause.Name);
        ResumeLayout(performLayout: true);
    }

    /// <summary>Keeps the footer with the visible ranking rather than reserving an empty row above it.</summary>
    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        if (_list is null || _status is null || _mainHeading is null || _mainAdvice is null ||
            _mainEvidence is null || _rankingHeading is null) return;
        int line = DarkUi.LineHeight(Font, DeviceDpi);
        int gap = DarkUi.Scale(DarkUi.SectionGap, DeviceDpi);
        _mainHeading.SetBounds(0, 0, ClientSize.Width, line);
        int width = Math.Max(1, ClientSize.Width);
        int adviceHeight = Math.Max(DarkUi.LineHeight(_mainAdvice.Font, DeviceDpi),
            TextRenderer.MeasureText(_mainAdvice.Text, _mainAdvice.Font, new Size(width, int.MaxValue),
                TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl).Height);
        _mainAdvice.SetBounds(0, _mainHeading.Bottom, ClientSize.Width, adviceHeight);
        bool hasEvidence = _mainEvidence.Text.Length > 0;
        _mainEvidence.Visible = hasEvidence;
        if (hasEvidence)
        {
            int evidenceHeight = Math.Max(line,
                TextRenderer.MeasureText(_mainEvidence.Text, _mainEvidence.Font, new Size(width, int.MaxValue),
                    TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl).Height);
            _mainEvidence.SetBounds(0, _mainAdvice.Bottom, ClientSize.Width, evidenceHeight);
        }
        int rankingTop = Math.Max(_mainHeading.Bottom + 2 * line,
            hasEvidence ? _mainEvidence.Bottom : _mainAdvice.Bottom) + gap;
        _rankingHeading.SetBounds(0, rankingTop, ClientSize.Width, line);
        int top = _rankingHeading.Bottom;
        int height = Math.Max(0, ClientSize.Height - top - _status.Height);
        _list.FitRows(new Rectangle(0, top, ClientSize.Width, height));
        _status.SetBounds(0, _list.Bottom, ClientSize.Width, _status.Height);
    }

    /// <summary>Keeps the newest replayed and live incidents; once the saved log is loaded, new ones are merged and re-ranked.</summary>
    public void UpdateIncidents(IEnumerable<ServiceMessage> incidents)
    {
        _live = incidents.ToList();
        if (_loaded && Merge(_live)) Rebuild();
        else _list.RefreshAges();
    }

    /// <summary>Re-reads the saved log off the UI thread whenever the tab is opened; the newest incidents are ranked meanwhile.</summary>
    public void Reload()
    {
        if (_loading) return;
        _loading = true;
        int generation = _generation;
        if (!_loaded) { Merge(_live); Rebuild(); }
        string? directory = IncidentLog.FindDirectory(_live);
        bool noHistory = directory is null && _live.Count == 0;
        Task.Run<(List<ServiceMessage> Incidents, bool Complete)>(() => directory is null ? (new List<ServiceMessage>(), noHistory) : IncidentLog.Load(directory)).ContinueWith(task =>
        {
            if (task.IsFaulted) TrayLog.Write($"incident log failed: {task.Exception?.GetBaseException().Message}");
            var (saved, complete) = task.IsCompletedSuccessfully ? task.Result : (new List<ServiceMessage>(), false);
            if (IsDisposed || !IsHandleCreated) return;
            BeginInvoke(() =>
            {
                if (generation != _generation) return;
                _loading = false;
                _loaded = true;
                _complete = complete;
                Merge(saved);
                Merge(_live);
                Rebuild();
            });
        }, TaskScheduler.Default);
    }

    /// <summary>Discards cleared history and ignores any older log read still in flight.</summary>
    public void Clear()
    {
        _generation++;
        _loading = false;
        _loaded = true;
        _complete = true;
        _known.Clear();
        _samples.Clear();
        _live.Clear();
        Rebuild();
    }

    /// <summary>Adds incidents not yet counted, keyed like the collector's replay so a replayed incident is never counted twice.</summary>
    private bool Merge(IEnumerable<ServiceMessage> incidents)
    {
        bool added = false;
        foreach (ServiceMessage incident in incidents)
        {
            if (CauseRanking.Sample(incident) is { } sample && _known.Add((incident.Start, incident.End, incident.Marked)))
                _samples.Add(sample);
            added = true;
        }
        return added;
    }

    /// <summary>Re-ranks and states the history covered, or why there is nothing to rank.</summary>
    private void Rebuild()
    {
        _list.SetItems(CauseRanking.Rank(_samples));
        BottleneckAdviceText advice = BottleneckAdvice.Describe(_samples, _loaded, _complete);
        _mainAdvice.Font = advice.Prominent ? _suggestionFont : null;
        _mainAdvice.Text = advice.Text;
        _mainEvidence.Text = advice.Evidence;
        PerformLayout();
        _status.Text = _samples.Count == 0 ? _loaded ? "No causes yet" : "Loading..."
            : $"{_samples.Count} {(_samples.Count == 1 ? "incident" : "incidents")} since {IncidentPresentation.When(_samples.Min(s => s.Start))}"
              + (_loaded && !_complete ? " / saved log unavailable" : "");
    }

    /// <summary>Moves keyboard focus to the ranked list.</summary>
    public void FocusList() => _list.Focus();

    /// <summary>Releases the font used for the recommendation.</summary>
    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing) _suggestionFont.Dispose();
    }
}
