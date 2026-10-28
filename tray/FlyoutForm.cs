namespace Hotspot.Tray;

/// <summary>Stable-size live status with native keyboard-accessible controls and progressive technical detail.</summary>
internal sealed class FlyoutForm : Form
{
    private const double BytesPerMb = 1024.0 * 1024.0;
    private readonly Label _status = new() { Dock = DockStyle.Top, Height = 35, AutoEllipsis = true, AccessibleName = "Collector status" };
    private readonly TextBox _evidence = Readout("Suspected bottlenecks");
    private readonly TextBox _signals = Readout("Current signals");
    private readonly TextBox _drivers = Readout("Driver and recording capabilities");
    private readonly Label _captureStatus = new() { Dock = DockStyle.Bottom, Height = 48, AutoEllipsis = true };
    private readonly Button _capture = new() { Text = "&Capture now", AutoSize = true, Enabled = false };
    private readonly ListView _processes = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, HideSelection = false, AccessibleName = "Processes observed in top usage lists" };
    private readonly ListView _recent = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, HideSelection = false, MultiSelect = false, AccessibleName = "Latest incidents" };
    private readonly Label _time = new() { Dock = DockStyle.Bottom, Height = 25 };

    /// <summary>Raised by an explicit keyboard or pointer activation of a recent incident.</summary>
    public event Action<ServiceMessage>? IncidentClicked;
    /// <summary>Raised by the primary capture button.</summary>
    public event Action? CaptureRequested;
    /// <summary>Raised by the permanent incident-history action.</summary>
    public event Action? HistoryRequested;

    /// <summary>Builds a compact overview; process and driver details are available on separate tabs.</summary>
    public FlyoutForm()
    {
        Text = "Hotspot - Live status";
        FormBorderStyle = FormBorderStyle.SizableToolWindow;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        Font = new Font("Segoe UI", 10);
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(650, 600);
        MinimumSize = new Size(420, 400);
        Padding = new Padding(12);
        var tabs = new TabControl { Dock = DockStyle.Fill };
        var overview = new TabPage("Overview") { Padding = new Padding(8) };
        var overviewLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 6 };
        overviewLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        overviewLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 40));
        overviewLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        overviewLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 35));
        overviewLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        overviewLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 95));
        overviewLayout.Controls.Add(Heading("Suspected bottlenecks"), 0, 0);
        overviewLayout.Controls.Add(_evidence, 0, 1);
        overviewLayout.Controls.Add(Heading("Current signals"), 0, 2);
        overviewLayout.Controls.Add(_signals, 0, 3);
        overviewLayout.Controls.Add(Heading("Latest incidents - Enter to open"), 0, 4);
        _recent.Columns.Add("When", 135);
        _recent.Columns.Add("Summary", 400);
        overviewLayout.Controls.Add(_recent, 0, 5);
        overview.Controls.Add(overviewLayout);
        var processes = new TabPage("Processes") { Padding = new Padding(8) };
        foreach (var (label, width) in new[] { ("Process", 160), ("PID", 65), ("CPU %", 70), ("Faults/s", 80), ("I/O MB/s", 80), ("Private MB", 85), ("Finding", 110) })
            _processes.Columns.Add(label, width);
        processes.Controls.Add(_processes);
        processes.Controls.Add(new Label { Text = "Top usage is not proof of cause. Blank means not in that top-5 list.", Dock = DockStyle.Top, Height = 45 });
        var drivers = new TabPage("Drivers and recording") { Padding = new Padding(8) };
        drivers.Controls.Add(_drivers);
        tabs.TabPages.AddRange([overview, processes, drivers]);
        var actions = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(0, 0, 0, 8) };
        var history = new Button { Text = "Incident &history...", AutoSize = true };
        actions.Controls.AddRange([_capture, history]);
        Controls.Add(tabs);
        Controls.Add(_time);
        Controls.Add(_captureStatus);
        Controls.Add(_status);
        Controls.Add(actions);
        _capture.Click += (_, _) => CaptureRequested?.Invoke();
        history.Click += (_, _) => { Hide(); HistoryRequested?.Invoke(); };
        _recent.ItemActivate += (_, _) =>
        {
            if (_recent.SelectedItems.Count == 0 || _recent.SelectedItems[0].Tag is not ServiceMessage incident) return;
            Hide();
            IncidentClicked?.Invoke(incident);
        };
        Deactivate += (_, _) => Hide();
    }

    /// <summary>Refreshes measurements without moving focus, changing tabs, or rebuilding incident selection.</summary>
    public void UpdateContent(bool connected, ServiceMessage? sample, IEnumerable<ServiceMessage> incidents, IReadOnlyList<HungWindow> hung,
        bool capturePending = false, string captureStatus = "")
    {
        _capture.Enabled = connected && sample is not null && !capturePending;
        _capture.Text = capturePending ? "Saving capture..." : "&Capture now";
        _captureStatus.Text = captureStatus.Length > 0 ? captureStatus : "Feel lag? Capture now (Ctrl+Alt+L) saves recent measurements and opens the viewer.";
        _status.Text = !connected ? "Collector disconnected - reconnecting..."
            : sample is null ? "Connected - loading recent history..." : IncidentPresentation.Verdict(sample);
        bool inspecting = _evidence.Focused || _signals.Focused || _drivers.Focused || _processes.Focused;
        bool stale = sample is not null && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - sample.Time > TimeSpan.FromSeconds(10).TotalMilliseconds;
        if (connected && stale) _status.Text = "Measurements delayed - showing last received values";
        _time.Text = inspecting ? "Display paused while focused; collection continues."
            : sample is null ? "No current measurements." : $"Last measurement: {IncidentPresentation.When(sample.Time)}";
        SetReadout(_evidence, sample is null ? "Waiting for current measurements. Saved incidents remain available in Incident history."
            : (hung.Count > 0 ? string.Join("\r\n", hung.Select(h => $"Not responding: {h.Process} ({h.Duration.TotalSeconds:0} s) - {h.Title}")) + "\r\n\r\n" : "") +
              IncidentPresentation.Evidence(sample));
        SetReadout(_signals, sample is null ? "Measurements unavailable while disconnected." : IncidentPresentation.Signals(sample));
        SetReadout(_drivers, sample is null ? "Driver and recording status unavailable while disconnected."
            : (sample.DriverTrace ? sample.Drivers.Count == 0 ? "No driver activity recorded." :
                string.Join("\r\n", sample.Drivers.Select(d => $"{d.Name}: DPC {d.DpcMs:0.00} ms; ISR {d.IsrMs:0.00} ms; max {d.MaxMs:0.00} ms"))
                : "Per-driver attribution is unavailable without admin. Overall interrupt measurements are still available.") +
              $"\r\n\r\nWPR mode: {sample.Capture.Mode}\r\nWPR state: {sample.Capture.State}\r\n" +
              (sample.Capture.State == "unavailable" ? "WPR deep traces require admin. Incident timelines still work.\r\n" : "") +
              $"Last WPR trace: {(sample.Capture.LastFile.Length > 0 ? sample.Capture.LastFile : "None")}");
        UpdateProcesses(sample);
        ServiceMessage[] recent = incidents.Take(3).ToArray();
        if (!_recent.Items.Cast<ListViewItem>().Select(i => i.Tag).SequenceEqual(recent))
        {
            _recent.BeginUpdate();
            _recent.Items.Clear();
            foreach (ServiceMessage incident in recent)
                _recent.Items.Add(new ListViewItem([IncidentPresentation.When(incident.Start), $"{IncidentPresentation.Kind(incident)}: {incident.Summary}"]) { Tag = incident });
            _recent.EndUpdate();
        }
    }

    /// <summary>Shows the union of all top lists, retaining selection by PID and leaving unmeasured entries blank.</summary>
    private void UpdateProcesses(ServiceMessage? sample)
    {
        if (_processes.Focused) return;
        int? selectedPid = _processes.SelectedItems.Count > 0 ? _processes.SelectedItems[0].Tag as int? : null;
        _processes.BeginUpdate();
        _processes.Items.Clear();
        if (sample is not null)
        {
            var all = sample.TopCpu.Concat(sample.TopHardFaults).Concat(sample.TopIo).Concat(sample.TopMemory)
                .DistinctBy(p => p.Pid).OrderByDescending(p => sample.Findings.Any(f => f.BlamesProcess && f.Culprit == p.Name)).ThenByDescending(p => p.Cpu);
            foreach (ProcessRow process in all)
            {
                ProcessRow? cpu = sample.TopCpu.FirstOrDefault(p => p.Pid == process.Pid);
                ProcessRow? faults = sample.TopHardFaults.FirstOrDefault(p => p.Pid == process.Pid);
                ProcessRow? io = sample.TopIo.FirstOrDefault(p => p.Pid == process.Pid);
                ProcessRow? memory = sample.TopMemory.FirstOrDefault(p => p.Pid == process.Pid);
                var row = new ListViewItem([process.Name, process.Pid.ToString(), cpu?.Cpu.ToString("0.0") ?? "",
                    faults?.HardFaults.ToString("0") ?? "", io is null ? "" : (io.IoBytes / BytesPerMb).ToString("0.0"),
                    memory is null ? "" : (memory.PrivateBytes / BytesPerMb).ToString("0"),
                    sample.Findings.Any(f => f.BlamesProcess && f.Culprit == process.Name) ? "Suspected" : ""]) { Tag = process.Pid };
                _processes.Items.Add(row);
                row.Selected = selectedPid == process.Pid;
            }
        }
        _processes.EndUpdate();
    }

    /// <summary>Clamps both dimensions to the working area; size stays stable as measurements change.</summary>
    public void ShowNear(Point anchor)
    {
        PerformAutoScale();
        Rectangle area = Screen.FromPoint(anchor).WorkingArea;
        MinimumSize = new Size(Math.Min(MinimumSize.Width, area.Width), Math.Min(MinimumSize.Height, area.Height));
        Size = new Size(Math.Min(Width, area.Width), Math.Min(Height, area.Height));
        Location = new Point(Math.Clamp(anchor.X - Width / 2, area.Left, Math.Max(area.Left, area.Right - Width)),
            Math.Clamp(anchor.Y - Height, area.Top, Math.Max(area.Top, area.Bottom - Height)));
        Show();
        Activate();
    }

    /// <summary>Preserves the user's live-view tab and size when dismissed.</summary>
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); }
        base.OnFormClosing(e);
    }

    /// <summary>Escape dismisses the live view without interrupting collection.</summary>
    protected override bool ProcessDialogKey(Keys keyData)
    {
        if (keyData == Keys.Escape) { Hide(); return true; }
        return base.ProcessDialogKey(keyData);
    }

    /// <summary>Creates a selectable and scrollable native text equivalent for diagnostic evidence.</summary>
    private static TextBox Readout(string name) => new()
    {
        Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill,
        BorderStyle = BorderStyle.None, AccessibleName = name, BackColor = SystemColors.Window
    };

    /// <summary>Keeps live updates from resetting a user's text selection or rewriting unchanged evidence.</summary>
    private static void SetReadout(TextBox box, string value)
    {
        if (box.Text == value || box.Focused) return;
        box.Text = value;
    }

    /// <summary>Creates a concise in-page section label rather than repeating the window title.</summary>
    private static Label Heading(string text) => new() { Text = text, AutoSize = true, Padding = new Padding(0, 6, 0, 4) };
}
