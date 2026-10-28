using System.Drawing.Drawing2D;

namespace Hotspot.Tray;

/// <summary>
/// One incident's saved timeline: a per-second verdict strip and small multiples of the key signals
/// on a shared time axis (the incident itself shaded), then which processes were hot during it.
/// Hovering a second shows its values and verdict; otherwise the worst second is shown.
/// Custom-painted like the flyout, so it has no child controls.
/// </summary>
internal sealed class TimelineChart : Control
{
    private const int BasePadding = 16;
    private const int BaseLabelColumn = 140;
    private const int BaseValueColumn = 110;
    private const int BaseRowHeight = 48;
    private const int BaseRowGap = 8;
    private const int BaseStripHeight = 10;
    private const int BaseLineGap = 4;
    private const int BaseDot = 6;
    private const int BaseMinLabelGap = 60;
    private const int HotRows = 8;
    private const double MsPerSecond = 1000.0;
    private const double BytesPerMb = 1024.0 * 1024.0;
    private const double DefaultDpi = 96.0;
    private const string TimeFormat = "HH:mm:ss";
    private const long MaxConnectedGapMs = 1500;

    private static readonly Color Background = Color.FromArgb(0x1F, 0x1F, 0x1F);
    private static readonly Color Shade = Color.FromArgb(0x2C, 0x2C, 0x2C);
    private static readonly Color TextColor = Color.FromArgb(0xE6, 0xE6, 0xE6);
    private static readonly Color Muted = Color.FromArgb(0x9A, 0x9A, 0x9A);
    private static readonly Color Faint = Color.FromArgb(0x55, 0x55, 0x55);
    private static readonly Color Line = Color.FromArgb(0xC8, 0xC8, 0xC8);
    private static readonly Color Heading = Color.FromArgb(0x6C, 0xB6, 0xFF);
    private static readonly Color WarnColor = Color.FromArgb(0xE3, 0xA0, 0x08);
    private static readonly Color BadColor = Color.FromArgb(0xFF, 0x5C, 0x5C);

    /// <summary>
    /// One small multiple. Each row is scaled 0..max(peak, <see cref="ScaleFloor"/>) so ordinary noise
    /// stays flat instead of being stretched to full height. Floors are display choices only.
    /// </summary>
    private sealed record Metric(string Label, Func<ServiceMessage, double> Value, double ScaleFloor, Func<double, string> Format);

    /// <summary>A process seen during the incident, with its peaks and how many seconds the analyzer blamed it.</summary>
    private sealed class HotProcess(string name)
    {
        public string Name { get; } = name;
        public int BlamedSeconds { get; set; }
        public bool BlamedBad { get; set; }
        public double PeakCpu { get; set; }
        public double PeakFaults { get; set; }
        public double PeakIoMb { get; set; }
        public double PeakMemoryMb { get; set; }
    }

    private static readonly Metric[] AllMetrics =
    [
        new("App wake delay", s => s.NormalLateMs, 50, v => $"{v:0} ms"),
        new("Time-critical wake", s => s.RtLateMs, 10, v => $"{v:0.0} ms"),
        new("CPU", s => s.Cpu, 100, v => $"{v:0}%"),
        new("DPC + ISR", s => s.Dpc + s.Isr, 25, v => $"{v:0.0}%"),
        new("Memory used", s => s.MemoryLoad, 100, v => $"{v:0}%"),
        new("Hard faults", s => s.HardFaults, 1000, v => $"{v:0}/s"),
        new("Core interrupts", s => s.MaxCoreInterrupt, 25, v => $"{v:0.0}%"),
        new("Disk latency", s => s.DiskLatencyMs < 0 ? double.NaN : s.DiskLatencyMs, 50, v => $"{v:0} ms"),
    ];

    private readonly ServiceMessage _incident;
    private readonly List<ServiceMessage> _seconds;
    private readonly string? _error;
    private readonly List<HotProcess> _hot;
    private readonly int _firstInIncident;
    private readonly int _lastInIncident;
    private readonly int _worst;
    private readonly Font _bold;
    private int _hover = -1;
    private bool _pinned;

    /// <summary>Raised when pointer or keyboard selection changes the native text equivalent.</summary>
    public event Action? SelectionChanged;

    /// <summary>Selected second, or null when displaying independent timeline peaks.</summary>
    public ServiceMessage? SelectedSample => _hover >= 0 ? _seconds[_hover] : null;

    /// <summary>Loads the incident's timeline file; a missing or unreadable file shows a message instead.</summary>
    public TimelineChart(ServiceMessage incident)
    {
        _incident = incident;
        _seconds = ReadTimeline(incident.Timeline, out _error);

        _firstInIncident = _seconds.FindIndex(s => s.Time >= incident.Start);
        _lastInIncident = _seconds.FindLastIndex(s => s.Time <= incident.End);
        if (_firstInIncident < 0 || _lastInIncident < _firstInIncident)
        {
            _firstInIncident = 0;
            _lastInIncident = _seconds.Count - 1;
        }
        _worst = WorstSecond();
        _hot = HotProcesses();

        BackColor = Background;
        Font = new Font("Segoe UI", 9.75f);
        _bold = new Font(Font, FontStyle.Bold);
        TabStop = true;
        AccessibleName = "Incident timeline. Left and right arrows inspect seconds; Home selects the first; End the last.";
        AccessibleRole = AccessibleRole.Chart;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
        Height = ContentHeight();
    }

    /// <summary>Arrow keys inspect time instead of moving focus to another control.</summary>
    protected override bool IsInputKey(Keys keyData) =>
        (keyData & Keys.KeyCode) is Keys.Left or Keys.Right or Keys.Home or Keys.End || base.IsInputKey(keyData);

    /// <summary>Provides a keyboard equivalent to hover, starting with the worst measured second.</summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_seconds.Count == 0) return;
        int current = _hover >= 0 ? _hover : _worst;
        int next = e.KeyCode switch
        {
            Keys.Left => Math.Max(0, current - 1), Keys.Right => Math.Min(_seconds.Count - 1, current + 1),
            Keys.Home => 0, Keys.End => _seconds.Count - 1, _ => -1
        };
        if (next < 0) return;
        _pinned = true;
        _hover = next;
        e.Handled = true;
        SelectionChanged?.Invoke();
        Invalidate();
    }

    /// <summary>Tracks the hovered second; repaints only when it changes.</summary>
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_pinned) return;
        int index = IndexAt(e.Location);
        if (index == _hover) return;
        _hover = index;
        SelectionChanged?.Invoke();
        Invalidate();
    }

    /// <summary>Returns to showing the worst second when the mouse leaves.</summary>
    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_pinned) return;
        if (_hover < 0) return;
        _hover = -1;
        SelectionChanged?.Invoke();
        Invalidate();
    }

    /// <summary>Click pins a second so evidence remains readable while the user moves to other controls.</summary>
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        int index = IndexAt(e.Location);
        if (e.Button != MouseButtons.Left || index < 0) return;
        Focus();
        _hover = index;
        _pinned = true;
        SelectionChanged?.Invoke();
        Invalidate();
    }

    /// <summary>Returns to independent peaks and the incident overview.</summary>
    public void ShowPeaks()
    {
        _pinned = false;
        _hover = -1;
        SelectionChanged?.Invoke();
        Invalidate();
    }

    /// <summary>Reflows the chart to the viewport width without clipping the lower rows.</summary>
    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        Invalidate();
    }

    /// <summary>Recomputes the scroll extent when moving between monitors with different DPI.</summary>
    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        Height = ContentHeight();
        Invalidate();
    }

    /// <summary>Disposes fonts.</summary>
    protected override void Dispose(bool disposing)
    {
        if (disposing) _bold.Dispose();
        base.Dispose(disposing);
    }

    /// <summary>Paints header, strip, small multiples, axis, readout, and the hot-process table.</summary>
    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        int pad = Scale(BasePadding);
        int y = pad;

        y = Write(g, "Responsiveness and resource pressure", pad, y, TextColor, _bold);
        y = Write(g, "Peaks include the lead-in. Separate row scales; gaps mean not measured.", pad, y, Muted, Font);
        if (_error is not null)
        {
            Write(g, _error, pad, y + LineHeight, Muted, Font);
            return;
        }
        y = Write(g, "Shaded: incident. Gray verdict: no issue detected. Hover, click, or use arrow keys.", pad, y, Muted, Font) + Scale(BaseRowGap);

        Rectangle plot = PlotBounds();
        int focus = _hover >= 0 ? _hover : _worst;
        ShadeIncident(g, plot);

        y = plot.Top;
        int strip = Scale(BaseStripHeight);
        DrawLabel(g, "Verdict", y - (LineHeight - strip) / 2, LineHeight);
        DrawStrip(g, plot.Left, plot.Width, y);
        y += Scale(BaseStripHeight) + Scale(BaseRowGap);
        DrawValueHeader(g, focus, plot.Top - LineHeight);

        foreach (Metric m in AllMetrics)
        {
            DrawRow(g, m, plot.Left, plot.Width, y, focus);
            y += Scale(BaseRowHeight);
        }
        if (_hover >= 0)
        {
            using var cursor = new Pen(Muted);
            g.DrawLine(cursor, X(_hover, plot), plot.Top, X(_hover, plot), y);
        }
        y = DrawAxis(g, plot, y) + Scale(BaseRowGap);

        ServiceMessage s = _seconds[focus];
        string prefix = _hover >= 0 ? LocalTime(s.Time) : $"Worst second {LocalTime(s.Time)}";
        y = Write(g, $"{prefix}: {s.Summary}", pad, y, HealthColor(s), _bold);
        string top = string.Join(",  ", s.TopCpu.Take(3).Select(p => $"{p.Name} {p.Cpu:0}%"));
        y = Write(g, $"Top CPU: {(top.Length > 0 ? top : "none")}", pad, y, Muted, Font) + Scale(BaseRowGap);

        DrawHotTable(g, pad, y);
    }

    /// <summary>Reads the timeline file (one sample per line). Errors become a user-facing message.</summary>
    private static List<ServiceMessage> ReadTimeline(string path, out string? error)
    {
        error = null;
        if (string.IsNullOrEmpty(path))
        {
            error = "No timeline was saved for this incident.";
            return [];
        }
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var seconds = new List<ServiceMessage>();
            while (reader.ReadLine() is { } line)
            {
                if (ServiceConnection.Parse(line) is { Type: "sample" } sample) seconds.Add(sample);
            }
            if (seconds.Count == 0) error = "The timeline file is empty.";
            return seconds.OrderBy(s => s.Time).DistinctBy(s => s.Time).ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            error = $"Timeline not available ({e.Message}). Only the newest timelines are kept.";
            return [];
        }
    }

    /// <summary>Index of the worst second inside the incident: stalls first, then bad, then warn.</summary>
    private int WorstSecond()
    {
        int worst = Math.Max(0, _firstInIncident);
        for (int i = _firstInIncident; i >= 0 && i <= _lastInIncident; i++)
        {
            if (Rank(_seconds[i]) > Rank(_seconds[worst])) worst = i;
        }
        return worst;

        static int Rank(ServiceMessage s) => s.Stall ? 3 : s.Health == "bad" ? 2 : s.Health == "warn" ? 1 : 0;
    }

    /// <summary>
    /// Aggregates the incident's seconds per process name: blamed processes first (most seconds),
    /// then the busiest others by peak CPU.
    /// </summary>
    private List<HotProcess> HotProcesses()
    {
        var byName = new Dictionary<string, HotProcess>(StringComparer.Ordinal);
        HotProcess Get(string name) => byName.TryGetValue(name, out HotProcess? p) ? p : byName[name] = new HotProcess(name);

        for (int i = _firstInIncident; i >= 0 && i <= _lastInIncident; i++)
        {
            ServiceMessage s = _seconds[i];
            foreach (ProcessRow r in s.TopCpu) Get(r.Name).PeakCpu = Math.Max(Get(r.Name).PeakCpu, r.Cpu);
            foreach (ProcessRow r in s.TopHardFaults) Get(r.Name).PeakFaults = Math.Max(Get(r.Name).PeakFaults, r.HardFaults);
            foreach (ProcessRow r in s.TopIo) Get(r.Name).PeakIoMb = Math.Max(Get(r.Name).PeakIoMb, r.IoBytes / BytesPerMb);
            foreach (ProcessRow r in s.TopMemory) Get(r.Name).PeakMemoryMb = Math.Max(Get(r.Name).PeakMemoryMb, r.PrivateBytes / BytesPerMb);
            foreach (string name in s.Findings.Where(f => f.BlamesProcess).Select(f => f.Culprit).Distinct())
            {
                HotProcess p = Get(name);
                p.BlamedSeconds++;
                p.BlamedBad |= s.Findings.Any(f => f.BlamesProcess && f.Culprit == name && f.Severity == "bad");
            }
        }
        return byName.Values
            .OrderByDescending(p => p.BlamedSeconds)
            .ThenByDescending(p => p.PeakCpu)
            .Take(HotRows)
            .ToList();
    }

    /// <summary>Plot area for the strip and rows, between the label and value columns.</summary>
    private Rectangle PlotBounds()
    {
        int pad = Scale(BasePadding);
        int top = pad + 4 * LineHeight + Scale(BaseRowGap);
        int left = pad + Scale(BaseLabelColumn);
        int width = ClientSize.Width - left - pad - Scale(BaseValueColumn);
        int height = Scale(BaseStripHeight) + Scale(BaseRowGap) + AllMetrics.Length * Scale(BaseRowHeight);
        return new Rectangle(left, top, width, height);
    }

    /// <summary>Total height needed, fixed at construction.</summary>
    private int ContentHeight()
    {
        int pad = Scale(BasePadding);
        if (_error is not null) return 2 * pad + 4 * LineHeight;
        int afterPlot = LineHeight + Scale(BaseRowGap)           // axis
                        + 2 * LineHeight + Scale(BaseRowGap)     // readout
                        + 3 * LineHeight + Math.Max(1, _hot.Count) * LineHeight;  // table
        return PlotBounds().Bottom + afterPlot + pad;
    }

    /// <summary>Lightly shades the incident's seconds behind the strip and rows.</summary>
    private void ShadeIncident(Graphics g, Rectangle plot)
    {
        int half = Math.Max(1, plot.Width / Math.Max(1, _seconds.Count) / 2);
        int left = Math.Max(plot.Left, X(_firstInIncident, plot) - half);
        int right = Math.Min(plot.Right, X(_lastInIncident, plot) + half);
        using var brush = new SolidBrush(Shade);
        g.FillRectangle(brush, left, plot.Top, Math.Max(1, right - left), plot.Height);
    }

    /// <summary>One cell per second, coloured by the collector's verdict (empty when healthy).</summary>
    private void DrawStrip(Graphics g, int left, int width, int y)
    {
        double duration = _seconds.Count > 1 ? _seconds[^1].Time - _seconds[0].Time : MsPerSecond;
        int halfCell = Math.Max(1, (int)Math.Round(width * MsPerSecond / duration / 2));
        var plot = new Rectangle(left, y, width, Scale(BaseStripHeight));
        for (int i = 0; i < _seconds.Count; i++)
        {
            ServiceMessage s = _seconds[i];
            using var brush = new SolidBrush(s.Stall || s.Health is "bad" or "warn" ? HealthColor(s) : Faint);
            int x = X(i, plot);
            int cellLeft = Math.Max(left, x - halfCell);
            int cellRight = Math.Min(left + width, x + halfCell);
            g.FillRectangle(brush, cellLeft, y, Math.Max(1, cellRight - cellLeft - 1), Scale(BaseStripHeight));
        }
    }

    /// <summary>One small multiple: baseline, line, peak dot, focus dot, and the focus/peak value at the right.</summary>
    private void DrawRow(Graphics g, Metric m, int left, int width, int y, int focus)
    {
        int rowHeight = Scale(BaseRowHeight) - Scale(BaseRowGap);
        double[] values = _seconds.Select(m.Value).ToArray();
        double peak = values.Where(double.IsFinite).DefaultIfEmpty(0).Max();
        int peakIndex = Array.IndexOf(values, peak);
        double top = Math.Max(peak, m.ScaleFloor);
        DrawLabel(g, m.Label, y, LineHeight);
        DrawLabel(g, $"0 to {m.Format(top)}", y + LineHeight, LineHeight);
        var plot = new Rectangle(left, y, width, rowHeight);
        PointF Point(int i) => new(X(i, plot), (float)(plot.Bottom - values[i] / top * rowHeight));

        using (var baseline = new Pen(Faint))
            g.DrawLine(baseline, left, plot.Bottom, left + width, plot.Bottom);
        if (values.Length > 1)
        {
            using var pen = new Pen(Line, Scale(1));
            for (int i = 1; i < values.Length; i++)
                if (double.IsFinite(values[i - 1]) && double.IsFinite(values[i]) &&
                    _seconds[i].Time - _seconds[i - 1].Time <= MaxConnectedGapMs)
                    g.DrawLine(pen, Point(i - 1), Point(i));
        }
        int dot = Scale(BaseDot);
        if (peak > 0)
        {
            using var accent = new SolidBrush(Line);
            PointF p = Point(peakIndex);
            g.FillEllipse(accent, p.X - dot / 2f, p.Y - dot / 2f, dot, dot);
        }
        if (_hover >= 0 && double.IsFinite(values[_hover]))
        {
            using var white = new SolidBrush(TextColor);
            PointF p = Point(_hover);
            g.FillEllipse(white, p.X - dot / 2f, p.Y - dot / 2f, dot, dot);
        }

        double shown = _hover >= 0 ? values[focus] : peak;
        var valueBounds = new Rectangle(left + width, y, Scale(BaseValueColumn), rowHeight);
        string value = !double.IsFinite(shown) || !values.Any(double.IsFinite) ? "Not measured" : m.Format(shown);
        TextRenderer.DrawText(g, value, _hover >= 0 ? _bold : Font, valueBounds, _hover >= 0 ? TextColor : Muted,
            TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
    }

    /// <summary>Says what the right-hand values are: the peak, or the hovered second.</summary>
    private void DrawValueHeader(Graphics g, int focus, int y)
    {
        Rectangle plot = PlotBounds();
        string header = _hover >= 0 ? LocalTime(_seconds[focus].Time) : "Saved peaks";
        var bounds = new Rectangle(plot.Right, y, Scale(BaseValueColumn), LineHeight);
        TextRenderer.DrawText(g, header, Font, bounds, Muted, TextFormatFlags.Right | TextFormatFlags.NoPrefix);
    }

    /// <summary>Time labels relative to the incident start; labels that would collide are skipped.</summary>
    private int DrawAxis(Graphics g, Rectangle plot, int y)
    {
        long start = _incident.Start;
        string Relative(int i)
        {
            double s = Math.Round((_seconds[i].Time - start) / MsPerSecond);
            return s == 0 ? $"start {LocalTime(start)}" : $"{s:+0;-0} s";
        }
        int minGap = Scale(BaseMinLabelGap);
        var drawn = new List<int>();
        foreach (int i in new[] { _firstInIncident, 0, _lastInIncident, _seconds.Count - 1 }.Distinct())
        {
            int x = X(i, plot);
            if (drawn.Any(d => Math.Abs(d - x) < minGap)) continue;
            drawn.Add(x);
            string label = Relative(i);
            Size size = TextRenderer.MeasureText(label, Font);
            int left = Math.Clamp(x - size.Width / 2, plot.Left - Scale(BaseLabelColumn) / 2, plot.Right - size.Width);
            TextRenderer.DrawText(g, label, Font, new Point(left, y), Muted, TextFormatFlags.NoPrefix);
        }
        return y + LineHeight;
    }

    /// <summary>Table of the processes that mattered, with a red/amber dot for those the analyzer blamed.</summary>
    private void DrawHotTable(Graphics g, int left, int y)
    {
        Write(g, "Processes during the incident", left, y, Heading, _bold);
        y += LineHeight;
        Write(g, "Grouped by name; flagged = analyzer suspicion. Blank = not observed in that top list.", left, y, Muted, Font);
        y += LineHeight;
        int width = ClientSize.Width - 2 * left;
        int nameWidth = width * 2 / 7;
        int column = (width - nameWidth) / 5;
        string[] headers = ["flagged", "peak CPU", "faults/s", "I/O MB/s", "memory MB"];
        for (int c = 0; c < headers.Length; c++) Cell(g, headers[c], left + nameWidth + c * column, y, column, Muted, Font);
        y += LineHeight;
        if (_hot.Count == 0) Write(g, "  none recorded", left, y, Muted, Font);

        int dot = Scale(BaseDot);
        foreach (HotProcess p in _hot)
        {
            if (p.BlamedSeconds > 0)
            {
                using var brush = new SolidBrush(p.BlamedBad ? BadColor : WarnColor);
                g.FillEllipse(brush, left, y + (LineHeight - dot) / 2f, dot, dot);
            }
            Write(g, p.Name, left + 2 * dot, y, TextColor, Font, nameWidth - 2 * dot);
            // Blank, not 0, when the process never made that top-N list.
            static string Peak(double v, string format) => v > 0 ? v.ToString(format) : "";
            string[] cells =
            [
                p.BlamedSeconds > 0 ? $"{p.BlamedSeconds} s" : "",
                p.PeakCpu > 0 ? $"{p.PeakCpu:0}%" : "",
                Peak(p.PeakFaults, "0"),
                Peak(p.PeakIoMb, "0.0"),
                Peak(p.PeakMemoryMb, "0"),
            ];
            for (int c = 0; c < cells.Length; c++) Cell(g, cells[c], left + nameWidth + c * column, y, column, TextColor, Font);
            y += LineHeight;
        }
    }

    /// <summary>Row label, right-aligned against the plot.</summary>
    private void DrawLabel(Graphics g, string label, int y, int height)
    {
        int pad = Scale(BasePadding);
        var bounds = new Rectangle(pad, y, Scale(BaseLabelColumn) - Scale(BaseRowGap), height);
        TextRenderer.DrawText(g, label, Font, bounds, Muted, TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
    }

    /// <summary>Draws one line of left-aligned text; returns the y of the next line.</summary>
    private int Write(Graphics g, string text, int x, int y, Color color, Font font, int? width = null)
    {
        var bounds = new Rectangle(x, y, width ?? ClientSize.Width - x - Scale(BasePadding), LineHeight);
        TextRenderer.DrawText(g, text, font, bounds, color, TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
        return y + LineHeight;
    }

    /// <summary>Draws one right-aligned table cell.</summary>
    private static void Cell(Graphics g, string text, int x, int y, int width, Color color, Font font) =>
        TextRenderer.DrawText(g, text, font, new Rectangle(x, y, width, font.Height), color, TextFormatFlags.Right | TextFormatFlags.NoPrefix);

    /// <summary>The second under the mouse, or -1 when outside the plot.</summary>
    private int IndexAt(Point p)
    {
        if (_error is not null || _seconds.Count == 0) return -1;
        Rectangle plot = PlotBounds();
        if (!plot.Contains(p)) return -1;
        if (_seconds.Count == 1) return 0;
        double time = _seconds[0].Time + (p.X - plot.Left) * (_seconds[^1].Time - _seconds[0].Time) / (double)plot.Width;
        return Enumerable.Range(0, _seconds.Count).MinBy(i => Math.Abs(_seconds[i].Time - time));
    }

    /// <summary>X position of second <paramref name="index"/> within <paramref name="plot"/>.</summary>
    private int X(int index, Rectangle plot) =>
        _seconds.Count <= 1 ? plot.Left + plot.Width / 2 :
            plot.Left + (int)Math.Round((_seconds[index].Time - _seconds[0].Time) * plot.Width / (double)(_seconds[^1].Time - _seconds[0].Time));

    private static Color HealthColor(ServiceMessage s) => s.Stall || s.Health == "bad" ? BadColor : s.Health == "warn" ? WarnColor : TextColor;

    private static string LocalTime(long unixMs) => DateTimeOffset.FromUnixTimeMilliseconds(unixMs).LocalDateTime.ToString(TimeFormat);

    private int LineHeight => Font.Height + Scale(BaseLineGap);

    /// <summary>Converts 96-DPI pixels to device pixels.</summary>
    private int Scale(int pixels) => (int)Math.Round(pixels * DeviceDpi / DefaultDpi);
}
