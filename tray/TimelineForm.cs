namespace Hotspot.Tray;

/// <summary>Incident details: explicit suspected causes, an accessible text equivalent, and scrollable timeline evidence.</summary>
internal sealed class TimelineForm : Form
{
    private const double BytesPerMb = 1024.0 * 1024.0;
    private readonly ServiceMessage _incident;
    private readonly TimelineChart _chart;
    private readonly TextBox _evidence = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, AccessibleName = "Suspected bottlenecks and measurements" };
    private readonly Label _scope = new() { Dock = DockStyle.Top, Height = 28, AutoEllipsis = true };

    /// <summary>Raised by the persistent history action.</summary>
    public event Action? HistoryRequested;
    /// <summary>Raised by the unavailable-file recovery action.</summary>
    public event Action? CapturesFolderRequested;

    /// <summary>Builds native actions and evidence around the existing small-multiple diagnostic chart.</summary>
    public TimelineForm(ServiceMessage incident)
    {
        _incident = incident;
        Text = $"Hotspot incident {IncidentPresentation.When(incident.Start)}";
        Font = new Font("Segoe UI", 10);
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(1000, 850);
        MinimumSize = new Size(740, 450);
        Size = new Size(Math.Min(Width, Screen.PrimaryScreen!.WorkingArea.Width), Math.Min(Height, Screen.PrimaryScreen.WorkingArea.Height));
        _chart = new TimelineChart(incident) { Dock = DockStyle.Top };
        var viewport = new Panel { Dock = DockStyle.Fill, AutoScroll = true, AccessibleName = "Scrollable incident timeline" };
        viewport.Controls.Add(_chart);
        var evidencePanel = new Panel { Dock = DockStyle.Top, Height = 170, Padding = new Padding(12, 4, 12, 8) };
        evidencePanel.Controls.Add(_evidence);
        evidencePanel.Controls.Add(_scope);
        var actions = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(8) };
        var history = new Button { Text = "Incident &history...", AutoSize = true };
        var peaks = new Button { Text = "Show saved &peaks", AutoSize = true };
        var copy = new Button { Text = "&Copy report", AutoSize = true };
        var folder = new Button { Text = "Captures &folder", AutoSize = true };
        actions.Controls.AddRange([history, peaks, copy, folder]);
        var title = new Label
        {
            Text = $"{IncidentPresentation.Kind(incident)} | {IncidentPresentation.Verdict(incident)} | {IncidentPresentation.Duration(incident)}",
            Dock = DockStyle.Top, Height = 34, Padding = new Padding(12, 6, 12, 0), AutoEllipsis = true
        };
        Controls.Add(viewport);
        Controls.Add(evidencePanel);
        Controls.Add(title);
        Controls.Add(actions);
        history.Click += (_, _) => HistoryRequested?.Invoke();
        peaks.Click += (_, _) => _chart.ShowPeaks();
        copy.Click += (_, _) => CopyReport();
        folder.Click += (_, _) => CapturesFolderRequested?.Invoke();
        _chart.SelectionChanged += UpdateEvidence;
        UpdateEvidence();
    }

    /// <summary>Fits the post-scaling window to its monitor while leaving the full chart scrollable.</summary>
    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        Rectangle area = Screen.FromControl(this).WorkingArea;
        MinimumSize = new Size(Math.Min(MinimumSize.Width, area.Width), Math.Min(MinimumSize.Height, area.Height));
        Size = new Size(Math.Min(Width, area.Width), Math.Min(Height, area.Height));
        Location = new Point(Math.Clamp(Left, area.Left, area.Right - Width), Math.Clamp(Top, area.Top, area.Bottom - Height));
    }

    /// <summary>Keeps the selected second's diagnosis and values together, separate from independent peaks.</summary>
    private void UpdateEvidence()
    {
        ServiceMessage? selected = _chart.SelectedSample;
        _scope.Text = selected is null ? "Suspected bottlenecks - incident overview" : $"Suspected bottlenecks - selected second {IncidentPresentation.When(selected.Time)}";
        _evidence.Text = selected is null
            ? $"{_incident.Summary}\r\n\r\n{IncidentPresentation.Evidence(_incident)}\r\n\r\nTimeline: {_incident.Timeline}"
            : $"{selected.Summary}\r\n\r\n{IncidentPresentation.Evidence(selected)}\r\n\r\n{IncidentPresentation.Signals(selected)}\r\n\r\n" +
              "Processes observed (not necessarily causes):\r\n" +
              string.Join("\r\n", selected.TopCpu.Concat(selected.TopHardFaults).Concat(selected.TopIo).Concat(selected.TopMemory)
                  .DistinctBy(p => p.Pid)
                  .Select(p => $"{p.Name} (PID {p.Pid}): CPU {p.Cpu:0.0}%; faults {p.HardFaults:0}/s; I/O {p.IoBytes / BytesPerMb:0.0} MB/s; private {p.PrivateBytes / BytesPerMb:0} MB"));
    }

    /// <summary>Copies the evidence currently under inspection for later comparison or a support report.</summary>
    private void CopyReport()
    {
        try
        {
            Clipboard.SetText($"Hotspot - {IncidentPresentation.When(_incident.Start)}\r\n{_scope.Text}\r\n{_evidence.Text}");
        }
        catch (System.Runtime.InteropServices.ExternalException e)
        {
            TrayLog.Write($"copy incident report failed: {e.Message}");
            MessageBox.Show(this, "The clipboard is busy. Select the evidence text and copy it, or try again.", "Hotspot", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    /// <summary>Escape closes only this viewer; collection and history remain available.</summary>
    protected override bool ProcessDialogKey(Keys keyData)
    {
        if (keyData == Keys.Escape) { Close(); return true; }
        return base.ProcessDialogKey(keyData);
    }
}
