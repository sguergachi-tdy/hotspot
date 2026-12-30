using System.Drawing.Drawing2D;

namespace Hotspot.Tray;

/// <summary>Elapsed-time small multiples with direct labels, honest gaps, and synchronized inspection.</summary>
internal sealed class TimelineChart : Control
{
    private readonly ServiceMessage _incident;
    private readonly List<ServiceMessage> _seconds;
    private readonly string? _error;
    private readonly SignalMetric[] _mainMetrics;
    private SignalMetric[] _metrics;
    private readonly int _diagnosis;
    private readonly Font _meta = DarkUi.Mono(DarkUi.MetaPt);
    /// <summary>The age counts whole seconds, so it is rechecked once a second.</summary>
    private const int AgeRefreshMs = 1_000;
    private readonly System.Windows.Forms.Timer _ageTimer = new() { Interval = AgeRefreshMs };
    private string _paintedAge = "";
    private int _hover = -1;
    private bool _pinned;

    /// <summary>Ten main lanes; a finding can substitute a more relevant metric without mixing units.</summary>
    private static readonly SignalMetric[] AllMetrics =
    [
        SignalMetric.AppWake, SignalMetric.CriticalWake, SignalMetric.Cpu, SignalMetric.CpuClock, SignalMetric.Gpu, SignalMetric.DpcIsr,
        SignalMetric.Memory, SignalMetric.Paging, SignalMetric.CoreInterrupts, SignalMetric.Disk
    ];
    private static readonly SignalMetric[] MoreMetrics =
    [
        SignalMetric.GpuMemory, SignalMetric.KernelRam, SignalMetric.ThreadSwitches,
        SignalMetric.PendingWrites, SignalMetric.DriveFree
    ];

    /// <summary>Raised when evidence and the selected second must change together.</summary>
    public event Action? SelectionChanged;
    /// <summary>Null denotes the incident overview with independent peaks, not simultaneous values.</summary>
    public ServiceMessage? SelectedSample => _hover >= 0 ? _seconds[_hover] : null;
    /// <summary>A recoverable file error displayed inside the report rather than a modal dialog.</summary>
    public string? Error => _error;
    /// <summary>Every saved second in time order, as loaded once from the timeline file.</summary>
    public IReadOnlyList<ServiceMessage> Seconds => _seconds;
    /// <summary>Older captures without any of the expanded metrics have nothing to switch to.</summary>
    public bool HasMoreSignals => _seconds.Any(s => double.IsFinite(SignalMetric.GpuMemory.Value(s)) || s.NonpagedPoolMb >= 0 ||
        s.ContextSwitchesPerSec >= 0 || s.ModifiedPagesMb >= 0 || double.IsFinite(SignalMetric.DriveFree.Value(s)));
    /// <summary>Width of the label column, for controls placed beneath metric names rather than beneath plots.</summary>
    public int LabelColumnWidth => PlotBounds().Left;
    /// <summary>Bottom of the final metric row, before the time axis.</summary>
    public int MetricsBottom => PlotBounds().Bottom;

    /// <summary>Loads once, orders actual timestamps, and highlights the finding's signal without hiding other evidence.</summary>
    public TimelineChart(ServiceMessage incident)
    {
        _incident = incident;
        _seconds = ReadTimeline(incident.Timeline, out _error);
        SignalMetric resource = IncidentPresentation.Resource(incident);
        _metrics = _mainMetrics = AllMetrics.Select(m =>
            m == SignalMetric.Memory && (resource == SignalMetric.Commit || resource == SignalMetric.KernelRam) ||
            m == SignalMetric.Cpu && (resource == SignalMetric.CoreCpu || resource == SignalMetric.CpuQueue ||
                resource == SignalMetric.EfficiencyCores || resource == SignalMetric.ThreadSwitches) ||
            m == SignalMetric.CpuClock && resource == SignalMetric.CpuLimit ||
            m == SignalMetric.Gpu && resource == SignalMetric.GpuMemory ||
            m == SignalMetric.Disk && (resource == SignalMetric.PendingWrites || resource == SignalMetric.DriveFree) ||
            m == SignalMetric.Paging && resource == SignalMetric.PageTraffic ? resource : m).ToArray();
        _diagnosis = FindDiagnosisIndex();
        BackColor = DarkUi.Background;
        Font = _meta;
        TabStop = true;
        AccessibleName = "Incident timeline";
        AccessibleRole = AccessibleRole.Chart;
        AccessibleDescription = "Saved peaks. " +
            (_seconds.Count > 0 ? $"The playhead marks the diagnosis at {IncidentPresentation.When(_seconds[_diagnosis].Time)}. " : "") +
            "Hover to inspect; click to pin; arrows move one sample; Escape returns to peaks. " + MetricHelp();
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
        _ageTimer.Tick += (_, _) => RefreshAge();
        _ageTimer.Start();
    }

    /// <summary>Switches graph sets without losing the inspected second or pinned selection.</summary>
    public bool ToggleSignalGroup()
    {
        _metrics = _metrics == MoreMetrics ? _mainMetrics : MoreMetrics;
        UpdateAccessibleDescription();
        Invalidate();
        return _metrics == MoreMetrics;
    }

    /// <summary>Reads saved samples, retaining gaps and missing values instead of filling them with healthy data.</summary>
    private static List<ServiceMessage> ReadTimeline(string path, out string? error)
    {
        error = null;
        if (string.IsNullOrEmpty(path)) { error = "No timeline saved."; return []; }
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var seconds = new List<ServiceMessage>();
            while (reader.ReadLine() is { } line)
                if (ServiceConnection.Parse(line) is { Type: "sample" } sample) seconds.Add(sample);
            if (seconds.Count == 0) error = "No samples in this timeline.";
            return seconds.OrderBy(s => s.Time).DistinctBy(s => s.Time).ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            TrayLog.Write($"open timeline failed: {e.Message}");
            error = "Timeline unavailable. Older files may have expired.";
            return [];
        }
    }

    /// <summary>Finds the saved second whose findings became the incident diagnosis.</summary>
    private int FindDiagnosisIndex()
    {
        if (_seconds.Count == 0) return 0;
        if (_incident.Findings.Count > 0)
        {
            int match = Enumerable.Range(0, _seconds.Count)
                .Where(i => _seconds[i].Time >= _incident.Start && _seconds[i].Time <= _incident.End)
                .FirstOrDefault(i => SameFindings(_seconds[i].Findings, _incident.Findings), -1);
            if (match >= 0) return match;
        }

        return Enumerable.Range(0, _seconds.Count)
            .Where(i => _seconds[i].Time >= _incident.Start && _seconds[i].Time <= _incident.End)
            .OrderByDescending(i => _seconds[i].Stall)
            .ThenByDescending(i => _seconds[i].Health == "bad")
            .ThenByDescending(i => Math.Max(_seconds[i].NormalLateMs, _seconds[i].RtLateMs))
            .DefaultIfEmpty(Enumerable.Range(0, _seconds.Count)
                .MinBy(i => Math.Abs(_seconds[i].Time - _incident.Start))).First();
    }

    /// <summary>Compares the complete serialized finding identity without relying on object references.</summary>
    private static bool SameFindings(List<FindingRow> left, List<FindingRow> right) =>
        left.Count == right.Count && left.Zip(right).All(pair =>
            pair.First.Category == pair.Second.Category &&
            pair.First.Culprit == pair.Second.Culprit &&
            pair.First.Detail == pair.Second.Detail &&
            pair.First.Severity == pair.Second.Severity &&
            pair.First.Pid == pair.Second.Pid &&
            pair.First.Created == pair.Second.Created &&
            pair.First.ProcessIoSharePercent == pair.Second.ProcessIoSharePercent);

    /// <summary>Uses the shared time axis; rows are aligned but each scale is explicitly labeled.</summary>
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (_error is not null) { DarkUi.Write(e.Graphics, _error, Font, ClientRectangle, DarkUi.Muted); return; }
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        Rectangle plot = PlotBounds();
        if (plot.Width <= 0 || plot.Height <= 0) return;
        string focus = _hover >= 0 ? $"{IncidentPresentation.When(_seconds[_hover].Time)}{(_pinned ? " / pinned (click to release)" : "")}" : "Saved peaks";
        int line = DarkUi.LineHeight(Font, DeviceDpi);
        DarkUi.Write(g, focus, Font, new Rectangle(0, 0, Width, line), _hover >= 0 ? DarkUi.Accent : DarkUi.Muted);
        _paintedAge = FocusAge();
        DarkUi.Write(g, _paintedAge, Font, new Rectangle(0, line, Width, line), DarkUi.Muted);
        int left = SignalPlot.X(_incident.Start, _seconds, plot);
        int right = SignalPlot.X(_incident.End, _seconds, plot);
        if (_incident.End >= _seconds[0].Time && _incident.Start <= _seconds[^1].Time)
        {
            using var shade = new SolidBrush(DarkUi.Surface);
            g.FillRectangle(shade, Math.Max(plot.Left, left), plot.Top,
                Math.Max(1, Math.Min(plot.Right, right) - Math.Max(plot.Left, left)), plot.Height);
        }
        string? resource = SelectedSample is { } sample ? IncidentPresentation.Resource(sample).Label
            : _incident.Freeze.Length == 0 ? IncidentPresentation.Resource(_incident).Label : null;
        float rowHeight = plot.Height / (float)_metrics.Length;
        for (int i = 0; i < _metrics.Length; i++)
        {
            SignalMetric metric = _metrics[i];
            int y = plot.Top + (int)(i * rowHeight);
            var row = new Rectangle(plot.Left, y + Scale(8), plot.Width, Math.Max(1, (int)rowHeight - Scale(16)));
            double top = SignalPlot.ScaleTop(_seconds, metric);
            double value = _hover >= 0 ? metric.Value(_seconds[_hover])
                : metric.Worst(_seconds);
            Color color = metric.Label == resource || metric.Label == "App wake" && _incident.Stall && _incident.Freeze.Length == 0
                ? DarkUi.Accent : DarkUi.Muted;
            DarkUi.Write(g, metric.Label, Font, new Rectangle(0, y, plot.Left - Scale(8), (int)rowHeight), DarkUi.Muted);
            DarkUi.Write(g, double.IsFinite(value) ? metric.Format(value) : "n/a", Font,
                new Rectangle(plot.Right + Scale(8), y, Scale(72), (int)rowHeight), _hover >= 0 ? DarkUi.Accent : double.IsFinite(value) ? DarkUi.Text : DarkUi.Muted, TextFormatFlags.Right);
            DarkUi.Write(g, $"0-{metric.Format(top)}", Font, new Rectangle(plot.Right + Scale(88), y, Scale(96), (int)rowHeight), DarkUi.Muted, TextFormatFlags.Right);
            SignalPlot.Draw(g, _seconds, metric, row, top, color, _hover);
        }
        if (_hover >= 0)
        {
            using var cursor = new Pen(DarkUi.Accent);
            int x = SignalPlot.X(_seconds[_hover].Time, _seconds, plot);
            g.DrawLine(cursor, x, plot.Top, x, plot.Bottom);
        }
        else if (_diagnosis >= 0 && _diagnosis < _seconds.Count)
        {
            using var playhead = new Pen(DarkUi.Accent);
            g.SmoothingMode = SmoothingMode.None;
            int x = SignalPlot.X(_seconds[_diagnosis].Time, _seconds, plot);
            g.DrawLine(playhead, x, plot.Top, x, plot.Bottom);
        }
        string first = IncidentPresentation.When(_seconds[0].Time);
        string last = IncidentPresentation.When(_seconds[^1].Time);
        DarkUi.Write(g, first, Font, new Rectangle(plot.Left, plot.Bottom + Scale(8), plot.Width / 2, Scale(24)), DarkUi.Muted);
        DarkUi.Write(g, last, Font, new Rectangle(plot.Left + plot.Width / 2, plot.Bottom + Scale(8), plot.Width / 2, Scale(24)), DarkUi.Muted, TextFormatFlags.Right);
    }

    /// <summary>How long ago the inspected second or the diagnosed second happened.</summary>
    private string FocusAge() =>
        IncidentPresentation.ExactAge(_hover >= 0 ? _seconds[_hover].Time : _seconds[_diagnosis].Time,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    /// <summary>Repaints only the age line, and only when its text has changed, so an open report never shows a stale age.</summary>
    private void RefreshAge()
    {
        if (_error is not null || _seconds.Count == 0 || FocusAge() == _paintedAge) return;
        int line = DarkUi.LineHeight(Font, DeviceDpi);
        Invalidate(new Rectangle(0, line, Width, line));
    }

    /// <summary>Leaves the two measured header lines (time, then age), the time axis, labels, and reading without native scroll chrome.</summary>
    private Rectangle PlotBounds()
    {
        int step = Math.Max(1, Scale(DarkUi.Grid));
        int header = 2 * DarkUi.LineHeight(Font, DeviceDpi);
        int row = Math.Max(Scale(24), (Height - header - Scale(32)) / _metrics.Length / step * step);
        return new Rectangle(Scale(144), header, Width - Scale(328), row * _metrics.Length);
    }

    /// <summary>Provides the same signal explanations to screen readers.</summary>
    private string ScaleDescription(SignalMetric metric) => $"Scale: 0-{metric.Format(SignalPlot.ScaleTop(_seconds, metric))}";

    /// <summary>Includes each graph's actual plotted scale in its screen-reader help.</summary>
    private string MetricHelp() => string.Join(" ", _metrics.Select(m => $"{m.Label}: {m.Help}\n{ScaleDescription(m)}"));

    /// <summary>Finds the nearest real sample, but never invents a second inside a recording gap.</summary>
    private int IndexAt(Point p)
    {
        Rectangle plot = PlotBounds();
        if (_seconds.Count == 0 || !plot.Contains(p) || plot.Width <= 0) return -1;
        double time = _seconds[0].Time + (p.X - plot.Left) * (_seconds[^1].Time - _seconds[0].Time) / (double)plot.Width;
        return Enumerable.Range(0, _seconds.Count).MinBy(i => Math.Abs(_seconds[i].Time - time));
    }

    /// <summary>Reserves chart navigation and Escape while leaving Tab available to reach other actions.</summary>
    protected override bool IsInputKey(Keys keyData) =>
        (keyData & Keys.KeyCode) is Keys.Left or Keys.Right or Keys.Home or Keys.End or Keys.Escape || base.IsInputKey(keyData);

    /// <summary>Keyboard inspection begins at the second that supplied the incident diagnosis.</summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Escape) { ShowPeaks(); e.Handled = true; return; }
        if (_seconds.Count == 0) return;
        int current = _hover >= 0 ? _hover : _diagnosis;
        int next = e.KeyCode switch
        {
            Keys.Left => Math.Max(0, current - 1), Keys.Right => Math.Min(_seconds.Count - 1, current + 1),
            Keys.Home => 0, Keys.End => _seconds.Count - 1, _ => -1
        };
        if (next < 0) return;
        SelectSecond(next, true);
        e.Handled = true;
    }

    /// <summary>Hover and diagnosis always refer to the same timestamp.</summary>
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!_pinned) SelectSecond(IndexAt(e.Location), false);
    }
    /// <summary>Unpinned inspection returns to the incident overview on leaving the chart.</summary>
    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (!_pinned) ShowPeaks();
    }
    /// <summary>Click pins a real sample so the report can be read or copied without losing focus.</summary>
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        int index = IndexAt(e.Location);
        if (e.Button != MouseButtons.Left || index < 0) return;
        Focus();
        if (_pinned && index == _hover) ShowPeaks();
        else SelectSecond(index, true);
    }
    /// <summary>Clears pinned inspection and restores independent saved peaks.</summary>
    private void ShowPeaks() => SelectSecond(-1, false);

    /// <summary>Publishes accessible evidence whenever pointer or keyboard selection changes.</summary>
    private void SelectSecond(int index, bool pinned)
    {
        if (_hover == index && _pinned == pinned) return;
        _hover = index;
        _pinned = pinned;
        UpdateAccessibleDescription();
        SelectionChanged?.Invoke();
        Invalidate();
        Update();
    }

    /// <summary>Describes the visible graph set and the current inspection to assistive technology.</summary>
    private void UpdateAccessibleDescription()
    {
        AccessibleDescription = SelectedSample is { } sample
            ? $"{IncidentPresentation.When(sample.Time)}. {IncidentPresentation.Evidence(sample)}. " +
              string.Join(". ", _metrics.Select(m => $"{m.Label}: {(double.IsFinite(m.Value(sample)) ? m.Format(m.Value(sample)) : "not measured")}"))
            : $"Independent saved peaks, including lead-in. The playhead marks the diagnosis at {IncidentPresentation.When(_seconds[_diagnosis].Time)}. " +
              "Each row has its own labeled scale. Gaps are not measured.";
        AccessibleDescription += " " + MetricHelp();
        AccessibilityNotifyClients(AccessibleEvents.DescriptionChange, -1);
    }

    /// <summary>Releases the chart's metadata typeface.</summary>
    protected override void Dispose(bool disposing) { base.Dispose(disposing); if (disposing) { _ageTimer.Dispose(); _meta.Dispose(); } }

    /// <summary>Resizes all aligned rows together.</summary>
    protected override void OnResize(EventArgs e) { base.OnResize(e); Invalidate(); }
    /// <summary>Scales chart geometry for the current monitor.</summary>
    private int Scale(int value) => (int)Math.Round(value * DeviceDpi / 96.0);
}

/// <summary>Shared honest line drawing for the report and compact live sparklines.</summary>
internal static class SignalPlot
{
    private const long MaxConnectedGapMs = 1500;

    /// <summary>A gap breaks both the measured trace and a run of detected bottlenecks.</summary>
    public static bool AreAdjacent(ServiceMessage earlier, ServiceMessage later) => later.Time - earlier.Time <= MaxConnectedGapMs;

    /// <summary>A real-time axis preserves gaps and never spaces missing seconds as adjacent observations.</summary>
    public static int X(long time, IReadOnlyList<ServiceMessage> samples, Rectangle plot) =>
        samples.Count <= 1 ? plot.Left + plot.Width / 2
        : plot.Left + (int)Math.Round(Math.Clamp((time - samples[0].Time) / (double)(samples[^1].Time - samples[0].Time), 0, 1) * plot.Width);

    /// <summary>Finds the sample under the pointer without previewing a reading inside a recording gap.</summary>
    public static long? SampleTimeAt(int x, IReadOnlyList<ServiceMessage> samples, Rectangle plot)
    {
        if (samples.Count == 0 || plot.Width <= 0 || x < plot.Left || x > plot.Right) return null;
        double time = samples[0].Time + (x - plot.Left) / (double)plot.Width * (samples[^1].Time - samples[0].Time);
        long closest = samples.MinBy(s => Math.Abs(s.Time - time))!.Time;
        return Math.Abs(closest - time) <= MaxConnectedGapMs / 2 ? closest : null;
    }

    /// <summary>A stable floor prevents ordinary noise from being exaggerated; every report range is labeled.</summary>
    public static double ScaleTop(IReadOnlyList<ServiceMessage> samples, SignalMetric metric) =>
        Math.Max(metric.Floor, samples.Select(metric.Value).Where(double.IsFinite).DefaultIfEmpty(0).Max());

    /// <summary>Draws recorded readings and, in Live, dotted estimates between readings that bound a gap.</summary>
    public static void Draw(Graphics g, IReadOnlyList<ServiceMessage> samples, SignalMetric metric, Rectangle plot, double top, Color color,
        int focus = -1, bool outlineFocus = true, bool showGapEstimates = false)
    {
        if (samples.Count == 0 || plot.Width <= 0 || plot.Height <= 0) return;
        using var pen = new Pen(color, Math.Max(1, g.DpiX / 96f));
        using var dot = new SolidBrush(color);
        double[] values = samples.Select(metric.Value).ToArray();
        PointF Point(int i) => new(X(samples[i].Time, samples, plot),
            (float)(plot.Bottom - Math.Clamp(values[i] / top, 0, 1) * plot.Height));
        if (showGapEstimates)
        {
            using var estimate = new Pen(DarkUi.Muted, pen.Width) { DashPattern = [1, 3] };
            int previous = -1;
            for (int i = 0; i < samples.Count; i++)
            {
                if (!double.IsFinite(values[i])) continue;
                if (previous >= 0 && (previous != i - 1 || !AreAdjacent(samples[previous], samples[i])))
                    g.DrawLine(estimate, Point(previous), Point(i));
                previous = i;
            }
        }
        int peak = -1;
        for (int i = 0; i < samples.Count; i++)
        {
            if (!double.IsFinite(values[i])) continue;
            if (peak < 0 || values[i] > values[peak]) peak = i;
            bool before = i > 0 && double.IsFinite(values[i - 1]) && AreAdjacent(samples[i - 1], samples[i]);
            bool after = i + 1 < samples.Count && double.IsFinite(values[i + 1]) && AreAdjacent(samples[i], samples[i + 1]);
            if (before) g.DrawLine(pen, Point(i - 1), Point(i));
            if (!before && !after)
            {
                PointF p = Point(i);
                g.FillEllipse(dot, p.X - 1.5f, p.Y - 1.5f, 3, 3);
            }
        }
        int highlight = focus >= 0 ? focus : peak;
        if (highlight >= 0 && double.IsFinite(values[highlight]))
        {
            PointF p = Point(highlight);
            if (focus >= 0)
            {
                if (outlineFocus)
                {
                    using var ring = new SolidBrush(DarkUi.Background);
                    g.FillEllipse(ring, p.X - 4, p.Y - 4, 8, 8);
                }
                using var selected = new SolidBrush(DarkUi.Accent);
                g.FillEllipse(selected, p.X - 2.5f, p.Y - 2.5f, 5, 5);
            }
            else g.FillEllipse(dot, p.X - 2, p.Y - 2, 4, 4);
        }
    }
}

/// <summary>The first and last recorded samples of one uninterrupted bottleneck.</summary>
internal readonly record struct BottleneckRun(long Start, long End);

/// <summary>Number and recent trend in one compact row, rather than a disconnected KPI tile.</summary>
internal sealed class Sparkline : Control
{
    private const double HighUsagePercent = 80;
    private const double CriticalUsagePercent = 98;
    private const double FullUsagePercent = 100;
    private const string GapHelp = "Dotted lines are estimates where no reading was recorded.";
    private readonly bool _startsPlayhead;
    private IReadOnlyList<ServiceMessage> _samples = [];
    private IReadOnlyList<BottleneckRun> _bottlenecks = [];
    private SignalMetric _metric = SignalMetric.Cpu;
    private int _selected = -1;

    /// <summary>Asks the flyout to step both graphs and the diagnosis by one sample.</summary>
    public event Action<int>? StepRequested;
    /// <summary>Previews the sample under the pointer until it leaves the graph.</summary>
    public event Action<long?>? PreviewRequested;
    /// <summary>Pins a sample on the bottleneck lane, or resumes Live when the requested time is null.</summary>
    public event Action<long?>? ReviewRequested;

    /// <summary>Initializes a graph that starts the shared playhead in the bottleneck lane or continues it from the row above.</summary>
    public Sparkline(bool startsPlayhead)
    {
        _startsPlayhead = startsPlayhead;
        Height = 48;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
        AccessibleRole = AccessibleRole.Chart;
    }

    /// <summary>Shows the current reading or the same recorded second as the diagnosis.</summary>
    public void UpdateSignal(IReadOnlyList<ServiceMessage> samples, SignalMetric metric, int selected, IReadOnlyList<BottleneckRun>? bottlenecks = null)
    {
        _samples = samples;
        _metric = metric;
        _selected = selected;
        _bottlenecks = bottlenecks ?? [];
        AccessibleName = metric.Label;
        double value = Reading();
        string time = selected < 0 ? "Live" : IncidentPresentation.When(samples[selected].Time);
        AccessibleDescription = samples.Count == 0 ? "Not measured"
            : $"{time}. {metric.Label}: {(double.IsFinite(value) ? metric.Format(value) : "not measured")}. " +
              $"{GapHelp} Hover or use arrow keys to review the last minute. Escape returns to Live.";
        Invalidate();
    }

    /// <summary>Looks up the inspected reading or the latest one without turning missing data into zero.</summary>
    private double Reading() => _samples.Count == 0 ? double.NaN : _metric.Value(_samples[_selected < 0 ? _samples.Count - 1 : _selected]);

    /// <summary>Labels the latest value directly; zero, missing, and time gaps remain distinct. Padding is spacing, not plot area.</summary>
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        double value = Reading();
        Rectangle plot = PlotBounds();
        int y = Padding.Top, height = Math.Max(0, Height - Padding.Vertical);
        DarkUi.Write(e.Graphics, _metric.Label, Font, new Rectangle(0, y, plot.Left, height), DarkUi.Muted);
        if (plot.Width > 0)
        {
            using var band = new SolidBrush(DarkUi.Surface);
            e.Graphics.FillRectangle(band, plot);
        }
        if (plot.Width > 0 && _samples.Count > 0)
        {
            bool reviewing = _selected >= 0;
            using var cursor = new SolidBrush(reviewing ? DarkUi.Muted : DarkUi.Border);
            int x = reviewing ? SignalPlot.X(_samples[_selected].Time, _samples, plot) : plot.Right;
            int startY = _startsPlayhead ? MarkerY(plot) : 0;
            e.Graphics.FillRectangle(cursor, x, startY, 1, ClientSize.Height - startY);
        }
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        SignalPlot.Draw(e.Graphics, _samples, _metric, plot, FullUsagePercent, DarkUi.Accent, _selected,
            outlineFocus: false, showGapEstimates: true);
        if (plot.Width > 0 && _bottlenecks.Count > 0)
        {
            int radius = DarkUi.Scale(2, DeviceDpi);
            int markerY = MarkerY(plot);
            using var dot = new SolidBrush(DarkUi.Accent);
            using var line = new Pen(DarkUi.Accent, 2 * radius) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            foreach (BottleneckRun run in _bottlenecks)
            {
                int startX = SignalPlot.X(run.Start, _samples, plot);
                int endX = SignalPlot.X(run.End, _samples, plot);
                if (startX == endX)
                    e.Graphics.FillEllipse(dot, startX - radius, markerY - radius, 2 * radius, 2 * radius);
                else
                    e.Graphics.DrawLine(line, startX, markerY, endX, markerY);
            }
        }
        int valueWidth = ValueWidth();
        bool measured = double.IsFinite(value);
        Color valueColor = !measured ? DarkUi.Muted
            : Math.Round(value, MidpointRounding.AwayFromZero) >= CriticalUsagePercent ? DarkUi.Danger
            : value > HighUsagePercent ? DarkUi.HighUsage : DarkUi.Muted;
        DarkUi.Write(e.Graphics, measured ? _metric.Format(value) : "n/a", Font,
            new Rectangle(Width - valueWidth, y, valueWidth, height), valueColor, TextFormatFlags.Right);
    }

    /// <summary>Reserves the same horizontal axis for the trace, cursor, and event dots.</summary>
    private Rectangle PlotBounds()
    {
        int gap = DarkUi.Scale(DarkUi.Grid, DeviceDpi);
        // Both Live rows start just after the wider Memory label.
        int left = TextRenderer.MeasureText(SignalMetric.Memory.Label, Font, Size.Empty, TextFormatFlags.NoPadding).Width + gap;
        return new Rectangle(left, Padding.Top + gap, Width - left - ValueWidth() - gap,
            Math.Max(1, Height - Padding.Vertical - 2 * gap));
    }

    /// <summary>Fits the widest percentage so the value sits close to the playhead.</summary>
    private int ValueWidth() => TextRenderer.MeasureText("100%", Font, Size.Empty, TextFormatFlags.NoPadding).Width;

    /// <summary>Centres the bottleneck lane between Last incident and the Memory band.</summary>
    private static int MarkerY(Rectangle plot) => plot.Top / 2;

    /// <summary>Picks the nearest mark, using the sample under the pointer along a sustained run.</summary>
    private long? MarkerAt(Point point)
    {
        if (_bottlenecks.Count == 0) return null;
        Rectangle plot = PlotBounds();
        int hitRadius = DarkUi.Scale(6, DeviceDpi);
        if (plot.Width <= 0 || Math.Abs(point.Y - MarkerY(plot)) > hitRadius) return null;
        long? closest = null;
        int bestDistance = hitRadius + 1;
        foreach (BottleneckRun run in _bottlenecks)
        {
            int startX = SignalPlot.X(run.Start, _samples, plot);
            int endX = SignalPlot.X(run.End, _samples, plot);
            int x = Math.Clamp(point.X, startX, endX);
            int distance = Math.Abs(point.X - x);
            if (distance >= bestDistance) continue;
            bestDistance = distance;
            closest = x == startX ? run.Start : x == endX ? run.End : SignalPlot.SampleTimeAt(x, _samples, plot);
            if (distance == 0) break;
        }
        return closest;
    }

    /// <summary>The full height of both graph rows, including their spacing, shares the same hover time axis.</summary>
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        long? marker = MarkerAt(e.Location);
        Rectangle plot = PlotBounds();
        long? sample = marker ?? SignalPlot.SampleTimeAt(e.X, _samples, plot);
        Cursor = marker.HasValue ? Cursors.Hand : sample.HasValue ? Cursors.Cross : Cursors.Default;
        PreviewRequested?.Invoke(sample);
    }

    /// <summary>Ends temporary inspection once the pointer leaves either graph.</summary>
    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        PreviewRequested?.Invoke(null);
    }

    /// <summary>Pins the recorded second under a bottleneck mark.</summary>
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        Focus();
        if (MarkerAt(e.Location) is long time) ReviewRequested?.Invoke(time);
    }

    /// <summary>Allows keyboard inspection without intercepting Tab navigation.</summary>
    protected override bool IsInputKey(Keys keyData) =>
        (keyData & Keys.KeyCode) is Keys.Left or Keys.Right or Keys.End or Keys.Escape || base.IsInputKey(keyData);

    /// <summary>Steps through real samples, or returns to current readings.</summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode is Keys.Left or Keys.Right)
            StepRequested?.Invoke(e.KeyCode == Keys.Left ? -1 : 1);
        else if (e.KeyCode is Keys.End or Keys.Escape)
            ReviewRequested?.Invoke(null);
        else return;
        e.Handled = true;
    }

    /// <inheritdoc />
    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }

    /// <inheritdoc />
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }
}
