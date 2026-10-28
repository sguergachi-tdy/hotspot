namespace Hotspot.Tray;

/// <summary>
/// Borderless, custom-painted hotspot panel. Builds a list of text lines and paints them; no child
/// controls, so updating once a second costs a single repaint and nothing when hidden.
/// </summary>
internal sealed class FlyoutForm : Form
{
    private const int BaseWidth = 520;
    private const int BasePadding = 12;
    private const int BaseLineGap = 2;
    private const int TopRows = 5;
    private const int RecentIncidents = 5;
    // Fixed panel height in lines, so the flyout never resizes as content changes. Typical
    // content fits; anything beyond is cut with a "more" line. Clamped to the screen.
    private const int VisibleLines = 56;
    private const int BaseMarkerDiameter = 8;
    private const double BytesPerMb = 1024.0 * 1024.0;
    private const double DefaultDpi = 96.0;

    private static readonly Color Background = Color.FromArgb(0x1F, 0x1F, 0x1F);
    private static readonly Color TextColor = Color.FromArgb(0xE6, 0xE6, 0xE6);
    private static readonly Color Muted = Color.FromArgb(0x9A, 0x9A, 0x9A);
    private static readonly Color Heading = Color.FromArgb(0x6C, 0xB6, 0xFF);
    private static readonly Color WarnColor = Color.FromArgb(0xE3, 0xA0, 0x08);
    private static readonly Color BadColor = Color.FromArgb(0xFF, 0x5C, 0x5C);

    private static readonly Color HoverBackground = Color.FromArgb(0x33, 0x33, 0x33);

    private readonly List<(string Text, Color Color, bool Bold, Color? Marker)> _lines = [];
    // Line index -> incident, for the clickable "Recent incidents" lines.
    private readonly Dictionary<int, ServiceMessage> _incidentLines = [];
    private readonly Font _bold;
    private int _hoverLine = -1;

    /// <summary>Raised when the user clicks a recent incident; the flyout hides first.</summary>
    public event Action<ServiceMessage>? IncidentClicked;

    /// <summary>Creates the hidden flyout.</summary>
    public FlyoutForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Background;
        Font = new Font("Consolas", 9f);
        _bold = new Font(Font, FontStyle.Bold);
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
        Deactivate += (_, _) => Hide();
    }

    /// <summary>Rebuilds the text and repaints.</summary>
    public void UpdateContent(bool connected, ServiceMessage? s, IEnumerable<ServiceMessage> incidents, IReadOnlyList<HungWindow> hung)
    {
        _lines.Clear();
        _incidentLines.Clear();
        var recent = incidents.Take(RecentIncidents).ToList();
        if (!connected)
        {
            Add("Starting collector...", BadColor, true);
            Add("If this persists, see %LOCALAPPDATA%\\Hotspot\\tray.log", Muted);
            AddIncidents(recent);
        }
        else if (s is null)
        {
            Add("Waiting for data...", Muted);
            AddIncidents(recent);
        }
        else
        {
            BuildSample(s, hung, recent);
        }

        Invalidate();
    }

    /// <summary>Adds the recent incidents as clickable lines (each opens its timeline).</summary>
    private void AddIncidents(List<ServiceMessage> recent)
    {
        if (recent.Count == 0) return;
        Section("Recent incidents (click for timeline)");
        foreach (ServiceMessage i in recent)
        {
            string when = DateTimeOffset.FromUnixTimeMilliseconds(i.Start).LocalDateTime.ToString("HH:mm:ss");
            double seconds = (i.End - i.Start) / 1000.0 + 1;
            string kind = i.Marked ? "MARKED " : i.Stall ? "STALL " : "";
            _incidentLines[_lines.Count] = i;
            Add($"  {when} {seconds,4:0}s {kind}{i.Summary}", i.Stall ? BadColor : WarnColor);
        }
    }

    /// <summary>Shows a hand cursor and highlight over incident lines.</summary>
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int top = Scale(BasePadding);
        int line = e.Y >= top ? (e.Y - top) / LineHeight : -1;
        int hover = _incidentLines.ContainsKey(line) ? line : -1;
        if (hover == _hoverLine) return;
        _hoverLine = hover;
        Cursor = hover >= 0 ? Cursors.Hand : Cursors.Default;
        Invalidate();
    }

    /// <summary>Clears the hover highlight.</summary>
    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hoverLine < 0) return;
        _hoverLine = -1;
        Cursor = Cursors.Default;
        Invalidate();
    }

    /// <summary>Opens the clicked incident's timeline.</summary>
    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (e.Button != MouseButtons.Left || !_incidentLines.TryGetValue(_hoverLine, out ServiceMessage? incident)) return;
        Hide();
        IncidentClicked?.Invoke(incident);
    }

    /// <summary>Sizes the flyout, positions it in the working area of the screen under <paramref name="anchor"/>, and shows it.</summary>
    public void ShowNear(Point anchor)
    {
        Rectangle area = Screen.FromPoint(anchor).WorkingArea;
        LayoutSize(area);
        int x = Math.Clamp(anchor.X - Width / 2, area.Left, area.Right - Width);
        int y = Math.Clamp(anchor.Y - Height, area.Top, area.Bottom - Height);
        Location = new Point(x, y);
        Show();
        Activate();
    }

    /// <summary>Hides instead of closing on Alt+F4 so the form is reused.</summary>
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
        }
        base.OnFormClosing(e);
    }

    /// <summary>Esc hides the flyout.</summary>
    protected override bool ProcessDialogKey(Keys keyData)
    {
        if (keyData == Keys.Escape)
        {
            Hide();
            return true;
        }
        return base.ProcessDialogKey(keyData);
    }

    /// <summary>Paints the lines that fit; if some don't, the last visible line says how many were cut.</summary>
    protected override void OnPaint(PaintEventArgs e)
    {
        int padding = Scale(BasePadding);
        int y = padding;
        int lineHeight = LineHeight;
        int capacity = Math.Max(1, (ClientSize.Height - 2 * padding) / lineHeight);
        int shown = _lines.Count <= capacity ? _lines.Count : capacity - 1;
        var bounds = new Rectangle(padding, 0, ClientSize.Width - 2 * padding, lineHeight);
        const TextFormatFlags flags = TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine;
        int diameter = Scale(BaseMarkerDiameter);
        e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        int index = 0;
        foreach (var (text, color, bold, marker) in _lines.Take(shown))
        {
            bounds.Y = y;
            if (index++ == _hoverLine)
            {
                using var highlight = new SolidBrush(HoverBackground);
                e.Graphics.FillRectangle(highlight, 1, y, ClientSize.Width - 2, lineHeight);
            }
            if (marker is Color dot)
            {
                using var brush = new SolidBrush(dot);
                e.Graphics.FillEllipse(brush, padding, y + (lineHeight - diameter) / 2, diameter, diameter);
            }
            TextRenderer.DrawText(e.Graphics, text, bold ? _bold : Font, bounds, color, flags);
            y += lineHeight;
        }
        if (shown < _lines.Count)
        {
            bounds.Y = y;
            TextRenderer.DrawText(e.Graphics, $"  ... {_lines.Count - shown} more lines", Font, bounds, Muted, flags);
        }
        using var border = new Pen(Muted);
        e.Graphics.DrawRectangle(border, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1);
    }

    /// <summary>Disposes fonts.</summary>
    protected override void Dispose(bool disposing)
    {
        if (disposing) _bold.Dispose();
        base.Dispose(disposing);
    }

    /// <summary>Builds the lines for a live sample, most actionable first.</summary>
    private void BuildSample(ServiceMessage s, IReadOnlyList<HungWindow> hung, List<ServiceMessage> recent)
    {
        Color headline = s.Health switch { "bad" => BadColor, "warn" => WarnColor, _ => TextColor };
        Add(s.Stall ? $"STALL: {s.Summary}" : s.Summary, headline, true);
        foreach (FindingRow f in s.Findings.Skip(1)) Add($"  {f.Culprit}: {f.Detail}", f.Severity == "bad" ? BadColor : WarnColor);

        if (hung.Count > 0)
        {
            Section("Not responding");
            foreach (HungWindow h in hung) Add($"  {h.Process,-20} {h.Duration.TotalSeconds,5:0}s  {h.Title}", BadColor);
        }

                    AddIncidents(recent);
        Section("System");
        Add($"  CPU {s.Cpu,5:0.0}%   DPC {s.Dpc,4:0.0}%   ISR {s.Isr,4:0.0}%   worst core intr {s.MaxCoreInterrupt,4:0.0}%");
        Add($"  Mem {s.MemoryLoad,5:0}%   avail {s.AvailableMb,6:0} MB   commit {s.Commit,4:0}%   hard faults {s.HardFaults,5:0}/s");
        Add(s.DiskLatencyMs < 0 ? "  Disk latency n/a (needs admin)" : $"  Disk {s.DiskLatencyMs,5:0.0} ms   queue {s.DiskQueue,4:0.0}");
        Add($"  Wake lateness: realtime {s.RtLateMs,5:0.0} ms   normal {s.NormalLateMs,5:0.0} ms");

        Dictionary<string, Color> hotspots = ProcessHotspots(s.Findings);
        ProcessSection("Top CPU", s.TopCpu, hotspots, p => $"{p.Cpu,6:0.0}%");
        ProcessSection("Top hard faults (paging)", s.TopHardFaults, hotspots, p => $"{p.HardFaults,6:0}/s");
        ProcessSection("Top disk/IO", s.TopIo, hotspots, p => $"{p.IoBytes / BytesPerMb,6:0.0} MB/s");
        ProcessSection("Top memory (private)", s.TopMemory, hotspots, p => $"{p.PrivateBytes / BytesPerMb,7:0} MB");

        Section("Drivers (DPC/ISR)");
        if (!s.DriverTrace) Add("  per-driver attribution needs admin; see DPC/ISR % above", Muted);
        else if (s.Drivers.Count == 0) Add("  none", Muted);
        foreach (DriverRow d in s.Drivers.Take(TopRows))
            Add($"  {d.Name,-20} dpc {d.DpcMs,6:0.00} ms  isr {d.IsrMs,6:0.00} ms  max {d.MaxMs,6:0.00} ms");

        Section("Capture");
        if (s.Capture.State == "unavailable") Add("  WPR trace         needs admin; incident timelines still saved", Muted);
                else Add($"  WPR mode {s.Capture.Mode}, {s.Capture.State}", Muted);
        if (!string.IsNullOrEmpty(s.Capture.LastFile)) Add($"  trace: {Path.GetFileName(s.Capture.LastFile)}", Muted);
    }

    /// <summary>
    /// Maps each process the collector's analyzer blamed to the colour of its worst finding
    /// (red for "bad", amber for "warn"). The analyzer stays the single source of truth for what a hotspot is.
    /// </summary>
    private static Dictionary<string, Color> ProcessHotspots(List<FindingRow> findings)
    {
        var hotspots = new Dictionary<string, Color>(StringComparer.Ordinal);
        foreach (FindingRow f in findings.Where(f => f.BlamesProcess))
        {
            if (f.Severity == "bad") hotspots[f.Culprit] = BadColor;
            else hotspots.TryAdd(f.Culprit, WarnColor);
        }
        return hotspots;
    }

    /// <summary>Adds a top-N process table, skipping empty lists; blamed processes get a coloured dot.</summary>
    private void ProcessSection(string title, List<ProcessRow> rows, Dictionary<string, Color> hotspots, Func<ProcessRow, string> metric)
    {
        if (rows.Count == 0) return;
        Section(title);
        foreach (ProcessRow p in rows.Take(TopRows))
            _lines.Add(($"  {p.Name,-24} {p.Pid,7}  {metric(p)}", TextColor, false, hotspots.GetValueOrDefault(p.Name)));
    }

    /// <summary>Adds a blank line and a section heading.</summary>
    private void Section(string title)
    {
        Add("", TextColor);
        Add(title, Heading, true);
    }

    /// <summary>Adds one line of text.</summary>
    private void Add(string text, Color? color = null, bool bold = false) => _lines.Add((text, color ?? TextColor, bold, null));

    /// <summary>Height of one text line at the current DPI.</summary>
    private int LineHeight => Font.Height + Scale(BaseLineGap);

    /// <summary>Sets the fixed size at the current DPI, no taller than <paramref name="area"/>.</summary>
    private void LayoutSize(Rectangle area)
    {
        int height = 2 * Scale(BasePadding) + VisibleLines * LineHeight;
        ClientSize = new Size(Scale(BaseWidth), Math.Min(height, area.Height));
    }

    /// <summary>Converts 96-DPI pixels to device pixels.</summary>
    private int Scale(int pixels) => (int)Math.Round(pixels * DeviceDpi / DefaultDpi);
}
