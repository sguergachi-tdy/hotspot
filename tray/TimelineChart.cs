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
    private readonly int _worst;
    private readonly Font _meta = DarkUi.Mono(DarkUi.MetaPt);
    private const int HelpDurationMs = 12000;
    private const int HelpWidth = 320;
    private const TextFormatFlags HelpBaseFlags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;
    private const TextFormatFlags HelpTextFlags = HelpBaseFlags | TextFormatFlags.WordBreak;
    private const TextFormatFlags HelpLabelFlags = HelpBaseFlags | TextFormatFlags.SingleLine;
    private readonly ToolTip _tip = new() { ShowAlways = true, OwnerDraw = true };
    private int _helpRow = -1;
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
        SignalMetric.AppWake, SignalMetric.CriticalWake, SignalMetric.GpuMemory, SignalMetric.KernelRam,
        SignalMetric.ThreadSwitches, SignalMetric.PendingWrites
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
        s.ContextSwitchesPerSec >= 0 || s.ModifiedPagesMb >= 0);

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
            m == SignalMetric.Disk && resource == SignalMetric.PendingWrites ||
            m == SignalMetric.Paging && resource == SignalMetric.PageTraffic ? resource : m).ToArray();
        _worst = Enumerable.Range(0, _seconds.Count)
            .Where(i => _seconds[i].Time >= incident.Start && _seconds[i].Time <= incident.End)
            .OrderByDescending(i => _seconds[i].Stall)
            .ThenByDescending(i => _seconds[i].Health == "bad")
            .ThenByDescending(i => Math.Max(_seconds[i].NormalLateMs, _seconds[i].RtLateMs))
            .DefaultIfEmpty(0).First();
        BackColor = DarkUi.Background;
        Font = _meta;
        TabStop = true;
        AccessibleName = "Incident timeline";
        AccessibleRole = AccessibleRole.Chart;
        AccessibleDescription = "Saved peaks. Hover to inspect; click to pin; arrows move one sample; Escape returns to peaks. " + MetricHelp();
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
        _tip.Popup += (_, e) =>
        {
            if (_helpRow < 0) return;
            int width = Scale(HelpWidth);
            using var bold = new Font(Font, FontStyle.Bold);
            var layout = LayoutHelp(_metrics[_helpRow], width, bold);
            e.ToolTipSize = new Size(width, Math.Max(layout.Prefix.Bottom, layout.Reading.Bottom) + layout.Title.Top);
        };
        _tip.Draw += (_, e) =>
        {
            if (_helpRow < 0) return;
            SignalMetric metric = _metrics[_helpRow];
            using var bold = new Font(Font, FontStyle.Bold);
            var layout = LayoutHelp(metric, e.Bounds.Width, bold);
            e.Graphics.Clear(DarkUi.Background);
            using var border = new Pen(DarkUi.Border);
            e.Graphics.DrawRectangle(border, 0, 0, e.Bounds.Width - 1, e.Bounds.Height - 1);
            DarkUi.Write(e.Graphics, metric.Label, Font, layout.Title, DarkUi.Accent);
            TextRenderer.DrawText(e.Graphics, metric.Definition, Font, layout.Definition, DarkUi.Text, HelpTextFlags);
            TextRenderer.DrawText(e.Graphics, SignalMetric.HighReadingLabel, bold, layout.Prefix, DarkUi.Text, HelpLabelFlags);
            TextRenderer.DrawText(e.Graphics, metric.HighReading, Font, layout.Reading, DarkUi.Text, HelpTextFlags);
        };
        _ageTimer.Tick += (_, _) => RefreshAge();
        _ageTimer.Start();
    }

    /// <summary>Switches graph sets without losing the inspected second or pinned selection.</summary>
    public bool ToggleSignalGroup()
    {
        _metrics = _metrics == MoreMetrics ? _mainMetrics : MoreMetrics;
        _tip.Hide(this);
        _helpRow = -1;
        UpdateAccessibleDescription();
        Invalidate();
        return _metrics == MoreMetrics;
    }

    /// <summary>Measures the same bounds for the popup and its mixed-weight text.</summary>
    private (Rectangle Title, Rectangle Definition, Rectangle Prefix, Rectangle Reading) LayoutHelp(SignalMetric metric, int width, Font bold)
    {
        int padding = Scale(DarkUi.ItemGap * 2);
        int textWidth = width - 2 * padding;
        int lineHeight = DarkUi.LineHeight(Font, DeviceDpi);
        var title = new Rectangle(padding, padding, textWidth, lineHeight);
        Rectangle Paragraph(string text, int x, int y, int availableWidth) => new(x, y, availableWidth,
            TextRenderer.MeasureText(text, Font, new Size(availableWidth, int.MaxValue), HelpTextFlags).Height);
        Rectangle definition = Paragraph(metric.Definition, padding, title.Bottom, textWidth);
        Size prefixSize = TextRenderer.MeasureText(SignalMetric.HighReadingLabel + " ", bold, Size.Empty, HelpLabelFlags);
        var prefix = new Rectangle(new Point(padding, definition.Bottom + lineHeight), prefixSize);
        Rectangle reading = Paragraph(metric.HighReading, prefix.Right, prefix.Top, textWidth - prefix.Width);
        return (title, definition, prefix, reading);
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
        string resource = IncidentPresentation.Resource(SelectedSample ?? _incident).Label;
        float rowHeight = plot.Height / (float)_metrics.Length;
        for (int i = 0; i < _metrics.Length; i++)
        {
            SignalMetric metric = _metrics[i];
            int y = plot.Top + (int)(i * rowHeight);
            var row = new Rectangle(plot.Left, y + Scale(8), plot.Width, Math.Max(1, (int)rowHeight - Scale(16)));
            double top = SignalPlot.ScaleTop(_seconds, metric);
            double value = _hover >= 0 ? metric.Value(_seconds[_hover])
                : metric.Worst(_seconds);
            Color color = metric.Label == resource || metric.Label == "App wake" && _incident.Stall ? DarkUi.Accent : DarkUi.Muted;
            int iconSize = Scale(12);
            int iconY = y + ((int)rowHeight - iconSize) / 2;
            using (var icon = new Pen(DarkUi.Muted))
                g.DrawEllipse(icon, 0, iconY, iconSize, iconSize);
            DarkUi.Write(g, "i", Font, new Rectangle(0, y, iconSize, (int)rowHeight), DarkUi.Muted, TextFormatFlags.HorizontalCenter);
            DarkUi.Write(g, metric.Label, Font, new Rectangle(Scale(18), y, plot.Left - Scale(26), (int)rowHeight), DarkUi.Muted);
            DarkUi.Write(g, double.IsFinite(value) ? metric.Format(value) : "n/a", Font,
                new Rectangle(plot.Right + Scale(8), y, Scale(72), (int)rowHeight), _hover >= 0 ? DarkUi.Accent : double.IsFinite(value) ? DarkUi.Text : DarkUi.Muted, TextFormatFlags.Right);
            SignalPlot.Draw(g, _seconds, metric, row, top, color, _hover);
            DarkUi.Write(g, $"0-{metric.Format(top)}", Font, new Rectangle(plot.Right + Scale(88), y, Scale(96), (int)rowHeight), DarkUi.Muted, TextFormatFlags.Right);
        }
        if (_hover >= 0)
        {
            using var cursor = new Pen(DarkUi.Accent);
            int x = SignalPlot.X(_seconds[_hover].Time, _seconds, plot);
            g.DrawLine(cursor, x, plot.Top, x, plot.Bottom);
        }
        string first = IncidentPresentation.When(_seconds[0].Time);
        string last = IncidentPresentation.When(_seconds[^1].Time);
        DarkUi.Write(g, first, Font, new Rectangle(plot.Left, plot.Bottom + Scale(8), plot.Width / 2, Scale(24)), DarkUi.Muted);
        DarkUi.Write(g, last, Font, new Rectangle(plot.Left + plot.Width / 2, plot.Bottom + Scale(8), plot.Width / 2, Scale(24)), DarkUi.Muted, TextFormatFlags.Right);
    }

    /// <summary>How long ago the inspected second happened, or the incident started while showing peaks.</summary>
    private string FocusAge() =>
        IncidentPresentation.ExactAge(_hover >= 0 ? _seconds[_hover].Time : _incident.Start, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    /// <summary>Repaints only the age line, and only when its text has changed, so an open report never shows a stale age.</summary>
    private void RefreshAge()
    {
        if (_error is not null || _seconds.Count == 0 || FocusAge() == _paintedAge) return;
        int line = DarkUi.LineHeight(Font, DeviceDpi);
        Invalidate(new Rectangle(0, line, Width, line));
    }

    /// <summary>Leaves the two measured header lines (time, then age), the time axis, and the label, value, and explicit range without any native scroll chrome.</summary>
    private Rectangle PlotBounds()
    {
        int step = Math.Max(1, Scale(DarkUi.Grid));
        int header = 2 * DarkUi.LineHeight(Font, DeviceDpi);
        int row = Math.Max(Scale(24), (Height - header - Scale(32)) / _metrics.Length / step * step);
        return new Rectangle(Scale(144), header, Width - Scale(328), row * _metrics.Length);
    }

    /// <summary>Finds the label under the pointer using the same row geometry as the chart.</summary>
    private int HelpRowAt(Point point)
    {
        Rectangle plot = PlotBounds();
        if (_error is not null || plot.Width <= 0 || plot.Height <= 0 ||
            point.X < 0 || point.X >= plot.Left || point.Y < plot.Top || point.Y >= plot.Bottom) return -1;
        return (int)((point.Y - plot.Top) / (plot.Height / (float)_metrics.Length));
    }

    /// <summary>Provides the same signal explanations to screen readers.</summary>
    private string MetricHelp() => string.Join(" ", _metrics.Select(m => $"{m.Label}: {m.Help}"));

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

    /// <summary>Keyboard inspection begins at the worst second, with lateness breaking equal-health ties.</summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Escape) { ShowPeaks(); e.Handled = true; return; }
        if (_seconds.Count == 0) return;
        int current = _hover >= 0 ? _hover : _worst;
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
        int row = HelpRowAt(e.Location);
        if (row != _helpRow)
        {
            _tip.Hide(this);
            _helpRow = row;
            if (row >= 0) _tip.Show(_metrics[row].Help, this, new Point(Scale(18), e.Y + Scale(16)), HelpDurationMs);
        }
        if (!_pinned) SelectSecond(IndexAt(e.Location), false);
    }
    /// <summary>Unpinned inspection returns to the incident overview on leaving the chart.</summary>
    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _tip.Hide(this);
        _helpRow = -1;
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
            : "Independent saved peaks, including lead-in. Each row has its own labeled scale. Gaps are not measured.";
        AccessibleDescription += " " + MetricHelp();
        AccessibilityNotifyClients(AccessibleEvents.DescriptionChange, -1);
    }

    /// <summary>Releases the chart's metadata typeface.</summary>
    protected override void Dispose(bool disposing) { base.Dispose(disposing); if (disposing) { _tip.Dispose(); _ageTimer.Dispose(); _meta.Dispose(); } }

    /// <summary>Resizes all aligned rows together.</summary>
    protected override void OnResize(EventArgs e) { base.OnResize(e); Invalidate(); }
    /// <summary>Scales chart geometry for the current monitor.</summary>
    private int Scale(int value) => (int)Math.Round(value * DeviceDpi / 96.0);
}

/// <summary>Shared honest line drawing for the report and compact live sparklines.</summary>
internal static class SignalPlot
{
    private const long MaxConnectedGapMs = 1500;

    /// <summary>A real-time axis preserves gaps and never spaces missing seconds as adjacent observations.</summary>
    public static int X(long time, IReadOnlyList<ServiceMessage> samples, Rectangle plot) =>
        samples.Count <= 1 ? plot.Left + plot.Width / 2
        : plot.Left + (int)Math.Round(Math.Clamp((time - samples[0].Time) / (double)(samples[^1].Time - samples[0].Time), 0, 1) * plot.Width);

    /// <summary>A stable floor prevents ordinary noise from being exaggerated; every report range is labeled.</summary>
    public static double ScaleTop(IReadOnlyList<ServiceMessage> samples, SignalMetric metric) =>
        Math.Max(metric.Floor, samples.Select(metric.Value).Where(double.IsFinite).DefaultIfEmpty(0).Max());

    /// <summary>Draws a thin trace, one salient point, and disconnected observations without false continuity.</summary>
    public static void Draw(Graphics g, IReadOnlyList<ServiceMessage> samples, SignalMetric metric, Rectangle plot, double top, Color color, int focus = -1)
    {
        if (samples.Count == 0 || plot.Width <= 0 || plot.Height <= 0) return;
        using var pen = new Pen(color, Math.Max(1, g.DpiX / 96f));
        using var dot = new SolidBrush(color);
        double[] values = samples.Select(metric.Value).ToArray();
        PointF Point(int i) => new(X(samples[i].Time, samples, plot),
            (float)(plot.Bottom - Math.Clamp(values[i] / top, 0, 1) * plot.Height));
        int peak = -1;
        for (int i = 0; i < samples.Count; i++)
        {
            if (!double.IsFinite(values[i])) continue;
            if (peak < 0 || values[i] > values[peak]) peak = i;
            bool before = i > 0 && double.IsFinite(values[i - 1]) && samples[i].Time - samples[i - 1].Time <= MaxConnectedGapMs;
            bool after = i + 1 < samples.Count && double.IsFinite(values[i + 1]) && samples[i + 1].Time - samples[i].Time <= MaxConnectedGapMs;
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
                using var ring = new SolidBrush(DarkUi.Background);
                using var selected = new SolidBrush(DarkUi.Accent);
                g.FillEllipse(ring, p.X - 4, p.Y - 4, 8, 8);
                g.FillEllipse(selected, p.X - 2.5f, p.Y - 2.5f, 5, 5);
            }
            else g.FillEllipse(dot, p.X - 2, p.Y - 2, 4, 4);
        }
    }
}

/// <summary>Number and recent trend in one compact row, rather than a disconnected KPI tile.</summary>
internal sealed class Sparkline : Control
{
    private IReadOnlyList<ServiceMessage> _samples = [];
    private SignalMetric _metric = SignalMetric.AppWake;

    /// <summary>Initializes a dark, flicker-free inline graph.</summary>
    public Sparkline()
    {
        Height = 48;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
        AccessibleRole = AccessibleRole.Chart;
    }

    /// <summary>Updates the same bounded live observations used by the adjacent diagnosis.</summary>
    public void UpdateSignal(IReadOnlyList<ServiceMessage> samples, SignalMetric metric)
    {
        _samples = samples;
        _metric = metric;
        AccessibleName = metric.Label;
        AccessibleDescription = samples.Count == 0 ? "Not measured"
            : $"{metric.Label}: {(double.IsFinite(metric.Value(samples[^1])) ? metric.Format(metric.Value(samples[^1])) : "not measured")}. Last minute.";
        Invalidate();
    }

    /// <summary>Labels the latest value directly; zero, missing, and time gaps remain distinct. Padding is spacing, not plot area.</summary>
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        double value = _samples.Count == 0 ? double.NaN : _metric.Value(_samples[^1]);
        int labelWidth = (int)Math.Round(144 * DeviceDpi / 96.0);
        double top = SignalPlot.ScaleTop(_samples, _metric);
        int y = Padding.Top, height = Math.Max(0, Height - Padding.Vertical);
        DarkUi.Write(e.Graphics, _metric.Label, Font, new Rectangle(0, y, labelWidth, height / 2), DarkUi.Muted);
        DarkUi.Write(e.Graphics, $"0-{_metric.Format(top)}", Font, new Rectangle(0, y + height / 2, labelWidth, height / 2), DarkUi.Muted);
        int valueWidth = (int)Math.Round(72 * DeviceDpi / 96.0);
        int gap = (int)Math.Round(DarkUi.Grid * DeviceDpi / 96.0);
        var plot = new Rectangle(labelWidth, y + gap, Width - labelWidth - valueWidth - gap, Math.Max(1, height - 2 * gap));
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        SignalPlot.Draw(e.Graphics, _samples, _metric, plot, top, DarkUi.Accent);
        DarkUi.Write(e.Graphics, double.IsFinite(value) ? _metric.Format(value) : "n/a", Font,
            new Rectangle(Width - valueWidth, y, valueWidth, height), DarkUi.Text, TextFormatFlags.Right);
    }
}
