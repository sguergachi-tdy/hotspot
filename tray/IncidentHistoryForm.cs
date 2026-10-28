namespace Hotspot.Tray;

/// <summary>Searchable, keyboard-accessible index of retained incidents, independent of live status.</summary>
internal sealed class IncidentHistoryForm : Form
{
    private readonly TextBox _search = new() { PlaceholderText = "Search process, driver, or summary", Dock = DockStyle.Fill, AccessibleName = "Search incidents" };
    private readonly ComboBox _filter = new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Right, Width = 150, AccessibleName = "Incident type" };
    private readonly ListView _list = new() { View = View.Details, FullRowSelect = true, HideSelection = false, MultiSelect = false, Dock = DockStyle.Fill, AccessibleName = "Incident history" };
    private readonly TextBox _preview = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Bottom, Height = 115, AccessibleName = "Selected incident evidence" };
    private readonly Label _status = new() { AutoSize = true, Padding = new Padding(0, 8, 0, 8), Dock = DockStyle.Bottom };
    private readonly Button _open = new() { Text = "&Open timeline", AutoSize = true, Enabled = false };
    private readonly Button _capture = new() { Text = "&Capture now", AutoSize = true };
    private readonly Label _captureStatus = new() { Dock = DockStyle.Bottom, Height = 40, AutoEllipsis = true, AccessibleName = "Capture status" };
    private readonly Action<ServiceMessage> _showTimeline;
    private List<ServiceMessage> _incidents = [];

    /// <summary>Creates one reusable history window; all actions use the tray's existing routes.</summary>
    public IncidentHistoryForm(Action<ServiceMessage> showTimeline, Action capture, Action openFolder)
    {
        _showTimeline = showTimeline;
        Text = "Hotspot - Incident history";
        Font = new Font("Segoe UI", 10);
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(1000, 650);
        MinimumSize = new Size(640, 450);
        Padding = new Padding(16);
        _list.Columns.Add("When", 190);
        _list.Columns.Add("Type", 145);
        _list.Columns.Add("Verdict", 155);
        _list.Columns.Add("Duration", 80);
        _list.Columns.Add("Summary", 350);
        _list.Columns.Add("Timeline", 110);
        _filter.Items.AddRange(["All incidents", "Manual captures", "Automatic incidents", "Stalls"]);
        _filter.SelectedIndex = 0;
        var filters = new Panel { Dock = DockStyle.Top, Height = 40, Padding = new Padding(0, 0, 0, 10) };
        filters.Controls.Add(_search);
        filters.Controls.Add(_filter);
        filters.Controls.Add(new Label { Text = "Search:", Dock = DockStyle.Left, AutoSize = true, Padding = new Padding(0, 4, 8, 0) });
        var actions = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(0, 8, 0, 0) };
        var folder = new Button { Text = "Open captures &folder", AutoSize = true };
        actions.Controls.AddRange([_open, _capture, folder]);
        Controls.Add(_list);
        Controls.Add(filters);
        Controls.Add(_preview);
        Controls.Add(_status);
        Controls.Add(_captureStatus);
        Controls.Add(actions);
        _search.TextChanged += (_, _) => Rebuild();
        _filter.SelectedIndexChanged += (_, _) => Rebuild();
        _list.SelectedIndexChanged += (_, _) => SelectIncident();
        _list.ItemActivate += (_, _) => OpenSelected();
        _open.Click += (_, _) => OpenSelected();
        _capture.Click += (_, _) => capture();
        folder.Click += (_, _) => openFolder();
        Activated += (_, _) => Rebuild();
    }

    /// <summary>Updates retained metadata; preserves the user's search, filter, and selected incident.</summary>
    public void UpdateIncidents(IEnumerable<ServiceMessage> incidents)
    {
        _incidents = incidents.OrderByDescending(i => i.End).ToList();
        Rebuild();
    }

    /// <summary>Keeps capture availability and progress consistent with the tray and live view.</summary>
    public void UpdateCaptureState(bool ready, bool pending, string status)
    {
        _capture.Enabled = ready && !pending;
        _capture.Text = pending ? "Saving capture..." : "&Capture now";
        _captureStatus.Text = status.Length > 0 ? status : ready
            ? "Capture now saves recent measurements and opens the viewer."
            : "Collector not ready. Saved incidents remain available while reconnecting.";
    }

    /// <summary>Filters the incident metadata, including finding names not present in the summary.</summary>
    internal static bool Matches(ServiceMessage incident, string search, int filter) =>
        (filter switch { 1 => incident.Marked, 2 => !incident.Marked, 3 => incident.Stall, _ => true }) &&
        (incident.Summary.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase) ||
         incident.Findings.Any(f => $"{f.Culprit} {f.Detail}".Contains(search.Trim(), StringComparison.OrdinalIgnoreCase)));

    /// <summary>Rebuilds only when incident metadata or filter changes, never on every live sample.</summary>
    private void Rebuild()
    {
        ServiceMessage? selected = Selected;
        ServiceMessage? top = _list.TopItem?.Tag as ServiceMessage;
        _list.BeginUpdate();
        try
        {
            _list.Items.Clear();
            foreach (ServiceMessage incident in _incidents.Where(i => Matches(i, _search.Text, _filter.SelectedIndex)))
            {
                var row = new ListViewItem([
                    IncidentPresentation.When(incident.Start), IncidentPresentation.Kind(incident),
                    IncidentPresentation.Verdict(incident), IncidentPresentation.Duration(incident), incident.Summary,
                    string.IsNullOrEmpty(incident.Timeline) ? "Not saved" : File.Exists(incident.Timeline) ? "Saved" : "Unavailable"
                ]) { Tag = incident };
                _list.Items.Add(row);
                if (selected is not null && incident.Start == selected.Start && incident.End == selected.End && incident.Marked == selected.Marked)
                    row.Selected = true;
            }
            if (_list.SelectedItems.Count == 0 && _list.Items.Count > 0) _list.Items[0].Selected = true;
            ListViewItem? previousTop = _list.Items.Cast<ListViewItem>().FirstOrDefault(row =>
                row.Tag is ServiceMessage incident && top is not null &&
                incident.Start == top.Start && incident.End == top.End && incident.Marked == top.Marked);
            if (previousTop is not null) _list.TopItem = previousTop;
        }
        finally
        {
            _list.EndUpdate();
        }
        _status.Text = _incidents.Count == 0
            ? "No incidents yet. Capture now when you feel lag, or wait for an automatic detection."
            : $"{_list.Items.Count} of {_incidents.Count} incidents. Newest 50 retained; older timeline files may be unavailable.";
        if (_list.Items.Count == 0) _list.AccessibleDescription = _status.Text;
        SelectIncident();
    }

    /// <summary>Current list selection, also used by keyboard activation.</summary>
    private ServiceMessage? Selected => _list.SelectedItems.Count > 0 ? _list.SelectedItems[0].Tag as ServiceMessage : null;

    /// <summary>Shows full, selectable evidence instead of truncating long summaries in the list.</summary>
    private void SelectIncident()
    {
        _open.Enabled = Selected is not null;
        _preview.Text = Selected is { } incident
            ? $"{IncidentPresentation.When(incident.Start)} | {IncidentPresentation.Kind(incident)}\r\n{incident.Summary}\r\n\r\n{IncidentPresentation.Evidence(incident)}"
            : "No matching incidents. Clear the search or choose a different incident type.";
    }

    /// <summary>Keeps the initial window inside the current monitor after DPI scaling.</summary>
    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        Rectangle area = Screen.FromControl(this).WorkingArea;
        MinimumSize = new Size(Math.Min(MinimumSize.Width, area.Width), Math.Min(MinimumSize.Height, area.Height));
        Size = new Size(Math.Min(Width, area.Width), Math.Min(Height, area.Height));
        Location = new Point(Math.Clamp(Left, area.Left, area.Right - Width), Math.Clamp(Top, area.Top, area.Bottom - Height));
    }

    /// <summary>Uses the shared viewer, including its explicit unavailable-file recovery message.</summary>
    private void OpenSelected()
    {
        if (Selected is { } incident) _showTimeline(incident);
    }

    /// <summary>Ctrl+F searches; Esc closes. Standard list arrow and Enter behavior remains available.</summary>
    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == (Keys.Control | Keys.F)) { _search.Focus(); _search.SelectAll(); return true; }
        if (keyData == Keys.Escape) { Close(); return true; }
        return base.ProcessCmdKey(ref msg, keyData);
    }
}
