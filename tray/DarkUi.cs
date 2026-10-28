namespace Hotspot.Tray;

/// <summary>One restrained dark palette and mono type scale for every Hotspot surface.</summary>
internal static class DarkUi
{
    public const int Grid = 8;
    public const float TitlePt = 16;
    public const float BodyPt = 10;
    public const float MetaPt = 9;
    public const string CloseIcon = "\uE8BB";
    public static readonly Color Background = Color.FromArgb(20, 22, 25);
    public static readonly Color Surface = Color.FromArgb(29, 32, 37);
    public static readonly Color Border = Color.FromArgb(48, 53, 61);
    public static readonly Color Text = Color.FromArgb(230, 233, 239);
    public static readonly Color Muted = Color.FromArgb(163, 172, 185);
    public static readonly Color Accent = Color.FromArgb(230, 181, 108);
    private static readonly string FontName = FontFamily.Families.Any(f => f.Name == "Cascadia Mono") ? "Cascadia Mono" : "Consolas";

    /// <summary>Creates an owned font; callers dispose it with their window or control.</summary>
    public static Font Mono(float size = BodyPt, FontStyle style = FontStyle.Regular) => new(FontName, size, style);

    /// <summary>Uses the Windows icon font, with MDL2 compatibility on systems without Fluent Icons.</summary>
    public static Font IconFont() => new(FontFamily.Families.Any(f => f.Name == "Segoe Fluent Icons")
        ? "Segoe Fluent Icons" : "Segoe MDL2 Assets", BodyPt);

    /// <summary>Creates a quiet flat action with native focus and keyboard activation.</summary>
    public static Button Action(string text, Action click, bool primary = false)
    {
        var button = new DarkButton
        {
            Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, MinimumSize = new Size(0, 32),
            FlatStyle = FlatStyle.Flat, BackColor = primary ? Border : Background, ForeColor = Text,
            Padding = new Padding(8, 0, 8, 0), Margin = new Padding(0, 0, 8, 0),
            UseVisualStyleBackColor = false, Cursor = Cursors.Hand
        };
        button.FlatAppearance.BorderSize = 0;
        button.FlatAppearance.MouseOverBackColor = Border;
        button.FlatAppearance.MouseDownBackColor = Surface;
        button.Click += (_, _) => click();
        return button;
    }

    /// <summary>Creates an underlined page selector with native mutually exclusive selection and keyboard navigation.</summary>
    public static RadioButton Tab(string text)
    {
        var tab = new DarkTab
        {
            Text = text, Appearance = Appearance.Button, AutoSize = true, MinimumSize = new Size(0, 32),
            FlatStyle = FlatStyle.Flat, BackColor = Background, ForeColor = Muted,
            Padding = new Padding(0, 0, 16, 0), Margin = new Padding(0, 0, 8, 0),
            TextAlign = ContentAlignment.MiddleCenter, UseVisualStyleBackColor = false, Cursor = Cursors.Hand
        };
        tab.FlatAppearance.BorderSize = 0;
        tab.FlatAppearance.CheckedBackColor = Background;
        tab.FlatAppearance.MouseOverBackColor = Surface;
        tab.FlatAppearance.MouseDownBackColor = Border;
        tab.CheckedChanged += (_, _) =>
        {
            tab.ForeColor = tab.Checked ? Text : Muted;
            tab.Invalidate();
        };
        return tab;
    }

    /// <summary>Rounds measured hit targets to the same DPI-scaled grid without guessing glyph widths.</summary>
    private static Size GridSize(Size measured, int dpi)
    {
        int step = Math.Max(1, (int)Math.Round(Grid * dpi / 96.0));
        return new Size((measured.Width + step - 1) / step * step, Math.Max(measured.Height, 4 * step));
    }

    /// <summary>Draws page selection as text and an underline, never as an action-button box.</summary>
    private sealed class DarkTab : RadioButton
    {
        /// <summary>Uses the same measured grid as actions while retaining native radio-group behavior.</summary>
        public override Size GetPreferredSize(Size proposedSize) => GridSize(base.GetPreferredSize(proposedSize), DeviceDpi);

        /// <summary>Aligns tab text to the page's text origin and makes selection and focus explicit.</summary>
        protected override void OnPaint(PaintEventArgs e)
        {
            bool hover = ClientRectangle.Contains(PointToClient(Cursor.Position));
            e.Graphics.Clear(hover ? Surface : Background);
            Write(e.Graphics, Text.Replace("&", ""), Font,
                new Rectangle(0, 0, Width - Padding.Right, Height), ForeColor);
            if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(e.Graphics, ClientRectangle, DarkUi.Text, Background);
            if (!Checked) return;
            int thickness = Math.Max(1, (int)Math.Round(2 * DeviceDpi / 96.0));
            using var brush = new SolidBrush(Accent);
            int textWidth = TextRenderer.MeasureText(Text.Replace("&", ""), Font, Size.Empty, TextFormatFlags.NoPadding).Width;
            e.Graphics.FillRectangle(brush, 0, Height - thickness, Math.Min(textWidth, Width), thickness);
        }
    }

    /// <summary>Keeps disabled action text readable instead of native black-on-charcoal rendering.</summary>
    private sealed class DarkButton : Button
    {
        /// <summary>Measures real glyphs, then rounds the hit target to the monitor's spacing grid.</summary>
        public override Size GetPreferredSize(Size proposedSize) => GridSize(base.GetPreferredSize(proposedSize), DeviceDpi);

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Enabled) { base.OnPaint(e); return; }
            e.Graphics.Clear(BackColor);
            if (FlatAppearance.BorderSize > 0)
            {
                using var border = new Pen(Muted, FlatAppearance.BorderSize);
                e.Graphics.DrawRectangle(border, 0, 0, Width - 1, Height - 1);
            }
            DarkUi.Write(e.Graphics, Text.Replace("&", ""), Font, ClientRectangle, DarkUi.Muted, TextFormatFlags.HorizontalCenter);
        }
    }

    /// <summary>Paints consistent single-line text with explicit ellipsis, never leaking outside its bounds.</summary>
    public static void Write(Graphics g, string text, Font font, Rectangle bounds, Color color,
        TextFormatFlags alignment = TextFormatFlags.Left) =>
        TextRenderer.DrawText(g, text, font, bounds, color,
            alignment | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.VerticalCenter);

    /// <summary>Styles the tray menu and its dropdowns without white native chrome.</summary>
    public static void StyleMenu(ToolStrip menu, Font font)
    {
        menu.Font = font;
        menu.BackColor = Background;
        menu.ForeColor = Text;
        menu.Renderer = new ToolStripProfessionalRenderer(new MenuColors());
        foreach (ToolStripMenuItem item in menu.Items.OfType<ToolStripMenuItem>())
        {
            item.ForeColor = Text;
            if (item.HasDropDownItems) StyleMenu(item.DropDown, font);
        }
    }

    /// <summary>Overrides native menu gradients, selection, and separator colors.</summary>
    private sealed class MenuColors : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => Background;
        public override Color ImageMarginGradientBegin => Background;
        public override Color ImageMarginGradientMiddle => Background;
        public override Color ImageMarginGradientEnd => Background;
        public override Color MenuItemSelected => Surface;
        public override Color MenuItemBorder => Border;
        public override Color MenuItemSelectedGradientBegin => Surface;
        public override Color MenuItemSelectedGradientEnd => Surface;
        public override Color MenuBorder => Border;
        public override Color SeparatorDark => Border;
        public override Color SeparatorLight => Background;
        public override Color CheckBackground => Surface;
        public override Color CheckSelectedBackground => Surface;
    }
}

/// <summary>Left-aligned text uses the same unpadded glyph origin as the custom graphs and incident rows.</summary>
internal sealed class DarkLabel : Label
{
    /// <summary>Avoids native font-dependent side bearings that shift the text off its control's grid anchor.</summary>
    protected override void OnPaint(PaintEventArgs e)
    {
        Rectangle bounds = new(Padding.Left, Padding.Top,
            Math.Max(0, Width - Padding.Horizontal), Math.Max(0, Height - Padding.Vertical));
        TextRenderer.DrawText(e.Graphics, Text, Font, bounds, ForeColor,
            TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis);
    }
}

/// <summary>Borderless, draggable dark window with a visible close action and native edge resizing.</summary>
internal class DarkWindow : Form
{
    private const int WmNcHitTest = 0x0084;
    private const int HtCaption = 2;
    private const int HtLeft = 10;
    private const int HtRight = 11;
    private const int HtTop = 12;
    private const int HtTopLeft = 13;
    private const int HtTopRight = 14;
    private const int HtBottom = 15;
    private const int HtBottomLeft = 16;
    private const int HtBottomRight = 17;
    private readonly Button _close;
    private readonly Font _mono;
    private readonly Font _meta = DarkUi.Mono(DarkUi.MetaPt);
    private readonly Font _iconFont = DarkUi.IconFont();

    /// <summary>Initializes a single visual system without an OS title bar or nested toolbars.</summary>
    protected DarkWindow(string title, Size size)
    {
        SuspendLayout();
        Text = title;
        FormBorderStyle = FormBorderStyle.None;
        BackColor = DarkUi.Background;
        ForeColor = DarkUi.Text;
        _mono = DarkUi.Mono();
        Font = _mono;
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterScreen;
        Size = size;
        MinimumSize = new Size(384, 256);
        Padding = new Padding(24, 48, 24, 16);
        DoubleBuffered = true;
        _close = DarkUi.Action(DarkUi.CloseIcon, Close);
        _close.Font = _iconFont;
        _close.Padding = Padding.Empty;
        _close.AccessibleName = "Close";
        _close.AutoSize = false;
        _close.Size = new Size(32, 32);
        _close.TabStop = true;
        Controls.Add(_close);
        // Derived windows resume only after their content exists, so DPI scaling happens once for the complete grid.
    }

    /// <summary>Converts logical pixels consistently for custom layout.</summary>
    protected int Px(int value) => (int)Math.Round(value * DeviceDpi / 96.0);

    /// <summary>Positions the only window-chrome control above the content.</summary>
    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        if (_close is null) return;
        _close.Bounds = new Rectangle(Width - Px(48), Px(8), Px(32), Px(32));
        _close.BringToFront();
    }

    /// <summary>Paints a subtle perimeter and one compact draggable title.</summary>
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var border = new Pen(DarkUi.Border);
        e.Graphics.DrawRectangle(border, 0, 0, Width - 1, Height - 1);
        DarkUi.Write(e.Graphics, Text, _meta, new Rectangle(Px(24), Px(8), Width - Px(96), Px(32)), DarkUi.Muted);
    }

    /// <summary>Supports moving and resizing without adding the Windows nonclient frame.</summary>
    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        if (m.Msg != WmNcHitTest || m.Result != (IntPtr)1) return;
        long packed = m.LParam.ToInt64();
        Point p = PointToClient(new Point(unchecked((short)packed), unchecked((short)(packed >> 16))));
        int grip = Px(8);
        bool left = p.X < grip, right = p.X >= Width - grip;
        bool top = p.Y < grip, bottom = p.Y >= Height - grip;
        int hit = top && left ? HtTopLeft : top && right ? HtTopRight
            : bottom && left ? HtBottomLeft : bottom && right ? HtBottomRight
            : left ? HtLeft : right ? HtRight : top ? HtTop : bottom ? HtBottom
            : p.Y < Padding.Top && p.X < Width - Px(48) ? HtCaption : 1;
        m.Result = (IntPtr)hit;
    }

    /// <summary>Fits every window inside its monitor after DPI scaling.</summary>
    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        Rectangle area = Screen.FromControl(this).WorkingArea;
        MinimumSize = new Size(Math.Min(MinimumSize.Width, area.Width), Math.Min(MinimumSize.Height, area.Height));
        Size = new Size(Math.Min(Width, area.Width), Math.Min(Height, area.Height));
        Location = new Point(Math.Clamp(Left, area.Left, area.Right - Width), Math.Clamp(Top, area.Top, area.Bottom - Height));
    }

    /// <summary>Escape closes a report or dismisses the reusable tray view.</summary>
    protected override bool ProcessDialogKey(Keys keyData)
    {
        if (keyData == Keys.Escape) { Close(); return true; }
        return base.ProcessDialogKey(keyData);
    }

    /// <summary>Disposes the font owned by this window.</summary>
    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing) { _mono.Dispose(); _meta.Dispose(); _iconFont.Dispose(); }
    }
}

/// <summary>Small dark incident index: one-line identity, one-line evidence, no grid chrome or extra columns.</summary>
internal sealed class IncidentList : ListBox
{
    private const int RowHeight = 64;
    private const int WsVScroll = 0x00200000;
    private readonly Font _meta = DarkUi.Mono(DarkUi.MetaPt);
    private int _hoverIndex = -1;
    private int _wheelDelta;

    /// <summary>Raised by clicking a row or pressing Enter.</summary>
    public event Action<ServiceMessage>? OpenIncident;
    /// <summary>Number of incidents currently visible to search.</summary>
    public int Count => Items.Count;
    /// <summary>Selected incident, preserved across live updates.</summary>
    public ServiceMessage? Selected => SelectedItem as ServiceMessage;

    /// <summary>Enables owner drawing, keyboard navigation, and screen-reader selection text.</summary>
    public IncidentList()
    {
        TabStop = true;
        BackColor = DarkUi.Background;
        ForeColor = DarkUi.Text;
        BorderStyle = BorderStyle.None;
        DrawMode = DrawMode.OwnerDrawFixed;
        IntegralHeight = false;
        ItemHeight = Scale(RowHeight);
        FormattingEnabled = true;
        Format += (_, e) =>
        {
            if (e.ListItem is ServiceMessage incident)
                e.Value = $"{IncidentPresentation.When(incident.Start)}. {IncidentPresentation.Who(incident)}. {IncidentPresentation.What(incident)}";
        };
        Cursor = Cursors.Hand;
        AccessibleName = "Incidents";
        AccessibleRole = AccessibleRole.List;
    }

    /// <summary>Keeps native item accessibility and scrolling without the light nonclient scrollbar.</summary>
    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams parameters = base.CreateParams;
            parameters.Style &= ~WsVScroll;
            return parameters;
        }
    }

    /// <summary>Updates rows without losing the selected incident's identity.</summary>
    public void SetItems(IEnumerable<ServiceMessage> incidents)
    {
        ServiceMessage[] next = incidents.ToArray();
        if (Items.Cast<ServiceMessage>().SequenceEqual(next)) return;
        ServiceMessage? previous = Selected;
        _hoverIndex = -1;
        int top = TopIndex;
        BeginUpdate();
        try
        {
            Items.Clear();
            Items.AddRange(next);
            SelectedIndex = next.Length == 0 ? -1 : previous is null ? 0 : Array.FindIndex(next, i =>
                i.Start == previous.Start && i.End == previous.End && i.Marked == previous.Marked);
            if (SelectedIndex < 0 && next.Length > 0) SelectedIndex = 0;
            if (Items.Count > 0) TopIndex = Math.Clamp(top, 0, Math.Max(0, Items.Count - Capacity));
        }
        finally { EndUpdate(); }
        Invalidate();
    }

    /// <summary>Visible row capacity at the current DPI.</summary>
    private int Capacity => Math.Max(1, Height / Math.Max(1, Scale(RowHeight)));

    /// <summary>Paints only visible rows and a narrow dark scroll-position marker.</summary>
    protected override void OnDrawItem(DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= Items.Count) return;
        ServiceMessage incident = (ServiceMessage)Items[e.Index];
        int y = e.Bounds.Top;
        bool highlighted = e.Index == _hoverIndex || e.Index == SelectedIndex && Focused;
        using (var background = new SolidBrush(highlighted ? DarkUi.Border : DarkUi.Background))
            e.Graphics.FillRectangle(background, e.Bounds);
        string who = IncidentPresentation.Who(incident);
        DarkUi.Write(e.Graphics, who, Font, new Rectangle(0, y + Scale(8), Width - Scale(144), Scale(24)), DarkUi.Text);
        DarkUi.Write(e.Graphics, IncidentPresentation.When(incident.Start), _meta,
            new Rectangle(Width - Scale(128), y + Scale(8), Scale(128), Scale(24)), DarkUi.Muted, TextFormatFlags.Right);
        DarkUi.Write(e.Graphics, $"{IncidentPresentation.What(incident)} / {IncidentPresentation.Duration(incident)}{(incident.Marked ? " / capture" : "")}",
            _meta, new Rectangle(0, y + Scale(32), Width, Scale(24)), DarkUi.Muted);
        if (Items.Count > Capacity)
        {
            int height = Math.Max(Scale(16), Height * Capacity / Items.Count);
            int top = (Height - height) * TopIndex / Math.Max(1, Items.Count - Capacity);
            Rectangle marker = Rectangle.Intersect(e.Bounds, new Rectangle(Width - Scale(2), top, Scale(1), height));
            using var brush = new SolidBrush(DarkUi.Border);
            if (!marker.IsEmpty) e.Graphics.FillRectangle(brush, marker);
        }
    }

    /// <summary>Shows the action target immediately without changing the keyboard selection or waiting for a tooltip.</summary>
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int next = IndexFromPoint(e.Location);
        Cursor = next == NoMatches ? Cursors.Default : Cursors.Hand;
        if (_hoverIndex == next) return;
        _hoverIndex = next;
        Invalidate();
        Update();
    }

    /// <summary>Removes the hover cue immediately when the pointer leaves.</summary>
    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hoverIndex = -1;
        Invalidate();
        Update();
    }

    /// <summary>Clicking a row opens it immediately; the row under the pointer is resolved at click time.</summary>
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        int index = IndexFromPoint(e.Location);
        if (index == NoMatches) return;
        Focus();
        SelectedIndex = index;
        Invalidate();
        OpenIncident?.Invoke((ServiceMessage)Items[index]);
    }

    /// <summary>Scrolls without the hidden native scrollbar, honoring system line counts and partial wheel deltas.</summary>
    protected override void OnMouseWheel(MouseEventArgs e)
    {
        if (e is HandledMouseEventArgs handled) handled.Handled = true;
        base.OnMouseWheel(e);
        _wheelDelta += e.Delta;
        int notches = Math.DivRem(_wheelDelta, SystemInformation.MouseWheelScrollDelta, out _wheelDelta);
        int lines = SystemInformation.MouseWheelScrollLines;
        if (notches == 0 || lines == 0 || Items.Count == 0) return;
        int next = Math.Clamp(TopIndex - notches * (lines < 0 ? Capacity : lines), 0, Math.Max(0, Items.Count - Capacity));
        if (next == TopIndex) return;
        TopIndex = next;
        _hoverIndex = -1;
        Invalidate();
    }

    /// <summary>Reserves list navigation keys while leaving Tab available to reach actions.</summary>
    protected override bool IsInputKey(Keys keyData) =>
        (keyData & Keys.KeyCode) is Keys.Up or Keys.Down or Keys.Home or Keys.End or Keys.PageUp or Keys.PageDown || base.IsInputKey(keyData);

    /// <summary>Arrows select; Enter opens. Page navigation keeps long-term history efficient.</summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (Items.Count == 0) return;
        if (e.KeyCode == Keys.Enter) { if (Selected is { } incident) OpenIncident?.Invoke(incident); e.SuppressKeyPress = true; return; }
        if (e.KeyCode is not (Keys.Up or Keys.Down or Keys.Home or Keys.End or Keys.PageUp or Keys.PageDown)) return;
        int next = e.KeyCode switch
        {
            Keys.Up => SelectedIndex - 1, Keys.Down => SelectedIndex + 1, Keys.Home => 0, Keys.End => Items.Count - 1,
            Keys.PageUp => SelectedIndex - Capacity, Keys.PageDown => SelectedIndex + Capacity, _ => -1
        };
        SelectedIndex = Math.Clamp(next, 0, Items.Count - 1);
        e.SuppressKeyPress = true;
        Invalidate();
    }

    /// <summary>Exposes the selected diagnosis to assistive technology without visual helper paragraphs.</summary>
    protected override void OnSelectedIndexChanged(EventArgs e)
    {
        base.OnSelectedIndexChanged(e);
        AccessibleDescription = Selected is { } incident
            ? $"{IncidentPresentation.When(incident.Start)}. {IncidentPresentation.Who(incident)}. {IncidentPresentation.Evidence(incident)}. Enter to open."
            : "No incidents";
    }

    /// <summary>Refreshes the selected-row cue when keyboard focus changes.</summary>
    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    /// <summary>Removes the selected-row cue when the list loses focus.</summary>
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }
    /// <summary>Keeps the visible range full and valid when the history window changes size.</summary>
    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (Items.Count > 0) TopIndex = Math.Clamp(TopIndex, 0, Math.Max(0, Items.Count - Capacity));
        Invalidate();
    }

    /// <summary>Keeps row baselines on the same grid when moving history between monitors.</summary>
    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        ItemHeight = Scale(RowHeight);
    }

    /// <summary>Releases the owned metadata font after native rows are disposed.</summary>
    protected override void Dispose(bool disposing) { base.Dispose(disposing); if (disposing) _meta.Dispose(); }
    /// <summary>Scales custom rows to the monitor DPI.</summary>
    private int Scale(int value) => (int)Math.Round(value * DeviceDpi / 96.0);
}
