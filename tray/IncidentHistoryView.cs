namespace Hotspot.Tray;

/// <summary>A compact searchable incident index, not another diagnostics dashboard.</summary>
internal sealed class IncidentHistoryView : UserControl
{
    private readonly TextBox _search = new()
    {
        BorderStyle = BorderStyle.None, PlaceholderText = "Search",
        BackColor = DarkUi.Surface, ForeColor = DarkUi.Text, AccessibleName = "Search incidents"
    };
    private readonly IncidentList _list = new() { Dock = DockStyle.Fill };
    private readonly Label _status = new DarkLabel { Dock = DockStyle.Bottom, Height = 24, AutoEllipsis = true, ForeColor = DarkUi.Muted };
    private List<ServiceMessage> _incidents = [];
    private readonly Font _iconFont = DarkUi.IconFont();
    /// <summary>How long Clear waits for its confirming second click before reverting.</summary>
    private const int ConfirmWindowMs = 5_000;
    private const string ClearText = "Clea&r";
    private const string ConfirmText = "Confirm clea&r";
    private const string ConfirmStatus = "Deletes incidents and timelines; keeps WPR traces";
    private readonly Button _clear;
    private readonly System.Windows.Forms.Timer _confirmTimer = new() { Interval = ConfirmWindowMs };

    /// <summary>Embeds search, row activation, file recovery and a confirmed Clear inside the tray popup.</summary>
    public IncidentHistoryView(Action<ServiceMessage> showTimeline, Action openFolder, Action clear)
    {
        SuspendLayout();
        AutoScaleMode = AutoScaleMode.Inherit;
        BackColor = DarkUi.Background;
        ForeColor = DarkUi.Text;
        Dock = DockStyle.Fill;
        var searchPanel = new Panel { Dock = DockStyle.Fill, BackColor = DarkUi.Surface, Cursor = Cursors.IBeam };
        // The field and the results are separate sections; rows start flush, so the gap lives here.
        var searchRow = new Panel { Dock = DockStyle.Top, Height = 40 + DarkUi.SectionGap, Padding = new Padding(0, 0, 0, DarkUi.SectionGap) };
        searchRow.Controls.Add(searchPanel);
        searchPanel.Controls.Add(_search);
        Rectangle IconBounds() => new(0, 0, 4 * DarkUi.Scale(DarkUi.Grid, searchPanel.DeviceDpi), searchPanel.Height);
        // A single-line TextBox is one glyph line tall; center it so the query sits on the field's optical middle.
        searchPanel.Layout += (_, _) =>
        {
            int left = IconBounds().Right;
            _search.SetBounds(left, (searchPanel.Height - _search.Height) / 2,
                searchPanel.Width - left - DarkUi.Scale(DarkUi.Grid, searchPanel.DeviceDpi), _search.Height);
        };
        searchPanel.Paint += (_, e) => DarkUi.Write(e.Graphics, DarkUi.SearchIcon, _iconFont, IconBounds(), DarkUi.Muted, TextFormatFlags.HorizontalCenter);
        searchPanel.MouseDown += (_, _) => _search.Focus();
        var actions = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 40, Padding = new Padding(0, 8, 0, 0) };
        actions.Controls.Add(DarkUi.Action("&Files", openFolder));
        // Deleting history cannot be undone, so the first click only arms Clear; a second click within the window confirms.
        _clear = DarkUi.Action(ClearText, () =>
        {
            if (!Confirming) { ArmClear(); return; }
            DisarmClear();
            clear();
        });
        _clear.AccessibleName = "Clear incidents";
        _clear.Enabled = false;
        actions.Controls.Add(_clear);
        _confirmTimer.Tick += (_, _) => DisarmClear();
        VisibleChanged += (_, _) => { if (!Visible) DisarmClear(); };
        Controls.Add(_list);
        Controls.Add(searchRow);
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
        _clear.Enabled = _incidents.Count > 0;
        if (!_clear.Enabled) DisarmClear();
        Rebuild();
    }

    /// <summary>Shows only meaningful progress or failure instead of permanent instructional copy.</summary>
    public void UpdateCaptureState(bool ready, string status)
    {
        if (Confirming) return; // Keep the warning visible until Clear is confirmed or times out.
        _status.Text = status.Length > 0 ? status : _list.Count == 0 ? _incidents.Count == 0 ? "No incidents yet" : "No matches"
            : ready ? "" : "Offline / saved incidents available";
    }

    /// <summary>Whether Clear has been clicked once and is waiting for its confirming click.</summary>
    private bool Confirming => _confirmTimer.Enabled;

    /// <summary>Arms Clear and states exactly what a confirming click deletes.</summary>
    private void ArmClear()
    {
        _clear.Text = ConfirmText;
        _clear.ForeColor = DarkUi.Accent;
        _status.Text = ConfirmStatus;
        _confirmTimer.Start();
    }

    /// <summary>Returns Clear to its resting state, restoring the normal status line.</summary>
    private void DisarmClear()
    {
        if (!Confirming) return;
        _confirmTimer.Stop();
        _clear.Text = ClearText;
        _clear.ForeColor = DarkUi.Text;
        _status.Text = "";
        Rebuild();
    }

    /// <summary>Searches the displayed culprit, finding names and categories in addition to the stored summary.</summary>
    internal static bool Matches(ServiceMessage incident, string search) =>
        IncidentPresentation.Who(incident).Contains(search.Trim(), StringComparison.OrdinalIgnoreCase) ||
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

    /// <summary>Filters history to <paramref name="query"/>, such as a cause chosen in Top causes.</summary>
    public void Search(string query) => _search.Text = query;

    /// <summary>Releases the owned icon font.</summary>
    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing) { _iconFont.Dispose(); _confirmTimer.Dispose(); }
    }
}
