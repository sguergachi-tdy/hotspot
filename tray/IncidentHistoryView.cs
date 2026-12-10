namespace Hotspot.Tray;

/// <summary>A compact searchable incident index, not another diagnostics dashboard.</summary>
internal sealed class IncidentHistoryView : UserControl
{
    private readonly TextBox _search = new()
    {
        BorderStyle = BorderStyle.None, PlaceholderText = "Search",
        BackColor = DarkUi.Surface, ForeColor = DarkUi.Text, AccessibleName = "Search incidents"
    };
    private readonly Panel _searchRow = new() { Dock = DockStyle.Top, Height = 40 + DarkUi.SectionGap, Padding = new Padding(0, 0, 0, DarkUi.SectionGap) };
    private readonly IncidentList _list = new();
    private readonly Label _status = new DarkLabel { Height = 24, AutoEllipsis = true, ForeColor = DarkUi.Muted, Visible = false };
    private readonly FlowLayoutPanel _actions = new() { Height = 32, WrapContents = false };
    private readonly Label _clearWarning = new DarkLabel
    {
        Text = "Keeps WPR traces", ForeColor = DarkUi.Muted, Anchor = AnchorStyles.Left, Margin = Padding.Empty, Visible = false
    };
    private List<ServiceMessage> _incidents = [];
    private bool _ready = true;
    private string _captureStatus = "";
    private readonly Font _iconFont = DarkUi.IconFont();
    /// <summary>How long Clear waits for its confirming second click before reverting.</summary>
    private const int ConfirmWindowMs = 5_000;
    private const string ClearText = "Clea&r";
    private const string ConfirmText = "Confirm clea&r";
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
        _searchRow.Controls.Add(searchPanel);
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
        _actions.Controls.Add(DarkUi.Action("&Files", openFolder));
        // Deleting history cannot be undone, so the first click only arms Clear; a second click within the window confirms.
        _clear = DarkUi.Action(ClearText, () =>
        {
            if (!Confirming) { ArmClear(); return; }
            DisarmClear();
            clear();
        });
        _clear.AccessibleName = "Clear incidents";
        _clear.AccessibleDescription = "Deletes incidents and timelines. Keeps WPR traces.";
        _clear.Enabled = false;
        _actions.Controls.Add(_clear);
        _actions.Controls.Add(_clearWarning);
        _confirmTimer.Tick += (_, _) => DisarmClear();
        VisibleChanged += (_, _) => { if (!Visible) DisarmClear(); };
        Controls.Add(_list);
        Controls.Add(_searchRow);
        Controls.Add(_status);
        Controls.Add(_actions);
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

    /// <summary>Keeps the actions below whole results without reserving space for an empty status line.</summary>
    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        if (_searchRow is null || _list is null || _status is null || _actions is null) return;
        int statusHeight = _status.Text.Length == 0 ? 0 : _status.Height + DarkUi.Scale(DarkUi.SectionGap, DeviceDpi);
        int available = Math.Max(0, ClientSize.Height - _searchRow.Bottom - _actions.Height - statusHeight);
        _list.FitRows(new Rectangle(0, _searchRow.Bottom, ClientSize.Width, available));
        _status.SetBounds(0, _list.Bottom, ClientSize.Width, _status.Height);
        _actions.SetBounds(0, _list.Bottom + statusHeight, ClientSize.Width, _actions.Height);
        int width = TextRenderer.MeasureText(_clearWarning.Text, _clearWarning.Font, Size.Empty,
            TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;
        _clearWarning.Size = new Size(width, DarkUi.LineHeight(_clearWarning.Font, DeviceDpi));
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
        _ready = ready;
        _captureStatus = status;
        RefreshStatus();
    }

    /// <summary>Reserves a line only for a message that is actually being shown.</summary>
    private void RefreshStatus(bool countChanged = false)
    {
        string text = _captureStatus.Length > 0 ? _captureStatus
            : _list.Count == 0 ? _incidents.Count == 0 ? "No incidents yet" : "No matches"
            : _ready ? "" : "Offline / saved incidents available";
        bool show = text.Length > 0;
        bool visibilityChanged = (_status.Text.Length > 0) != show;
        _status.Text = text;
        _status.Visible = show;
        if (countChanged || visibilityChanged) PerformLayout();
    }

    /// <summary>Whether Clear has been clicked once and is waiting for its confirming click.</summary>
    private bool Confirming => _confirmTimer.Enabled;

    /// <summary>Arms Clear without moving the button away from the pointer.</summary>
    private void ArmClear()
    {
        _clear.Text = ConfirmText;
        _clear.ForeColor = DarkUi.Accent;
        _confirmTimer.Start();
        _clearWarning.Visible = true;
    }

    /// <summary>Returns Clear to its resting state without deleting anything.</summary>
    private void DisarmClear()
    {
        if (!Confirming) return;
        _confirmTimer.Stop();
        _clear.Text = ClearText;
        _clear.ForeColor = DarkUi.Text;
        _clearWarning.Visible = false;
    }

    /// <summary>Searches the displayed culprit, finding names and categories in addition to the stored summary.</summary>
    internal static bool Matches(ServiceMessage incident, string search) =>
        IncidentPresentation.Who(incident).Contains(search.Trim(), StringComparison.OrdinalIgnoreCase) ||
        incident.Summary.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase) ||
        incident.Findings.Any(f => $"{f.Category} {f.Culprit} {f.Detail}".Contains(search.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Refreshes only the filtered index, leaving each row's full report one click away.</summary>
    private void Rebuild()
    {
        int previousCount = _list.Count;
        _list.SetItems(_incidents.Where(i => Matches(i, _search.Text)));
        RefreshStatus(previousCount != _list.Count);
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
