namespace Hotspot.Tray;

/// <summary>A compact searchable incident index, not another diagnostics dashboard.</summary>
internal sealed class IncidentHistoryView : UserControl
{
    private const int WsExComposited = 0x02000000;
    private readonly TextBox _search = new()
    {
        Dock = DockStyle.Fill, BorderStyle = BorderStyle.None,
        BackColor = DarkUi.Surface, ForeColor = DarkUi.Text, AccessibleName = "Search incidents"
    };
    private readonly IncidentList _list = new() { Dock = DockStyle.Fill };
    private readonly Label _status = new DarkLabel { Dock = DockStyle.Bottom, Height = 24, AutoEllipsis = true, ForeColor = DarkUi.Muted };
    private List<ServiceMessage> _incidents = [];

    /// <summary>Composites the native list's erase and row paints together; ListBox's own DC class cannot use this style directly.</summary>
    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams parameters = base.CreateParams;
            parameters.ExStyle |= WsExComposited;
            return parameters;
        }
    }

    /// <summary>Embeds search, row activation, and file recovery inside the tray popup.</summary>
    public IncidentHistoryView(Action<ServiceMessage> showTimeline, Action openFolder)
    {
        SuspendLayout();
        AutoScaleMode = AutoScaleMode.Inherit;
        BackColor = DarkUi.Background;
        ForeColor = DarkUi.Text;
        Dock = DockStyle.Fill;
        var searchPanel = new Panel { Dock = DockStyle.Top, Height = 40, Padding = new Padding(8), BackColor = DarkUi.Surface };
        searchPanel.Controls.Add(_search);
        searchPanel.Controls.Add(new DarkLabel { Text = "Search", Dock = DockStyle.Left, Width = 72, ForeColor = DarkUi.Muted });
        var actions = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 40, Padding = new Padding(0, 8, 0, 0) };
        actions.Controls.Add(DarkUi.Action("&Files", openFolder));
        Controls.Add(_list);
        Controls.Add(searchPanel);
        Controls.Add(_status);
        Controls.Add(actions);
        _search.TextChanged += (_, _) => Rebuild();
        _search.KeyDown += (_, e) =>
        {
            if (e.KeyCode is not (Keys.Down or Keys.Enter)) return;
            _list.Focus();
            e.SuppressKeyPress = true;
            if (e.KeyCode == Keys.Enter && _list.Selected is { } incident) showTimeline(incident);
        };
        _list.OpenIncident += showTimeline;
        ResumeLayout(performLayout: true);
    }

    /// <summary>Retains the search and selected incident across reconnect replay and new captures.</summary>
    public void UpdateIncidents(IEnumerable<ServiceMessage> incidents)
    {
        _incidents = incidents.OrderByDescending(i => i.End).ToList();
        Rebuild();
    }

    /// <summary>Shows only meaningful progress or failure instead of permanent instructional copy.</summary>
    public void UpdateCaptureState(bool ready, string status)
    {
        _status.Text = status.Length > 0 ? status : _list.Count == 0 ? _incidents.Count == 0 ? "No incidents yet" : "No matches"
            : ready ? "" : "Offline / saved incidents available";
    }

    /// <summary>Searches finding names and categories in addition to the stored summary.</summary>
    internal static bool Matches(ServiceMessage incident, string search) =>
        incident.Summary.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase) ||
        incident.Findings.Any(f => $"{f.Category} {f.Culprit} {f.Detail}".Contains(search.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Refreshes only the filtered index, leaving each row's full report one click away.</summary>
    private void Rebuild()
    {
        _list.SetItems(_incidents.Where(i => Matches(i, _search.Text)));
        if (_list.Count == 0) _status.Text = _incidents.Count == 0 ? "No incidents yet" : "No matches";
        else if (_status.Text is "No incidents yet" or "No matches") _status.Text = "";
    }

    /// <summary>Ctrl+F focuses search without adding a separate toolbar.</summary>
    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == (Keys.Control | Keys.F)) { _search.Focus(); _search.SelectAll(); return true; }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    /// <summary>Moves keyboard focus into the in-place history search.</summary>
    public void FocusSearch() => _search.Focus();
}
