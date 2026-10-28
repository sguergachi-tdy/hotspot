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
    private const double BytesPerMb = 1024.0 * 1024.0;
    private const double DefaultDpi = 96.0;

    private static readonly Color Background = Color.FromArgb(0x1F, 0x1F, 0x1F);
    private static readonly Color TextColor = Color.FromArgb(0xE6, 0xE6, 0xE6);
    private static readonly Color Muted = Color.FromArgb(0x9A, 0x9A, 0x9A);
    private static readonly Color Heading = Color.FromArgb(0x6C, 0xB6, 0xFF);
    private static readonly Color WarnColor = Color.FromArgb(0xE3, 0xA0, 0x08);
    private static readonly Color BadColor = Color.FromArgb(0xFF, 0x5C, 0x5C);

    private readonly List<(string Text, Color Color, bool Bold)> _lines = [];
    private readonly Font _bold;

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
        if (!connected)
        {
            Add("Starting collector...", BadColor, true);
            Add("If this persists, see %LOCALAPPDATA%\\Hotspot\\tray.log", Muted);
        }
        else if (s is null)
        {
            Add("Waiting for data...", Muted);
        }
        else
        {
            BuildSample(s, hung);
        }

        var recent = incidents.Take(RecentIncidents).ToList();
        if (recent.Count > 0)
        {
            Section("Recent incidents");
            foreach (ServiceMessage i in recent)
            {
                string when = DateTimeOffset.FromUnixTimeMilliseconds(i.Start).LocalDateTime.ToString("HH:mm:ss");
                double seconds = (i.End - i.Start) / 1000.0 + 1;
                Add($"{when} {seconds,4:0}s {(i.Stall ? "STALL " : "")}{i.Summary}", i.Stall ? BadColor : WarnColor);
            }
        }

        LayoutSize();
        Invalidate();
    }

    /// <summary>Positions the flyout in the working area of the screen under <paramref name="anchor"/> and shows it.</summary>
    public void ShowNear(Point anchor)
    {
        Rectangle area = Screen.FromPoint(anchor).WorkingArea;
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

    /// <summary>Paints the prepared lines.</summary>
    protected override void OnPaint(PaintEventArgs e)
    {
        int padding = Scale(BasePadding);
        int y = padding;
        int lineHeight = Font.Height + Scale(BaseLineGap);
        var bounds = new Rectangle(padding, 0, ClientSize.Width - 2 * padding, lineHeight);
        const TextFormatFlags flags = TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine;
        foreach (var (text, color, bold) in _lines)
        {
            bounds.Y = y;
            TextRenderer.DrawText(e.Graphics, text, bold ? _bold : Font, bounds, color, flags);
            y += lineHeight;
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
    private void BuildSample(ServiceMessage s, IReadOnlyList<HungWindow> hung)
    {
        Color headline = s.Health switch { "bad" => BadColor, "warn" => WarnColor, _ => TextColor };
        Add(s.Stall ? $"STALL: {s.Summary}" : s.Summary, headline, true);
        foreach (FindingRow f in s.Findings.Skip(1)) Add($"  {f.Culprit}: {f.Detail}", f.Severity == "bad" ? BadColor : WarnColor);

        if (hung.Count > 0)
        {
            Section("Not responding");
            foreach (HungWindow h in hung) Add($"  {h.Process,-20} {h.Duration.TotalSeconds,5:0}s  {h.Title}", BadColor);
        }

        Section("System");
        Add($"  CPU {s.Cpu,5:0.0}%   DPC {s.Dpc,4:0.0}%   ISR {s.Isr,4:0.0}%   worst core intr {s.MaxCoreInterrupt,4:0.0}%");
        Add($"  Mem {s.MemoryLoad,5:0}%   avail {s.AvailableMb,6:0} MB   commit {s.Commit,4:0}%   hard faults {s.HardFaults,5:0}/s");
        Add(s.DiskLatencyMs < 0 ? "  Disk latency n/a (needs admin)" : $"  Disk {s.DiskLatencyMs,5:0.0} ms   queue {s.DiskQueue,4:0.0}");
        Add($"  Wake lateness: realtime {s.RtLateMs,5:0.0} ms   normal {s.NormalLateMs,5:0.0} ms");

        ProcessSection("Top CPU", s.TopCpu, p => $"{p.Cpu,6:0.0}%");
        ProcessSection("Top hard faults (paging)", s.TopHardFaults, p => $"{p.HardFaults,6:0}/s");
        ProcessSection("Top disk/IO", s.TopIo, p => $"{p.IoBytes / BytesPerMb,6:0.0} MB/s");
        ProcessSection("Top memory (private)", s.TopMemory, p => $"{p.PrivateBytes / BytesPerMb,7:0} MB");

        Section("Drivers (DPC/ISR)");
        if (!s.DriverTrace) Add("  per-driver attribution needs admin; see DPC/ISR % above", Muted);
        else if (s.Drivers.Count == 0) Add("  none", Muted);
        foreach (DriverRow d in s.Drivers.Take(TopRows))
            Add($"  {d.Name,-20} dpc {d.DpcMs,6:0.00} ms  isr {d.IsrMs,6:0.00} ms  max {d.MaxMs,6:0.00} ms");

        Section("Capture");
        if (s.Capture.State == "unavailable") Add("  WPR trace needs admin; snapshots only", Muted);
        else Add($"  WPR mode {s.Capture.Mode}, {s.Capture.State}", Muted);
        if (!string.IsNullOrEmpty(s.Capture.LastSnapshot)) Add($"  snapshot: {Path.GetFileName(s.Capture.LastSnapshot)}", Muted);
        if (!string.IsNullOrEmpty(s.Capture.LastFile)) Add($"  trace: {Path.GetFileName(s.Capture.LastFile)}", Muted);
    }

    /// <summary>Adds a top-N process table, skipping empty lists.</summary>
    private void ProcessSection(string title, List<ProcessRow> rows, Func<ProcessRow, string> metric)
    {
        if (rows.Count == 0) return;
        Section(title);
        foreach (ProcessRow p in rows.Take(TopRows)) Add($"  {p.Name,-24} {p.Pid,7}  {metric(p)}");
    }

    /// <summary>Adds a blank line and a section heading.</summary>
    private void Section(string title)
    {
        Add("", TextColor);
        Add(title, Heading, true);
    }

    /// <summary>Adds one line of text.</summary>
    private void Add(string text, Color? color = null, bool bold = false) => _lines.Add((text, color ?? TextColor, bold));

    /// <summary>Sizes the form to fit the lines at the current DPI.</summary>
    private void LayoutSize()
    {
        int lineHeight = Font.Height + Scale(BaseLineGap);
        ClientSize = new Size(Scale(BaseWidth), 2 * Scale(BasePadding) + _lines.Count * lineHeight);
    }

    /// <summary>Converts 96-DPI pixels to device pixels.</summary>
    private int Scale(int pixels) => (int)Math.Round(pixels * DeviceDpi / DefaultDpi);
}
