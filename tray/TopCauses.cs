namespace Hotspot.Tray;

/// <summary>One culprit's share of the whole incident history: how often and how long it caused trouble, and when it last did.</summary>
internal sealed record TopCause(string Name, string Mechanism, int Count, long TotalMs, long LastStart);

/// <summary>The compact facts ranking needs from one incident; full messages are not retained for thousands of saved incidents.</summary>
internal readonly record struct CauseSample(string Name, string Mechanism, long Start, long DurationMs);

/// <summary>Ranks recurring and high-impact causes across every saved incident.</summary>
internal static class CauseRanking
{
    /// <summary>Reduces an incident to its cause, or null for a capture with nothing measured, which implicates no one.</summary>
    public static CauseSample? Sample(ServiceMessage incident) =>
        IncidentPresentation.Cause(incident) is null && !incident.Stall ? null
            : new CauseSample(IncidentPresentation.Who(incident), IncidentPresentation.What(incident), incident.Start, IncidentPresentation.DurationMs(incident));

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
    /// Malformed lines are skipped; an unreadable file makes the result incomplete rather than failing.</summary>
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
                    if (line.Length > 0 && ServiceConnection.Parse(line) is { Type: "incident" } incident) incidents.Add(incident);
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
    public CauseList() : base("Causes") { }

    /// <summary>Fits whole rows in the space available, adjusting the gap without changing the text height.</summary>
    public void FitRows(int width, int height)
    {
        int preferred = RowTextHeight + DarkUi.Scale(DarkUi.SectionGap, DeviceDpi);
        int minimum = RowTextHeight + DarkUi.Scale(DarkUi.ItemGap, DeviceDpi);
        int capacity = Math.Clamp((height + preferred / 2) / preferred, 1, Math.Max(1, height / minimum));
        int rows = Math.Min(Count, capacity);
        int rowHeight = rows == capacity ? Math.Max(minimum, height / capacity) : preferred;
        if (ItemHeight != rowHeight) ItemHeight = rowHeight;
        SetBounds(0, 0, width, Math.Min(height, rows * rowHeight));
    }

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
    private readonly CauseList _list = new();
    private readonly Label _status = new DarkLabel { Height = 24, AutoEllipsis = true, ForeColor = DarkUi.Muted };
    private readonly HashSet<(long Start, long End, bool Marked)> _known = [];
    private readonly List<CauseSample> _samples = [];
    private List<ServiceMessage> _live = [];
    private bool _loaded;
    private bool _loading;
    private bool _complete = true;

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
        Controls.Add(_list);
        Controls.Add(_status);
        _list.Activated += cause => CauseChosen?.Invoke(cause.Name);
        ResumeLayout(performLayout: true);
    }

    /// <summary>Keeps the footer with the visible ranking rather than reserving an empty row above it.</summary>
    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        if (_list is null || _status is null) return;
        int height = Math.Max(0, ClientSize.Height - _status.Height);
        _list.FitRows(ClientSize.Width, height);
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
        if (!_loaded) { Merge(_live); Rebuild(); }
        string? directory = IncidentLog.FindDirectory(_live);
        Task.Run<(List<ServiceMessage> Incidents, bool Complete)>(() => directory is null ? (new List<ServiceMessage>(), false) : IncidentLog.Load(directory)).ContinueWith(task =>
        {
            if (task.IsFaulted) TrayLog.Write($"incident log failed: {task.Exception?.GetBaseException().Message}");
            var (saved, complete) = task.IsCompletedSuccessfully ? task.Result : (new List<ServiceMessage>(), false);
            if (IsDisposed || !IsHandleCreated) return;
            BeginInvoke(() =>
            {
                _loading = false;
                _loaded = true;
                _complete = complete;
                Merge(saved);
                Merge(_live);
                Rebuild();
            });
        }, TaskScheduler.Default);
    }

    /// <summary>Adds incidents not yet counted, keyed like the collector's replay so a replayed incident is never counted twice.</summary>
    private bool Merge(IEnumerable<ServiceMessage> incidents)
    {
        bool added = false;
        foreach (ServiceMessage incident in incidents)
        {
            if (!_known.Add((incident.Start, incident.End, incident.Marked))) continue;
            if (CauseRanking.Sample(incident) is { } sample) _samples.Add(sample);
            added = true;
        }
        return added;
    }

    /// <summary>Re-ranks and states the history covered, or why there is nothing to rank.</summary>
    private void Rebuild()
    {
        _list.SetItems(CauseRanking.Rank(_samples));
        PerformLayout();
        _status.Text = _samples.Count == 0 ? _loaded ? "No causes yet" : "Loading..."
            : $"{_samples.Count} {(_samples.Count == 1 ? "incident" : "incidents")} since {IncidentPresentation.When(_samples.Min(s => s.Start))}"
              + (_loaded && !_complete ? " / saved log unavailable" : "");
    }

    /// <summary>Moves keyboard focus to the ranked list.</summary>
    public void FocusList() => _list.Focus();
}
