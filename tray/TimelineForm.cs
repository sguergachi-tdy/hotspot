namespace Hotspot.Tray;

/// <summary>A dark incident report: one diagnosis above aligned small multiples, with detail on inspection.</summary>
internal sealed class TimelineForm : DarkWindow
{
    private readonly ServiceMessage _incident;
    private readonly TimelineChart _chart;
    private readonly DiagnosisView _diagnosis = new() { Dock = DockStyle.Top };
    private readonly Label _status = new DarkLabel { Dock = DockStyle.Bottom, Height = 24, AutoEllipsis = true, ForeColor = DarkUi.Muted };

    /// <summary>Raised by the report's history action.</summary>
    public event Action? HistoryRequested;
    /// <summary>Raised by the file-recovery action.</summary>
    public event Action? CapturesFolderRequested;

    /// <summary>Keeps the useful incident graphs, removes the Windows frame and verbose duplicated evidence.</summary>
    public TimelineForm(ServiceMessage incident)
        : base($"hotspot / {IncidentPresentation.When(incident.Start)} / {IncidentPresentation.Duration(incident)}", new Size(816, 576))
    {
        _incident = incident;
        MinimumSize = new Size(680, 544);
        _chart = new TimelineChart(incident) { Dock = DockStyle.Fill };
        var actions = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 40, Padding = new Padding(0, 8, 0, 0) };
        actions.Controls.Add(DarkUi.Action("&History", () => HistoryRequested?.Invoke()));
        actions.Controls.Add(DarkUi.Action("&Peaks", _chart.ShowPeaks));
        actions.Controls.Add(DarkUi.Action("&Copy report", CopyReport));
        actions.Controls.Add(DarkUi.Action("&Files", () => CapturesFolderRequested?.Invoke()));
        Controls.Add(_chart);
        Controls.Add(_diagnosis);
        Controls.Add(_status);
        Controls.Add(actions);
        _chart.SelectionChanged += UpdateEvidence;
        UpdateEvidence();
        ResumeLayout(performLayout: true);
    }

    /// <summary>The diagnosis follows the selected second instead of pairing a current actor with unrelated peaks.</summary>
    private void UpdateEvidence()
    {
        _diagnosis.ShowDiagnosis(_chart.SelectedSample ?? _incident);
        _status.Text = _chart.Error is null ? "" : "Summary retained / open Files for saved captures";
    }

    /// <summary>Preserves all findings and observed processes for sharing without putting the dump on screen.</summary>
    private void CopyReport()
    {
        ServiceMessage current = _chart.SelectedSample ?? _incident;
        string scope = _chart.SelectedSample is null ? "Incident overview" : $"Selected second {IncidentPresentation.When(current.Time)}";
        string findings = current.Findings.Count > 0
            ? string.Join("\r\n", current.Findings.Select(f => $"{f.Culprit}: {f.Detail}"))
            : IncidentPresentation.Evidence(current);
        string signals = _chart.SelectedSample is null
            ? $"Peak app wake: {_incident.PeakNormalLateMs:0} ms; critical wake: {_incident.PeakRtLateMs:0.0} ms"
            : $"CPU {current.Cpu:0}%; memory {current.MemoryLoad:0}%; paging {current.HardFaults:0}/s; " +
              $"disk {(current.DiskLatencyMs < 0 ? "not measured" : $"{current.DiskLatencyMs:0} ms")}; core DPC/ISR {current.MaxCoreInterrupt:0}%";
        try
        {
            Clipboard.SetText($"Hotspot / {IncidentPresentation.When(_incident.Start)} / {IncidentPresentation.Duration(_incident)}\r\n" +
                $"{scope}\r\nSuspected findings, not proof of cause:\r\n{findings}\r\n{signals}\r\nTimeline: {_incident.Timeline}");
            _status.Text = "Report copied";
        }
        catch (System.Runtime.InteropServices.ExternalException e)
        {
            TrayLog.Write($"copy incident report failed: {e.Message}");
            _status.Text = "Clipboard busy / try Copy report again";
        }
    }
}
