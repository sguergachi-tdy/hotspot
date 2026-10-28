namespace Hotspot.Tray;

/// <summary>One live diagnosis, two inline trends, and direct capture/history access.</summary>
internal sealed class FlyoutForm : DarkWindow
{
    private const int MaxSamples = 60;
    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(10);
    private readonly DiagnosisView _diagnosis = new() { Dock = DockStyle.Top };
    private readonly Sparkline _wake = new() { Dock = DockStyle.Top };
    private readonly Sparkline _resource = new() { Dock = DockStyle.Top };
    private readonly IncidentList _recent = new() { Dock = DockStyle.Fill };
    private readonly Label _status = new() { Dock = DockStyle.Bottom, Height = 24, AutoEllipsis = true, ForeColor = DarkUi.Muted };
    private readonly Button _capture;
    private readonly List<ServiceMessage> _samples = [];

    /// <summary>Raised when a recent incident is activated.</summary>
    public event Action<ServiceMessage>? IncidentClicked;
    /// <summary>Raised by Capture; the tray owns the request lifecycle.</summary>
    public event Action? CaptureRequested;
    /// <summary>Raised by History; the tray owns the retained index.</summary>
    public event Action? HistoryRequested;

    /// <summary>Builds a compact, fully dark popup without tabs, raw process tables, or dashboard cards.</summary>
    public FlyoutForm() : base("hotspot", new Size(480, 448))
    {
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        MinimumSize = new Size(432, 448);
        _capture = DarkUi.Action("&Capture", () => CaptureRequested?.Invoke(), primary: true);
        _capture.AccessibleName = "Capture now";
        _capture.Enabled = false;
        var actions = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 48, Padding = new Padding(0, 8, 0, 8), WrapContents = false };
        actions.Controls.Add(_capture);
        actions.Controls.Add(DarkUi.Action("&History", () => { Hide(); HistoryRequested?.Invoke(); }));
        Controls.Add(_recent);
        Controls.Add(actions);
        Controls.Add(_resource);
        Controls.Add(_wake);
        Controls.Add(_diagnosis);
        Controls.Add(_status);
        _recent.OpenIncident += incident => { Hide(); IncidentClicked?.Invoke(incident); };
        Deactivate += (_, _) => Hide();
        ResumeLayout(performLayout: true);
    }

    /// <summary>Preserves sample history and focus while making stale, disconnected, and pending states explicit.</summary>
    public void UpdateContent(bool connected, ServiceMessage? sample, IEnumerable<ServiceMessage> incidents, IReadOnlyList<HungWindow> hung,
        bool capturePending = false, string captureStatus = "")
    {
        bool stale = sample is not null && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - sample.Time > StaleAfter.TotalMilliseconds;
        bool ready = connected && sample is not null && !stale;
        _capture.Enabled = connected && sample is not null && !capturePending;
        _capture.Text = capturePending ? "Saving..." : "&Capture";
        _diagnosis.ShowDiagnosis(ready ? sample : null, !connected ? "Disconnected / reconnecting" : stale ? "Measurements delayed" : sample is null ? "Loading..." : null);
        if (ready && hung.Count > 0)
            _status.Text = $"Not responding: {hung[0].Process} / {hung[0].Duration.TotalSeconds:0}s";
        else _status.Text = captureStatus;
        if (ready && sample is not null) RecordSample(sample);
        IReadOnlyList<ServiceMessage> visible = ready ? _samples : [];
        _wake.UpdateSignal(visible, SignalMetric.AppWake);
        _resource.UpdateSignal(visible, sample is null ? SignalMetric.Cpu : IncidentPresentation.Resource(sample));
        _recent.SetItems(incidents.Take(1));
    }

    /// <summary>Retains the last minute while the popup is hidden, not just while the user is watching it.</summary>
    public void RecordSample(ServiceMessage sample)
    {
        if (_samples.Count > 0 && sample.Time <= _samples[^1].Time) return;
        _samples.Add(sample);
        _samples.RemoveAll(s => sample.Time - s.Time >= TimeSpan.FromSeconds(MaxSamples).TotalMilliseconds);
        if (_samples.Count > MaxSamples) _samples.RemoveAt(0);
    }

    /// <summary>Fits the popup beside the tray after monitor DPI scaling.</summary>
    public void ShowNear(Point anchor)
    {
        PerformAutoScale();
        Rectangle area = Screen.FromPoint(anchor).WorkingArea;
        MinimumSize = new Size(Math.Min(MinimumSize.Width, area.Width), Math.Min(MinimumSize.Height, area.Height));
        Size = new Size(Math.Min(Width, area.Width), Math.Min(Height, area.Height));
        Location = new Point(Math.Clamp(anchor.X - Width / 2, area.Left, area.Right - Width),
            Math.Clamp(anchor.Y - Height, area.Top, area.Bottom - Height));
        Show();
        Activate();
    }

    /// <summary>The tray popup is reusable; closing it never stops collection.</summary>
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); }
        base.OnFormClosing(e);
    }
}
