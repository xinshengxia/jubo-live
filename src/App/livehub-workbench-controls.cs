using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Windows.Forms;

// Workbench controls use the project's existing palette and ordinary GDI+
// geometry. No external UI library or third-party icon paths are embedded here.
internal sealed class WorkbenchPanel : Panel
{
    private bool card;

    public WorkbenchPanel()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        ModernTheme.Changed += UpdateTheme;
        UpdateTheme();
    }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool IsCard
    {
        get { return card; }
        set { if (card != value) { card = value; UpdateTheme(); } }
    }

    private void UpdateTheme()
    {
        if (IsDisposed) return;
        BackColor = card ? ModernTheme.Card : ModernTheme.Surface;
        ForeColor = ModernTheme.Text;
        Invalidate();
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        if (!card) { base.OnPaintBackground(e); return; }
        e.Graphics.Clear(Parent == null ? ModernTheme.Surface : Parent.BackColor);
        if (Width < 2 || Height < 2) return;
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using (GraphicsPath path = ModernTheme.RoundRect(new Rectangle(0, 0, Width - 1, Height - 1), DpiLayout.S(this, 10)))
        using (SolidBrush fill = new SolidBrush(ModernTheme.Card)) e.Graphics.FillPath(fill, path);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (card && Width > 1 && Height > 1)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (GraphicsPath path = ModernTheme.RoundRect(new Rectangle(0, 0, Width - 1, Height - 1), DpiLayout.S(this, 10)))
            using (Pen border = new Pen(ModernTheme.Border, Math.Max(1f, DpiLayout.For(this)))) e.Graphics.DrawPath(border, path);
        }
        base.OnPaint(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) ModernTheme.Changed -= UpdateTheme;
        base.Dispose(disposing);
    }
}

internal sealed class WorkbenchCell : Control
{
    internal WorkbenchCell()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw
            | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        DpiLayout.SetDesignFont(this, WorkbenchFonts.Body);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        Color back = Parent == null ? ModernTheme.Card : Parent.BackColor;
        if (back.A == 0) back = ModernTheme.Card;
        g.Clear(back);
        if (Width < 1 || Height < 1) return;
        TextRenderer.DrawText(g, Text ?? "", Font, ClientRectangle, ForeColor,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine
            | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
    }
}

internal sealed class WorkbenchBrandMark : Control
{
    public WorkbenchBrandMark()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        Rectangle box = new Rectangle(0, 0, Math.Max(1, Width - 1), Math.Max(1, Height - 1));
        int radius = Math.Min(DpiLayout.S(this, 9), Math.Max(DpiLayout.S(this, 4), Height / 4));
        using (GraphicsPath path = ModernTheme.RoundRect(box, radius))
        using (SolidBrush brush = new SolidBrush(ModernTheme.Accent))
            g.FillPath(brush, path);
        float scale = DpiLayout.For(this);
        int pad = Math.Max(5, (int)(Width * .22f));
        Rectangle monitor = new Rectangle(pad, pad + Math.Max(1, Height / 16), Math.Max(8, Width - pad * 2), Math.Max(7, (int)(Height * .46f)));
        using (Pen pen = new Pen(Color.White, Math.Max(1.4f, 1.5f * scale)))
        {
            pen.StartCap = pen.EndCap = LineCap.Round;
            g.DrawRectangle(pen, monitor.Left, monitor.Top, monitor.Width, monitor.Height);
            int center = monitor.Left + monitor.Width / 2;
            g.DrawLine(pen, center, monitor.Bottom + 1, center, monitor.Bottom + Math.Max(2, Height / 8));
            g.DrawLine(pen, center - Math.Max(3, Width / 7), monitor.Bottom + Math.Max(2, Height / 8),
                center + Math.Max(3, Width / 7), monitor.Bottom + Math.Max(2, Height / 8));
        }
    }
}

internal sealed class WorkbenchNavigationButton : Button
{
    private bool selected, hover, pressed;
    private string glyph = "";
    internal string ShortTitle;
    internal string DisplayCaption
    {
        get { return Width < DpiLayout.S(this, 124) && !string.IsNullOrEmpty(ShortTitle) ? ShortTitle : Text; }
    }
    private Font emphasisFont;
    private string emphasisKey;

    public WorkbenchNavigationButton()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        UseVisualStyleBackColor = false;
        Cursor = Cursors.Hand;
        TextAlign = ContentAlignment.MiddleLeft;
        DpiLayout.SetDesignFont(this, WorkbenchFonts.Nav);
        ModernTheme.Changed += UpdateTheme;
        UpdateTheme();
    }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool Selected
    {
        get { return selected; }
        set
        {
            if (selected == value) return;
            selected = value;
            Invalidate();
            if (IsHandleCreated) AccessibilityNotifyClients(AccessibleEvents.StateChange, -1);
        }
    }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public string Glyph
    {
        get { return glyph; }
        set { glyph = value ?? ""; Invalidate(); }
    }

    private void UpdateTheme()
    {
        if (IsDisposed) return;
        BackColor = ModernTheme.Surface;
        ForeColor = ModernTheme.Text;
        Invalidate();
    }

    private void ReleaseEmphasisFont()
    {
        if (emphasisFont != null) { emphasisFont.Dispose(); emphasisFont = null; }
        emphasisKey = null;
    }

    protected override void OnFontChanged(EventArgs e)
    {
        ReleaseEmphasisFont();
        base.OnFontChanged(e);
    }

    // Selected rows carry the draft's 600 weight. The workbench typography is
    // Microsoft YaHei UI (not HarmonyOS Medium), so the emphasis font follows
    // the control font family and only swaps the weight, scaled with the DPI
    // font that DpiForm installed.
    private Font EmphasisFont()
    {
        float pixels = Font.Unit == GraphicsUnit.Pixel ? Font.Size : Font.SizeInPoints * 96f / 72f;
        string key = Font.FontFamily.Name + "|" + FontStyle.Bold + "|"
            + pixels.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        if (emphasisFont != null && key == emphasisKey) return emphasisFont;
        ReleaseEmphasisFont();
        emphasisKey = key;
        emphasisFont = new Font(Font.FontFamily, pixels, FontStyle.Bold, GraphicsUnit.Pixel);
        return emphasisFont;
    }

    protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hover = pressed = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) pressed = true; Invalidate(); base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { pressed = false; Invalidate(); base.OnMouseUp(e); }
    protected override void OnKeyDown(KeyEventArgs e) { if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter) { pressed = true; Invalidate(); } base.OnKeyDown(e); }
    protected override void OnKeyUp(KeyEventArgs e) { pressed = false; Invalidate(); base.OnKeyUp(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { pressed = false; Invalidate(); base.OnLostFocus(e); }
    protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.Clear(Parent == null ? ModernTheme.Surface : Parent.BackColor);
        if (Width < 2 || Height < 2) return;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        Rectangle rect = new Rectangle(0, 0, Width - 1, Height - 1);
        // 选中行 = 亮橙底 + 深棕文字/图标（2026-10-22：原来淡紫底 + 紫色图标 + 墨字，
        // 用户反馈像阴影；亮橙底上沿用 Text/Accent 会一个发灰一个发紫，必须走 SelectionText）。
        // 未选中的文字/图标仍是正文色，悬停/按下仍是中性灰，Primary 紫色按钮不受影响。
        Color textColor = !Enabled ? ModernTheme.TextDisabled : selected ? ModernTheme.SelectionText : ModernTheme.Text;
        Color iconColor = !Enabled ? ModernTheme.TextDisabled : selected ? ModernTheme.SelectionText : ModernTheme.Text;
        Color fill = selected
            ? (pressed ? ModernTheme.SelectionPressed : hover ? ModernTheme.SelectionHover : ModernTheme.Selection)
            : (pressed || hover ? ModernTheme.Hover : Color.Transparent);
        using (GraphicsPath path = ModernTheme.RoundRect(rect, DpiLayout.S(this, 7)))
        {
            if (fill.A != 0) using (SolidBrush brush = new SolidBrush(fill)) g.FillPath(brush, path);
        }
        Rectangle icon = new Rectangle(DpiLayout.S(this, 11), (Height - DpiLayout.S(this, 15)) / 2,
            DpiLayout.S(this, 15), DpiLayout.S(this, 15));
        DrawGlyph(g, icon, iconColor, glyph);
        Rectangle text = new Rectangle(DpiLayout.S(this, 31), DpiLayout.S(this, 2),
            Math.Max(0, Width - DpiLayout.S(this, 37)), Math.Max(0, Height - DpiLayout.S(this, 4)));
        string caption = DisplayCaption;
        TextRenderer.DrawText(g, caption, selected && Enabled ? EmphasisFont() : Font, text, textColor,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis
            | (caption == Text ? TextFormatFlags.WordBreak : TextFormatFlags.NoPadding | TextFormatFlags.SingleLine));
        if (Focused && ShowFocusCues)
            ControlPaint.DrawFocusRectangle(g, Rectangle.Inflate(rect, -DpiLayout.S(this, 4), -DpiLayout.S(this, 4)), textColor, fill);
    }

    private void DrawGlyph(Graphics g, Rectangle box, Color color, string name)
    {
        float scale = DpiLayout.For(this);
        float x = box.Left, y = box.Top, size = box.Width;
        float center = size / 2f;
        using (Pen pen = new Pen(color, Math.Max(1f, 1.25f * scale)))
        {
            pen.StartCap = pen.EndCap = LineCap.Round;
            pen.LineJoin = LineJoin.Round;
            string key = (name ?? "").ToLowerInvariant();
            if (key == "favorites" || key == "star")
            {
                PointF[] points = new PointF[10];
                for (int i = 0; i < points.Length; i++)
                {
                    double angle = -Math.PI / 2 + i * Math.PI / 5;
                    float radius = size * (i % 2 == 0 ? 0.43f : 0.20f);
                    points[i] = new PointF(x + center + (float)Math.Cos(angle) * radius,
                        y + center + (float)Math.Sin(angle) * radius);
                }
                g.DrawPolygon(pen, points);
            }
            else if (key == "history" || key == "recent")
            {
                g.DrawArc(pen, x + size * .15f, y + size * .15f, size * .72f, size * .72f, 205, 310);
                g.DrawLines(pen, new PointF[] { new PointF(x + size * .09f, y + size * .15f), new PointF(x + size * .10f, y + size * .40f), new PointF(x + size * .33f, y + size * .39f) });
                g.DrawLines(pen, new PointF[] { new PointF(x + center, y + size * .29f), new PointF(x + center, y + center), new PointF(x + size * .67f, y + size * .60f) });
            }
            else if (key == "search" || key == "lookup")
            {
                g.DrawEllipse(pen, x + size * .10f, y + size * .10f, size * .60f, size * .60f);
                g.DrawLine(pen, x + size * .61f, y + size * .61f, x + size * .91f, y + size * .91f);
            }
            else if (key == "sessions" || key == "players" || key == "monitor" || key == "play")
            {
                g.DrawRectangle(pen, x + size * .08f, y + size * .12f, size * .84f, size * .60f);
                g.DrawLine(pen, x + center, y + size * .73f, x + center, y + size * .89f);
                g.DrawLine(pen, x + size * .30f, y + size * .90f, x + size * .70f, y + size * .90f);
                if (key == "sessions" || key == "play")
                    g.DrawPolygon(pen, new PointF[] { new PointF(x + size * .41f, y + size * .27f), new PointF(x + size * .41f, y + size * .58f), new PointF(x + size * .66f, y + size * .42f) });
            }
            else if (key == "accounts" || key == "account" || key == "user")
            {
                g.DrawEllipse(pen, x + size * .32f, y + size * .05f, size * .36f, size * .36f);
                g.DrawArc(pen, x + size * .12f, y + size * .50f, size * .76f, size * .80f, 180, 180);
            }
            else if (key == "type")
            {
                g.DrawLine(pen, x + size * .10f, y + size * .14f, x + size * .90f, y + size * .14f);
                g.DrawLine(pen, x + center, y + size * .14f, x + center, y + size * .86f);
                g.DrawLine(pen, x + size * .32f, y + size * .86f, x + size * .68f, y + size * .86f);
            }
            else if (key == "danmaku" || key == "chat" || key == "messages")
            {
                g.DrawRectangle(pen, x + size * .10f, y + size * .10f, size * .80f, size * .60f);
                g.DrawLines(pen, new PointF[] { new PointF(x + size * .25f, y + size * .71f), new PointF(x + size * .25f, y + size * .91f), new PointF(x + size * .47f, y + size * .71f) });
                g.DrawLine(pen, x + size * .26f, y + size * .31f, x + size * .74f, y + size * .31f);
                g.DrawLine(pen, x + size * .26f, y + size * .49f, x + size * .59f, y + size * .49f);
            }
            else
            {
                // Simple stacked data trays also serve as a neutral fallback.
                for (int i = 0; i < 3; i++)
                {
                    float top = y + size * (.09f + i * .29f);
                    g.DrawRectangle(pen, x + size * .11f, top, size * .78f, size * .20f);
                    g.DrawLine(pen, x + size * .23f, top + size * .10f, x + size * .30f, top + size * .10f);
                }
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { ModernTheme.Changed -= UpdateTheme; ReleaseEmphasisFont(); }
        base.Dispose(disposing);
    }
}

internal sealed class WorkbenchRoomItem
{
    internal string Key, Name, Room, Meta, State, StateHint, AvatarUrl;
    // Cached 48px PNG from the on-disk avatar cache; lets the first paint show
    // the account image without another network request.
    internal byte[] AvatarPng;
    internal bool Live, Starred, Watching;
    internal Color Accent;
}

internal sealed class WorkbenchRoomBrowser : ScrollableControl, IDpiScaled
{
    private sealed class ItemLayout
    {
        internal Rectangle Bounds, Mpv, PotPlayer, Select;
    }

    private readonly List<WorkbenchRoomItem> items = new List<WorkbenchRoomItem>();
    private readonly Dictionary<string, int> indices = new Dictionary<string, int>(StringComparer.Ordinal);
    private readonly Dictionary<string, ItemAccessibleObject> accessibleItems = new Dictionary<string, ItemAccessibleObject>(StringComparer.Ordinal);
    private readonly ToolTip stateTip = new ToolTip();
    private readonly List<ItemLayout> layouts = new List<ItemLayout>();
    private bool cards = true, arranging;
    private int selectedIndex = -1, columns = 1, hoverItem = -1, hoverAction, pressedItem = -1, pressedAction;
    private string doubleClickRoom, rightClickRoom;
    internal Func<string, string> DefaultPlayer;
    internal event Action<string> EditRequested;
    private string emptyText;
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal string EmptyText
    {
        get { return emptyText; }
        set { if (emptyText != value) { emptyText = value; if (items.Count == 0) Invalidate(); } }
    }
    private Font boldFont, smallFont;
    private string fontKey;
    internal readonly LiveHub.LookupAvatarCache Avatars = new LiveHub.LookupAvatarCache();
    // Compact covers leave room for two rows and the keyboard hint.
    private const int CardHeight = 160, CardCover = 64;

    public WorkbenchRoomBrowser()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw
            | ControlStyles.Selectable | ControlStyles.StandardClick | ControlStyles.StandardDoubleClick, true);
        AutoScroll = true;
        TabStop = true;
        AccessibleRole = AccessibleRole.List;
        AccessibleName = "直播房间";
        DpiLayout.SetDesignFont(this, WorkbenchFonts.Body);
        ModernTheme.Changed += UpdateTheme;
        UpdateTheme();
    }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool Cards
    {
        get { return cards; }
        set { if (cards != value) { cards = value; ArrangeItems(); } }
    }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public int SelectedIndex
    {
        get { return selectedIndex; }
        set { SelectIndex(value, true); }
    }

    public List<WorkbenchRoomItem> Items { get { return items; } }
    public string SelectedRoomKey { get { return RoomKey(selectedIndex); } }

    private string RoomKey(int index) { return index >= 0 && index < items.Count ? items[index].Key : null; }

    internal WorkbenchRoomItem Room(string key)
    {
        int index = FindRoom(key);
        return index >= 0 ? items[index] : null;
    }

    internal IEnumerable<string> VisibleRoomKeys()
    {
        if (!Visible || layouts.Count == 0) yield break;
        int top = -AutoScrollPosition.Y, bottom = top + ClientSize.Height;
        for (int i = FirstVisibleIndex(top); i < layouts.Count && layouts[i].Bounds.Top < bottom; i++)
            if (layouts[i].Bounds.Bottom > top) yield return RoomKey(i);
    }

    private int FirstVisibleIndex(int top)
    {
        if (layouts.Count == 0) return 0;
        int rowStride = layouts[0].Bounds.Height + Px(12);
        return Math.Max(0, (top - layouts[0].Bounds.Y) / Math.Max(1, rowStride)) * columns;
    }

    /// <summary>Height a single row of room cards needs, including the 2px inset.</summary>
    internal int CardsRowHeight { get { return Px(2) * 2 + Px(CardHeight); } }
    internal int CardsTwoRowsHeight { get { return Px(2) * 2 + Px(CardHeight) * 2 + Px(12); } }
    public event Action<string> SelectionChanged;
    public event Action<string, string> OpenRequested;
    public event Action<string> ChooseRequested;
    public event Action<string> DeleteRequested;

    private string PreferredPlayer(int index)
    {
        return DefaultPlayer == null || DefaultPlayer(RoomKey(index)) != "potplayer" ? "mpv" : "potplayer";
    }

    internal void RefreshRoom(string key)
    {
        int index = FindRoom(key);
        if (index < 0) return;
        InvalidateRoom(index);
        if (index == hoverItem) RefreshStateTip();
        if (index == selectedIndex) UpdateAccessibleDescription();
        if (IsHandleCreated) AccessibilityNotifyClients(AccessibleEvents.NameChange, index + 1);
    }

    public void SetItems(List<WorkbenchRoomItem> values)
    {
        string selectedKey = SelectedRoomKey;
        bool geometryChanged = values == null || values.Count != items.Count;
        if (!geometryChanged) for (int i = 0; i < items.Count; i++)
            if (values[i] == null || items[i].Key != values[i].Key) { geometryChanged = true; break; }
        if (ReferenceEquals(values, items)) return;
        if (!geometryChanged)
            for (int i = 0; i < items.Count; i++)
            {
                WorkbenchRoomItem before = items[i], after = values[i];
                bool avatar = before.AvatarUrl != after.AvatarUrl || !ReferenceEquals(before.AvatarPng, after.AvatarPng);
                if (avatar || before.Name != after.Name || before.Meta != after.Meta || before.State != after.State
                    || before.StateHint != after.StateHint || before.Live != after.Live || before.Accent != after.Accent
                    || before.Starred != after.Starred || before.Watching != after.Watching)
                    InvalidateRoom(i);
            }
        items.Clear();
        if (values != null) foreach (WorkbenchRoomItem item in values) if (item != null) items.Add(item);
        if (geometryChanged)
        {
            indices.Clear();
            for (int i = 0; i < items.Count; i++)
                if (!string.IsNullOrEmpty(items[i].Key) && !indices.ContainsKey(items[i].Key)) indices.Add(items[i].Key, i);
            foreach (string key in new List<string>(accessibleItems.Keys))
                if (!indices.ContainsKey(key)) accessibleItems.Remove(key);
            selectedIndex = FindRoom(selectedKey);
            hoverItem = pressedItem = -1; hoverAction = pressedAction = 0;
            // Room geometry depends on count and viewport, never on order.
            if (layouts.Count == items.Count) Invalidate();
            else ArrangeItems();
        }
        RefreshStateTip();
        UpdateAccessibleDescription();
        if (geometryChanged && IsHandleCreated) AccessibilityNotifyClients(AccessibleEvents.Reorder, -1);
    }

    internal void UpdateRoomState(string key, string state, string hint, bool live)
    {
        int index = FindRoom(key);
        if (index < 0) return;
        WorkbenchRoomItem item = items[index];
        if (item.State == state && item.StateHint == hint && item.Live == live) return;
        item.State = state; item.StateHint = hint; item.Live = live;
        InvalidateRoom(index);
        if (index == hoverItem) RefreshStateTip();
        if (index == selectedIndex) UpdateAccessibleDescription();
        if (IsHandleCreated) AccessibilityNotifyClients(AccessibleEvents.NameChange, index + 1);
    }

    private void InvalidateRoom(int index)
    {
        if (index < 0 || index >= layouts.Count) return;
        Rectangle bounds = layouts[index].Bounds;
        bounds.Offset(AutoScrollPosition);
        Invalidate(bounds);
    }

    internal void UpdateAvatar(string key, string url, byte[] png)
    {
        int index = FindRoom(key);
        if (index < 0) return;
        WorkbenchRoomItem item = items[index];
        bool changed = url != null && item.AvatarUrl != url;
        if (changed) item.AvatarUrl = url;
        if (png != null && !ReferenceEquals(item.AvatarPng, png))
        {
            item.AvatarPng = png;
            changed = true;
        }
        if (!changed) return;
        InvalidateRoom(index);
    }

    public void OnDpiScaled(float scale)
    {
        ReleaseFonts();
        ArrangeItems();
        if (IsHandleCreated) ModernTheme.ApplyScrollbarTheme(this);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ModernTheme.ApplyScrollbarTheme(this);
        ArrangeItems();
    }

    protected override void OnParentChanged(EventArgs e) { base.OnParentChanged(e); ReleaseFonts(); ArrangeItems(); }
    protected override void OnClientSizeChanged(EventArgs e) { base.OnClientSizeChanged(e); ArrangeItems(); }
    protected override void OnFontChanged(EventArgs e) { base.OnFontChanged(e); ReleaseFonts(); Invalidate(); }
    protected override void OnLayout(LayoutEventArgs e) { base.OnLayout(e); ArrangeItems(); }
    protected override void OnScroll(ScrollEventArgs se) { base.OnScroll(se); ResetRoomPointer(); }
    protected override void OnMouseWheel(MouseEventArgs e)
    {
        Point before = AutoScrollPosition;
        base.OnMouseWheel(e);
        if (before != AutoScrollPosition) ResetRoomPointer();
    }
    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); pressedItem = -1; Invalidate(); }
    protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Invalidate(); }

    private int Px(int value) { return DpiLayout.S(this, value); }

    private void ArrangeItems()
    {
        if (arranging || IsDisposed) return;
        arranging = true;
        try
        {
            // A vertical scrollbar can change ClientSize while the minimum is
            // assigned. Recompute from that resulting width before painting.
            for (int pass = 0; pass < 3; pass++)
            {
                int clientWidth = ClientSize.Width;
                int inset = Px(2), gap = Px(12);
                int available = Math.Max(1, clientWidth - inset * 2);
                // Three cards per row on wide layouts (the draft's fixed grid);
                // only collapse when the content column genuinely runs out.
                columns = cards ? (available >= Px(660) ? 3 : available >= Px(420) ? 2 : 1) : 1;
                int width = Math.Max(1, (available - (columns - 1) * gap) / columns);
                bool narrow = !cards && width < Px(540);
                int height = Px(cards ? CardHeight : narrow ? 122 : 90);
                layouts.Clear();
                for (int i = 0; i < items.Count; i++)
                {
                    ItemLayout layout = new ItemLayout();
                    layout.Bounds = new Rectangle(inset + (i % columns) * (width + gap), inset + (i / columns) * (height + gap), width, height);
                    int inner = Px(12), buttonGap = Px(8);
                    if (cards)
                    {
                        int buttonWidth = Math.Max(1, (width - inner * 2 - buttonGap) / 2);
                        int top = layout.Bounds.Bottom - inner - Px(30);
                        layout.Mpv = new Rectangle(layout.Bounds.Left + inner, top, buttonWidth, Px(30));
                        layout.PotPlayer = new Rectangle(layout.Mpv.Right + buttonGap, top, buttonWidth, Px(30));
                        // Keep the select pill below the live badge in the compact cover.
                        layout.Select = new Rectangle(layout.Bounds.Right - inner - Px(52),
                            layout.Bounds.Top + Px(CardCover) - Px(6) - Px(24), Px(52), Px(24));
                    }
                    else if (narrow)
                    {
                        int buttonHeight = Px(29);
                        int buttonWidth = Math.Max(1, (width - inner * 2 - buttonGap) / 2);
                        int top = layout.Bounds.Bottom - inner - buttonHeight;
                        layout.Mpv = new Rectangle(layout.Bounds.Left + inner, top, buttonWidth, buttonHeight);
                        layout.PotPlayer = new Rectangle(layout.Mpv.Right + buttonGap, top, buttonWidth, buttonHeight);
                    }
                    else
                    {
                        int buttonHeight = Px(29), buttonWidth = Px(102);
                        int top = layout.Bounds.Top + (height - buttonHeight) / 2;
                        layout.PotPlayer = new Rectangle(layout.Bounds.Right - inner - buttonWidth, top, buttonWidth, buttonHeight);
                        layout.Mpv = new Rectangle(layout.PotPlayer.Left - buttonGap - buttonWidth, top, buttonWidth, buttonHeight);
                    }
                    layouts.Add(layout);
                }
                int rows = (items.Count + columns - 1) / columns;
                int contentHeight = rows == 0 ? 0 : inset * 2 + rows * height + (rows - 1) * gap;
                Size minimum = new Size(0, contentHeight);
                if (AutoScrollMinSize != minimum) AutoScrollMinSize = minimum;
                if (ClientSize.Width == clientWidth) break;
            }
            Invalidate();
        }
        finally { arranging = false; }
    }

    private void EnsureFonts()
    {
        float pixels = Font.Unit == GraphicsUnit.Pixel ? Font.Size : Font.SizeInPoints * 96f * DpiLayout.For(this) / 72f;
        string key = Font.FontFamily.Name + "|" + Font.Style + "|" + pixels.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        if (key == fontKey && boldFont != null && smallFont != null) return;
        ReleaseFonts();
        fontKey = key;
        boldFont = new Font(WorkbenchFonts.FamilyName, pixels + Px(1), FontStyle.Bold, GraphicsUnit.Pixel);
        smallFont = new Font(Font.FontFamily, Math.Max(Px(10), pixels - Px(1)), Font.Style, GraphicsUnit.Pixel);
    }

    private void ReleaseFonts()
    {
        if (boldFont != null) { boldFont.Dispose(); boldFont = null; }
        if (smallFont != null) { smallFont.Dispose(); smallFont = null; }
        fontKey = null;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        Graphics g = e.Graphics;
        g.Clear(ModernTheme.Surface);
        if (ClientSize.Width <= 0 || ClientSize.Height <= 0) return;
        EnsureFonts();
        g.SmoothingMode = SmoothingMode.AntiAlias;
        Point scroll = AutoScrollPosition;
        if (items.Count == 0)
        {
            TextRenderer.DrawText(g, cards ? EmptyText ?? "还没有收藏，输入房间号后可加入收藏。" : "还没有最近播放记录。", Font,
                new Rectangle(Px(12), Px(18), Math.Max(0, ClientSize.Width - Px(24)), Px(60)), ModernTheme.TextSecondary,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak);
            return;
        }
        for (int index = FirstVisibleIndex(e.ClipRectangle.Top - scroll.Y); index < layouts.Count && index < items.Count; index++)
        {
            ItemLayout layout = layouts[index];
            Rectangle box = layout.Bounds; box.Offset(scroll);
            if (box.Top >= e.ClipRectangle.Bottom) break;
            if (!box.IntersectsWith(e.ClipRectangle)) continue;
            DrawItem(g, index, layout, box, scroll);
        }
    }

    private void DrawItem(Graphics g, int index, ItemLayout layout, Rectangle box, Point scroll)
    {
        WorkbenchRoomItem item = items[index];
        bool chosen = selectedIndex == index;
        Rectangle cardBox = new Rectangle(box.Left, box.Top, Math.Max(1, box.Width - 1), Math.Max(1, box.Height - 1));
        // 选中卡片/行：浅琥珀底 + 2px 亮橙描边（整块铺亮橙会把封面渐变和正文压糊；
        // 描边用 SelectionBorder —— 浅色对白卡 3.19:1、深色对深卡 12.25:1）。
        float borderWidth = Math.Max(1f, DpiLayout.For(this)) * (chosen ? 2f : 1f);
        using (GraphicsPath path = ModernTheme.RoundRect(cardBox, Px(11)))
        using (SolidBrush fill = new SolidBrush(chosen ? ModernTheme.SelectionSoft : ModernTheme.Card))
        using (Pen border = new Pen(chosen ? ModernTheme.SelectionBorder : hoverItem == index ? ModernTheme.BorderHover : ModernTheme.Border,
            borderWidth))
        {
            if (cards && cardBox.Height > Px(CardCover) && cardBox.Width > 1)
            {
                Color accent = item.Accent.A == 0 ? ModernTheme.Accent : item.Accent;
                Color tone = chosen ? ModernTheme.SelectionSoft : ModernTheme.Card;
                float split = (float)Px(CardCover) / cardBox.Height;
                // Fill and stroke the exact same path. Region clipping cuts
                // un-antialiased steps out of both top corners.
                using (var gradient = new LinearGradientBrush(cardBox, accent, tone, 90f))
                {
                    gradient.WrapMode = WrapMode.TileFlipXY;
                    gradient.InterpolationColors = new ColorBlend {
                        Colors = new[] { WorkbenchPalette.Blend(accent, tone, .55f),
                            WorkbenchPalette.Blend(accent, tone, .88f), tone, tone },
                        Positions = new[] { 0f, split, Math.Min(.99999f,split + .00001f), 1f }
                    };
                    g.FillPath(gradient, path);
                }
            }
            else g.FillPath(fill, path);
            g.DrawPath(border, path);
        }
        int inner = Px(12);
        Rectangle mpv = layout.Mpv; mpv.Offset(scroll);
        Rectangle pot = layout.PotPlayer; pot.Offset(scroll);
        if (cards)
        {
            DrawAvatar(g, item, new Rectangle(box.Left + Px(14), box.Top + Px(14), Px(36), Px(36)));
            DrawStatePill(g, item, box, inner);
            if (chosen) DrawChosenBadge(g, box, inner);
            Rectangle choose = layout.Select; choose.Offset(scroll);
            using (GraphicsPath path = ModernTheme.RoundRect(new Rectangle(choose.Left, choose.Top, Math.Max(1, choose.Width - 1), Math.Max(1, choose.Height - 1)), Px(6)))
            using (SolidBrush fill = new SolidBrush(chosen ? ModernTheme.Selection : ModernTheme.Card))
            using (Pen border = new Pen(chosen ? ModernTheme.SelectionBorder : ModernTheme.Border, Math.Max(1f, DpiLayout.For(this))))
            {
                g.FillPath(fill, path); g.DrawPath(border, path);
            }
            // 选中时「选择」丸也换成亮橙底 + 深棕字，和卡片描边/角标同色系。
            TextRenderer.DrawText(g, "选择", smallFont, choose, chosen ? ModernTheme.SelectionText : ModernTheme.Text,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            int bodyTop = box.Top + Px(CardCover);
            int nameX = box.Left + inner;
            if (item.Starred)
            {
                DrawText(g, "★", boldFont, new Rectangle(nameX, bodyTop + Px(8), Px(18), Px(20)), ModernTheme.AccentText);
                nameX += Px(18);
            }
            if (item.Watching)
            {
                DrawText(g, "观看中", smallFont, new Rectangle(nameX, bodyTop + Px(8), Px(43), Px(20)), ModernTheme.Success);
                nameX += Px(46);
            }
            DrawText(g, item.Name, boldFont, new Rectangle(nameX, bodyTop + Px(8), Math.Max(0, box.Right - inner - nameX), Px(20)), ModernTheme.Text);
            DrawText(g, item.Meta, smallFont, new Rectangle(box.Left + inner, bodyTop + Px(29), Math.Max(0, box.Width - inner * 2), Px(17)), ModernTheme.TextSecondary);
        }
        else
        {
            bool narrow = box.Width < Px(540);
            int right = narrow ? box.Right - inner : mpv.Left - Px(14);
            // Same account image as the favorites cards, at the left edge of the row.
            Rectangle avatar = new Rectangle(box.Left + inner, box.Top + Px(10), Px(36), Px(36));
            DrawAvatar(g, item, avatar);
            int textLeft = avatar.Right + Px(10);
            int textWidth = Math.Max(0, right - textLeft);
            int stateWidth = Math.Min(Px(100), Math.Max(0, textWidth / 3));
            DrawText(g, item.Name, boldFont, new Rectangle(textLeft, box.Top + Px(10), Math.Max(0, textWidth - stateWidth - Px(6)), Px(23)), ModernTheme.Text);
            DrawState(g, item, new Rectangle(right - stateWidth, box.Top + Px(10), stateWidth, Px(23)), false);
            DrawText(g, item.Meta, smallFont, new Rectangle(textLeft, box.Top + Px(36), textWidth, Px(18)), ModernTheme.TextSecondary);
            DrawText(g, "房间 " + (item.Room ?? ""), smallFont, new Rectangle(textLeft, box.Top + Px(57), textWidth, Px(18)), ModernTheme.TextSecondary);
        }
        DrawOpenButton(g, mpv, "▷  mpv", index, 1);
        DrawOpenButton(g, pot, "PotPlayer", index, 2);
        if (chosen && Focused && ShowFocusCues)
            ControlPaint.DrawFocusRectangle(g, Rectangle.Inflate(cardBox, -Px(4), -Px(4)), ModernTheme.Text, ModernTheme.Card);
    }

    /// <summary>Clip one round account image; fall back to the name's first glyph.</summary>
    private void DrawAvatar(Graphics g, WorkbenchRoomItem item, Rectangle avatar)
    {
        using (GraphicsPath clip = new GraphicsPath())
        {
            clip.AddEllipse(avatar);
            GraphicsState saved = g.Save();
            try
            {
                g.SetClip(clip, CombineMode.Intersect);
                // Decode only visible thumbnails. The room service already handles downloads.
                if (item.AvatarPng != null && item.AvatarUrl != null && !Avatars.Contains(item.AvatarUrl))
                    Avatars.Put(item.AvatarUrl, item.AvatarPng);
                if (!Avatars.Draw(g, item.AvatarUrl, avatar))
                {
                    using (SolidBrush fill = new SolidBrush(ModernTheme.SelectionSoft)) g.FillEllipse(fill, avatar);
                    string initial = string.IsNullOrWhiteSpace(item.Name) ? "主"
                        : System.Globalization.StringInfo.GetNextTextElement(item.Name.Trim());
                    TextRenderer.DrawText(g, initial, boldFont, avatar,
                        ModernTheme.IsDark ? ModernTheme.Text : ModernTheme.SelectionText,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                }
            }
            finally { g.Restore(saved); }
        }
    }

    private static Color Blend(Color first, Color second, float weight)
    {
        return WorkbenchPalette.Blend(first, second, weight);
    }

    private void DrawGamepad(Graphics g, Rectangle rect, Color color)
    {
        using (Pen pen = new Pen(color, Math.Max(1.4f, 1.6f * DpiLayout.For(this))))
        {
            pen.StartCap = pen.EndCap = LineCap.Round;
            g.DrawArc(pen, rect.Left, rect.Top + rect.Height / 4, rect.Width, rect.Height, 20, 320);
            g.DrawLine(pen, rect.Left + rect.Width / 2, rect.Top + rect.Height / 2, rect.Left + rect.Width / 2 + 1, rect.Top + rect.Height / 2);
            using (SolidBrush dot = new SolidBrush(color))
            {
                g.FillEllipse(dot, rect.Left + rect.Width / 4 - Px(1), rect.Top + rect.Height / 2 - Px(1), Px(3), Px(3));
                g.FillEllipse(dot, rect.Right - rect.Width / 4 - Px(2), rect.Top + rect.Height / 2 - Px(2), Px(3), Px(3));
            }
        }
    }

    private void DrawStatePill(Graphics g, WorkbenchRoomItem item, Rectangle box, int inner)
    {
        if (string.IsNullOrEmpty(item.State)) return;
        TextFormatFlags flags = TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;
        int text = TextRenderer.MeasureText(g, item.State, smallFont, Size.Empty, flags).Width;
        int width = Math.Min(Math.Max(Px(52), text + Px(24)), Math.Max(Px(40), box.Width - inner * 2 - Px(52)));
        Rectangle pill = new Rectangle(box.Right - Px(9) - width, box.Top + Px(9), width, Px(22));
        using (GraphicsPath path = ModernTheme.RoundRect(pill, Px(5)))
        using (SolidBrush fill = new SolidBrush(ModernTheme.Card))
            g.FillPath(fill, path);
        Color color = Enabled ? item.Live ? ModernTheme.Success : ModernTheme.TextSecondary : ModernTheme.TextDisabled;
        using (SolidBrush dot = new SolidBrush(color))
            g.FillEllipse(dot, pill.Left + Px(8), pill.Top + (pill.Height - Px(5)) / 2, Px(5), Px(5));
        DrawText(g, item.State, smallFont, new Rectangle(pill.Left + Px(16), pill.Top, pill.Width - Px(18), pill.Height), color);
    }

    /// A small check beside the avatar leaves the account image unobscured.
    private void DrawChosenBadge(Graphics g, Rectangle box, int inner)
    {
        const string mark = "✓";
        TextFormatFlags flags = TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter
            | TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;
        Rectangle badge = new Rectangle(box.Left + Px(40), box.Top + Px(42), Px(14), Px(14));
        using (SolidBrush fill = new SolidBrush(ModernTheme.Selection))
            g.FillEllipse(fill, badge);
        TextRenderer.DrawText(g, mark, smallFont, badge, ModernTheme.SelectionText, flags);
    }

    private void DrawScreen(Graphics g, Rectangle rect, Color color)
    {
        using (Pen pen = new Pen(color, Math.Max(1f, 1.25f * DpiLayout.For(this))))
        {
            g.DrawRectangle(pen, rect.Left, rect.Top, rect.Width, rect.Height - Px(5));
            g.DrawLine(pen, rect.Left + rect.Width / 2, rect.Bottom - Px(4), rect.Left + rect.Width / 2, rect.Bottom);
            g.DrawLine(pen, rect.Left + Px(6), rect.Bottom, rect.Right - Px(6), rect.Bottom);
        }
    }

    private void DrawState(Graphics g, WorkbenchRoomItem item, Rectangle rect, bool rightAligned)
    {
        if (rect.Width <= Px(8) || string.IsNullOrEmpty(item.State)) return;
        Color color = Enabled ? item.Live ? ModernTheme.Success : ModernTheme.TextSecondary : ModernTheme.TextDisabled;
        TextFormatFlags flags = TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding;
        int measured = TextRenderer.MeasureText(g, item.State, smallFont, Size.Empty, flags).Width;
        int textWidth = Math.Min(measured, Math.Max(0, rect.Width - Px(11)));
        int start = rightAligned ? rect.Right - textWidth - Px(11) : rect.Left;
        using (SolidBrush brush = new SolidBrush(color)) g.FillEllipse(brush, start, rect.Top + (rect.Height - Px(5)) / 2, Px(5), Px(5));
        DrawText(g, item.State, smallFont, new Rectangle(start + Px(10), rect.Top, textWidth, rect.Height), color);
    }

    private static void DrawText(Graphics g, string text, Font font, Rectangle rect, Color color)
    {
        if (rect.Width <= 0 || rect.Height <= 0) return;
        TextRenderer.DrawText(g, text ?? "", font, rect, color,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis
            | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
    }

    private void DrawOpenButton(Graphics g, Rectangle rect, string text, int index, int action)
    {
        if (rect.Width < 1 || rect.Height < 1) return;
        bool hover = hoverItem == index && hoverAction == action;
        bool pressed = pressedItem == index && pressedAction == action;
        // 按下反馈走中性灰（原来借用了 Selection —— 现在 Selection 是亮橙，
        // 按一下「用 mpv 打开」就闪成选中色会让人误以为卡片被选中了）。
        using (GraphicsPath path = ModernTheme.RoundRect(new Rectangle(rect.Left, rect.Top, Math.Max(1, rect.Width - 1), Math.Max(1, rect.Height - 1)), Px(6)))
        using (SolidBrush fill = new SolidBrush(pressed ? ModernTheme.Border : hover ? ModernTheme.Hover : ModernTheme.Card))
        using (Pen border = new Pen(hover ? ModernTheme.BorderHover : ModernTheme.Border, Math.Max(1f, DpiLayout.For(this))))
        {
            g.FillPath(fill, path); g.DrawPath(border, path);
        }
        TextRenderer.DrawText(g, text, smallFont, rect, Enabled ? ModernTheme.Text : ModernTheme.TextDisabled,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }

    private int HitTest(Point point, out int action)
    {
        action = 0;
        Point content = new Point(point.X - AutoScrollPosition.X, point.Y - AutoScrollPosition.Y);
        for (int i = FirstVisibleIndex(content.Y); i < layouts.Count && layouts[i].Bounds.Top <= content.Y; i++)
        {
            if (!layouts[i].Bounds.Contains(content)) continue;
            if (layouts[i].Mpv.Contains(content)) action = 1;
            else if (layouts[i].PotPlayer.Contains(content)) action = 2;
            else if (layouts[i].Select.Contains(content)) action = 3;
            return i;
        }
        return -1;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        int action, index = HitTest(e.Location, out action);
        if (hoverItem != index || hoverAction != action) { hoverItem = index; hoverAction = action; RefreshStateTip(); Invalidate(); }
        Cursor = index >= 0 && Enabled ? Cursors.Hand : Cursors.Default;
        base.OnMouseMove(e);
    }

    private void ResetRoomPointer()
    {
        hoverItem = pressedItem = -1;
        hoverAction = pressedAction = 0;
        RefreshStateTip();
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e) { ResetRoomPointer(); base.OnMouseLeave(e); }

    private void RefreshStateTip()
    {
        string hint = hoverItem >= 0 && hoverItem < items.Count ? items[hoverItem].StateHint ?? "" : "";
        if (stateTip.GetToolTip(this) != hint) stateTip.SetToolTip(this, hint);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        rightClickRoom = null;
        if (Enabled && e.Button == MouseButtons.Right && EditRequested != null)
        {
            int ignored;
            rightClickRoom = RoomKey(HitTest(e.Location, out ignored));
        }
        if (Enabled && e.Button == MouseButtons.Left)
        {
            Focus();
            int action, index = HitTest(e.Location, out action);
            // The list can reorder between clicks. Only the first press chooses a room or a button.
            if (e.Clicks == 1)
            {
                doubleClickRoom = action == 0 ? RoomKey(index) : null;
                pressedItem = index; pressedAction = action;
                if (index >= 0 && index == selectedIndex && action == 0) RequestChoose(index);
                else if (index >= 0) SelectIndex(index, false);
            }
            else { pressedItem = -1; pressedAction = 0; }
            Invalidate();
        }
        base.OnMouseDown(e);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        int action, index = HitTest(e.Location, out action);
        if (Enabled && e.Button == MouseButtons.Right && rightClickRoom != null && rightClickRoom == RoomKey(index))
        {
            string key = rightClickRoom;
            rightClickRoom = null;
            Action<string> edit = EditRequested;
            if (edit != null) edit(key);
        }
        bool open = Enabled && e.Button == MouseButtons.Left && index >= 0
            && index == pressedItem && action == pressedAction && action > 0;
        pressedItem = -1; pressedAction = 0; Invalidate();
        if (open && action == 3) RequestChoose(index);
        else if (open) RequestOpen(index, action == 2 ? "potplayer" : "mpv");
        base.OnMouseUp(e);
    }

    private void RequestChoose(int index)
    {
        if (index < 0 || index >= items.Count) return;
        string key = RoomKey(index);
        SelectIndex(index, false);
        Action<string> choose = ChooseRequested;
        if (choose != null) choose(key);
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        if (Enabled && e.Button == MouseButtons.Left)
        {
            int action, index = HitTest(e.Location, out action);
            if (doubleClickRoom != null && action == 0 && RoomKey(index) == doubleClickRoom)
                RequestOpen(index, PreferredPlayer(index));
            doubleClickRoom = null;
        }
        base.OnMouseDoubleClick(e);
    }

    protected override bool IsInputKey(Keys keyData)
    {
        Keys key = keyData & Keys.KeyCode;
        if (key == Keys.Up || key == Keys.Down || key == Keys.Left || key == Keys.Right
            || key == Keys.Home || key == Keys.End || key == Keys.PageUp || key == Keys.PageDown
            || key == Keys.Enter || key == Keys.Delete) return true;
        return base.IsInputKey(keyData);
    }

    protected override bool ProcessDialogKey(Keys keyData)
    {
        if ((keyData & Keys.KeyCode) == Keys.Enter)
        {
            // Don't let a modified Enter or an empty list launch the form's default room.
            if (keyData == Keys.Enter || keyData == (Keys.Shift | Keys.Enter))
                RequestOpen(selectedIndex, keyData == Keys.Enter ? PreferredPlayer(selectedIndex) : "potplayer");
            return true;
        }
        return base.ProcessDialogKey(keyData);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (!Enabled || (e.Modifiers != Keys.None && e.KeyData != (Keys.Shift | Keys.Enter)))
        {
            if (e.KeyCode == Keys.Enter) e.Handled = e.SuppressKeyPress = true;
            base.OnKeyDown(e);
            return;
        }
        int next = selectedIndex, step = cards ? columns : 1;
        bool handled = true;
        if (e.KeyCode == Keys.Enter) RequestOpen(selectedIndex, e.Shift ? "potplayer" : PreferredPlayer(selectedIndex));
        else if (e.KeyCode == Keys.Delete)
        {
            Action<string> handler = DeleteRequested;
            if (handler != null && SelectedRoomKey != null) handler(SelectedRoomKey);
        }
        else if (e.KeyCode == Keys.Home) next = 0;
        else if (e.KeyCode == Keys.End) next = items.Count - 1;
        else if (e.KeyCode == Keys.Up) next = selectedIndex < step ? Math.Max(0, selectedIndex) : selectedIndex - step;
        else if (e.KeyCode == Keys.Down)
        {
            if (selectedIndex < 0) next = 0;
            else if (selectedIndex / step < (items.Count - 1) / step) next = selectedIndex + step;
        }
        else if (e.KeyCode == Keys.Left) next = selectedIndex < 0 ? 0 : selectedIndex - 1;
        else if (e.KeyCode == Keys.Right) next = selectedIndex < 0 ? 0 : selectedIndex + 1;
        else if (e.KeyCode == Keys.PageUp || e.KeyCode == Keys.PageDown)
        {
            int height = layouts.Count == 0 ? Px(90) : layouts[0].Bounds.Height + Px(12);
            int page = Math.Max(1, ClientSize.Height / Math.Max(1, height)) * step;
            next = selectedIndex < 0 ? 0 : selectedIndex + (e.KeyCode == Keys.PageUp ? -page : page);
        }
        else handled = false;
        if (handled)
        {
            if (items.Count > 0 && e.KeyCode != Keys.Enter && e.KeyCode != Keys.Delete)
                SelectIndex(Math.Max(0, Math.Min(items.Count - 1, next)), true);
            e.Handled = e.SuppressKeyPress = true;
        }
        base.OnKeyDown(e);
    }

    private void SelectIndex(int index, bool scroll)
    {
        if (index < -1 || index >= items.Count) index = -1;
        bool changed = index != selectedIndex;
        selectedIndex = index;
        // The wheel can move the viewport without changing the selection.
        if (scroll && index >= 0 && index < layouts.Count)
        {
            Rectangle bounds = layouts[index].Bounds;
            int top = -AutoScrollPosition.Y, next = top;
            if (bounds.Top < top) next = Math.Max(0, bounds.Top - Px(2));
            else if (bounds.Bottom > top + ClientSize.Height) next = Math.Max(0, bounds.Bottom + Px(2) - ClientSize.Height);
            if (next != top) { AutoScrollPosition = new Point(0, next); ResetRoomPointer(); }
        }
        if (!changed) return;
        UpdateAccessibleDescription();
        Invalidate();
        if (IsHandleCreated) AccessibilityNotifyClients(AccessibleEvents.Selection, index + 1);
        Action<string> handler = SelectionChanged; if (handler != null) handler(SelectedRoomKey);
    }

    private void RequestOpen(int index, string player)
    {
        if (!Enabled || index < 0 || index >= items.Count) return;
        string key = RoomKey(index);
        SelectIndex(index, true);
        Action<string, string> handler = OpenRequested;
        if (handler != null && FindRoom(key) >= 0) handler(key, player);
    }

    private int FindRoom(string key)
    {
        int index;
        return key != null && indices.TryGetValue(key, out index) ? index : -1;
    }

    private ItemAccessibleObject AccessibleRoom(int index)
    {
        string key = RoomKey(index);
        if (key == null) return null;
        ItemAccessibleObject item;
        if (!accessibleItems.TryGetValue(key, out item))
            accessibleItems.Add(key, item = new ItemAccessibleObject(this, key));
        return item;
    }

    private void UpdateAccessibleDescription()
    {
        if (selectedIndex >= 0 && selectedIndex < items.Count)
        {
            WorkbenchRoomItem item = items[selectedIndex];
            AccessibleDescription = (item.Name ?? "") + "，房间 " + (item.Room ?? "") + "，" + (item.State ?? "")
                + "。Enter 用 " + PreferredPlayer(selectedIndex) + " 打开，Shift+Enter 用 PotPlayer 打开" + (cards ? "，Delete 删除收藏。" : "。");
        }
        else AccessibleDescription = "共 " + items.Count + " 个房间。方向键选择，Enter 按房间偏好打开，Shift+Enter 用 PotPlayer 打开。";
    }

    private void UpdateTheme()
    {
        if (IsDisposed) return;
        BackColor = ModernTheme.Surface; ForeColor = ModernTheme.Text;
        if (IsHandleCreated) ModernTheme.ApplyScrollbarTheme(this);
        Invalidate();
    }

    protected override AccessibleObject CreateAccessibilityInstance() { return new BrowserAccessibleObject(this); }

    private Rectangle AccessibleBounds(int index, int action)
    {
        if (!IsHandleCreated || index < 0 || index >= layouts.Count) return Rectangle.Empty;
        Rectangle rect = action == 1 ? layouts[index].Mpv : action == 2 ? layouts[index].PotPlayer : layouts[index].Bounds;
        rect.Offset(AutoScrollPosition);
        return RectangleToScreen(rect);
    }

    private sealed class BrowserAccessibleObject : ControlAccessibleObject
    {
        private readonly WorkbenchRoomBrowser browser;
        internal BrowserAccessibleObject(WorkbenchRoomBrowser owner) : base(owner) { browser = owner; }
        public override int GetChildCount() { return browser.items.Count; }
        public override AccessibleObject GetChild(int index)
        { return browser.AccessibleRoom(index); }
        public override AccessibleObject GetSelected() { return GetChild(browser.selectedIndex); }
        public override AccessibleObject GetFocused() { return browser.Focused ? GetSelected() : null; }
        public override AccessibleObject HitTest(int x, int y)
        {
            if (!browser.IsHandleCreated) return null;
            int action, index = browser.HitTest(browser.PointToClient(new Point(x, y)), out action);
            var room = browser.AccessibleRoom(index);
            return room == null ? base.HitTest(x, y) : action == 1 || action == 2 ? room.GetChild(action - 1) : room;
        }
    }

    private sealed class ItemAccessibleObject : AccessibleObject
    {
        private readonly WorkbenchRoomBrowser browser;
        private readonly string key;
        private readonly int action;
        private readonly ItemAccessibleObject room, mpv, potPlayer;

        internal ItemAccessibleObject(WorkbenchRoomBrowser owner, string item)
        {
            browser = owner; key = item; room = this;
            mpv = new ItemAccessibleObject(this, 1);
            potPlayer = new ItemAccessibleObject(this, 2);
        }

        private ItemAccessibleObject(ItemAccessibleObject parent, int command)
        { browser = parent.browser; key = parent.key; room = parent; action = command; }

        private int Index
        {
            get
            {
                ItemAccessibleObject current;
                return browser.accessibleItems.TryGetValue(key, out current) && ReferenceEquals(current, room)
                    ? browser.FindRoom(key) : -1;
            }
        }
        private WorkbenchRoomItem Item { get { int index = Index; return index >= 0 ? browser.items[index] : null; } }
        public override string Name
        {
            get { WorkbenchRoomItem item = Item; return item == null ? "" : action == 0 ? (item.Name ?? "") + "，房间 " + (item.Room ?? "") + "，" + (item.State ?? "") : (action == 1 ? "用 mpv 打开 " : "用 PotPlayer 打开 ") + (item.Name ?? ""); }
            set { }
        }
        public override string Value { get { WorkbenchRoomItem item = Item; return item == null ? "" : item.Meta ?? ""; } set { } }
        public override AccessibleRole Role { get { return action == 0 ? AccessibleRole.ListItem : AccessibleRole.PushButton; } }
        public override Rectangle Bounds { get { return browser.AccessibleBounds(Index, action); } }
        public override AccessibleObject Parent { get { return action == 0 ? browser.AccessibilityObject : room; } }
        public override string DefaultAction { get { return action == 2 || action == 0 && browser.PreferredPlayer(Index) == "potplayer" ? "用 PotPlayer 打开" : "用 mpv 打开"; } }
        public override AccessibleStates State
        {
            get
            {
                int index = Index;
                if (index < 0) return AccessibleStates.Invisible | AccessibleStates.Offscreen | AccessibleStates.Unavailable;
                AccessibleStates state = action == 0 ? AccessibleStates.Selectable | AccessibleStates.Focusable : AccessibleStates.None;
                if (!browser.Enabled) state |= AccessibleStates.Unavailable;
                if (action == 0 && browser.selectedIndex == index) state |= AccessibleStates.Selected;
                if (action == 0 && browser.Focused && browser.selectedIndex == index) state |= AccessibleStates.Focused;
                if (!browser.Visible) state |= AccessibleStates.Invisible;
                if (!browser.IsHandleCreated || !browser.RectangleToScreen(browser.ClientRectangle).IntersectsWith(Bounds)) state |= AccessibleStates.Offscreen;
                return state;
            }
        }
        public override int GetChildCount() { return action == 0 && Index >= 0 ? 2 : 0; }
        public override AccessibleObject GetChild(int child)
        { return GetChildCount() == 2 ? child == 0 ? mpv : child == 1 ? potPlayer : null : null; }
        public override void Select(AccessibleSelection flags)
        {
            if (Index < 0 || !browser.Enabled) return;
            if ((flags & AccessibleSelection.TakeFocus) != 0) browser.Focus();
            browser.SelectIndex(Index, true);
        }
        public override void DoDefaultAction() { browser.RequestOpen(Index, action == 0 ? browser.PreferredPlayer(Index) : action == 2 ? "potplayer" : "mpv"); }
        public override AccessibleObject Navigate(AccessibleNavigation direction)
        {
            int index = Index;
            if (index < 0) return null;
            if (action == 0)
            {
                if (direction == AccessibleNavigation.FirstChild) return GetChild(0);
                if (direction == AccessibleNavigation.LastChild) return GetChild(1);
                int next = direction == AccessibleNavigation.Next || direction == AccessibleNavigation.Down ? index + 1
                    : direction == AccessibleNavigation.Previous || direction == AccessibleNavigation.Up ? index - 1 : -1;
                return browser.AccessibleRoom(next);
            }
            else if ((direction == AccessibleNavigation.Next || direction == AccessibleNavigation.Right) && action == 1)
                return room.potPlayer;
            else if ((direction == AccessibleNavigation.Previous || direction == AccessibleNavigation.Left) && action == 2)
                return room.mpv;
            return null;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { ModernTheme.Changed -= UpdateTheme; ReleaseFonts(); Avatars.Dispose(); stateTip.Dispose(); }
        base.Dispose(disposing);
    }
}

/// <summary>
/// Workbench palette helpers. The draft uses a dedicated sidebar surface
/// (#171920 dark / #fbfbfd light) that sits between Surface and Card, plus the
/// generic fill tone for inset strips.
/// </summary>
internal static class WorkbenchPalette
{
    internal static Color Side { get { return Blend(ModernTheme.Surface, ModernTheme.Card, .65f); } }

    internal static Color Blend(Color first, Color second, float weight)
    {
        return Color.FromArgb((int)Math.Round(first.R * (1 - weight) + second.R * weight),
            (int)Math.Round(first.G * (1 - weight) + second.G * weight),
            (int)Math.Round(first.B * (1 - weight) + second.B * weight));
    }
}

/// <summary>
/// Workbench typography. The interactive draft renders with the browser's
/// "Segoe UI","Microsoft YaHei UI" stack: body text is a thin YaHei UI regular,
/// not the HarmonyOS Medium used by the danmaku overlay. Workbench chrome, nav,
/// labels and buttons all go through here so a missing YaHei falls back cleanly.
/// </summary>
internal static class WorkbenchFonts
{
    private static readonly string family = PickFamily();

    // Shared design fonts for custom controls built in their constructors.
    internal static readonly Font Body = Create(12f, FontStyle.Regular);
    internal static readonly Font Nav = Create(10.5f, FontStyle.Regular);

    internal static string FamilyName { get { return family; } }

    internal static Font Create(float pixels, FontStyle style)
    {
        if ((style & FontStyle.Bold) != 0)
            return new Font(family, pixels, style, GraphicsUnit.Pixel);
        return new Font(ModernTheme.UiFont.FontFamily, pixels * ModernTheme.UiScale, style, GraphicsUnit.Pixel);
    }

    private static string PickFamily()
    {
        // InstalledFontCollection.Name is localized on Chinese Windows.
        foreach (string face in new[] { "Microsoft YaHei UI", "Microsoft YaHei" })
        {
            using (var probe = new Font(face, 12f, FontStyle.Bold, GraphicsUnit.Pixel))
                if (string.Equals(probe.FontFamily.GetName(1033), face, StringComparison.OrdinalIgnoreCase))
                    return face;
        }
        return SystemFonts.MessageBoxFont.FontFamily.Name;
    }
}

/// <summary>
/// Flat shell strip: the draft's sidebar and 34px top chrome share one surface
/// colour with a single hairline edge (right for the sidebar, bottom for chrome).
/// </summary>
internal sealed class WorkbenchStrip : Panel
{
    internal enum EdgeKind { Right, Bottom }

    private EdgeKind edge = EdgeKind.Bottom;

    internal WorkbenchStrip()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        ModernTheme.Changed += UpdateTheme;
        UpdateTheme();
    }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal EdgeKind Edge
    {
        get { return edge; }
        set { if (edge != value) { edge = value; Invalidate(); } }
    }

    private void UpdateTheme()
    {
        if (IsDisposed) return;
        BackColor = WorkbenchPalette.Side;
        ForeColor = ModernTheme.Text;
        Invalidate();
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        e.Graphics.Clear(WorkbenchPalette.Side);
        if (Width < 2 || Height < 2) return;
        using (Pen line = new Pen(ModernTheme.Border, Math.Max(1f, DpiLayout.For(this))))
        {
            if (edge == EdgeKind.Right) e.Graphics.DrawLine(line, Width - 1, 0, Width - 1, Height);
            else e.Graphics.DrawLine(line, 0, Height - 1, Width, Height - 1);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) ModernTheme.Changed -= UpdateTheme;
        base.Dispose(disposing);
    }
}

/// <summary>
/// Static rounded fill used behind grouped pill controls (draft .wb-platforms).
/// Purely decorative: it never takes input and sits behind its sibling buttons.
/// </summary>
internal sealed class WorkbenchFillStrip : Control
{
    internal WorkbenchFillStrip()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw
            | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = ModernTheme.Hover;
        TabStop = false;
        ModernTheme.Changed += OnThemeChanged;
    }

    private void OnThemeChanged()
    {
        if (IsDisposed) return;
        BackColor = ModernTheme.Hover;
        Invalidate(true);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.Clear(Parent == null ? ModernTheme.Card : Parent.BackColor);
        if (Width < 2 || Height < 2) return;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (GraphicsPath path = ModernTheme.RoundRect(new Rectangle(0, 0, Width - 1, Height - 1), DpiLayout.S(this, 9)))
        using (SolidBrush fill = new SolidBrush(ModernTheme.Hover))
            g.FillPath(fill, path);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) ModernTheme.Changed -= OnThemeChanged;
        base.Dispose(disposing);
    }
}

/// <summary>
/// Small vector glyph used for the chrome app icon, the latest-session avatar and
/// the sidebar footer. Drawn with the same hairline style as the nav glyphs so the
/// shell does not depend on an icon font or embedded image.
/// </summary>
internal sealed class WorkbenchGlyph : Control
{
    private string glyph = "monitor-play";
    private bool tiled = true;
    private int iconSize;
    private Bitmap avatar;
    private byte[] avatarBytes;

    /// <summary>
    /// Draw the cached account image instead of the vector glyph. The same byte
    /// array instance is a no-op, so the 2-second session refresh does not decode
    /// or repaint the avatar again.
    /// </summary>
    internal void SetAvatar(byte[] png)
    {
        if (ReferenceEquals(avatarBytes, png)) return;
        avatarBytes = png;
        if (avatar != null) { avatar.Dispose(); avatar = null; }
        if (png != null && png.Length > 0)
        {
            try
            {
                using (var stream = new MemoryStream(png))
                using (Image image = Image.FromStream(stream, true, true))
                    avatar = new Bitmap(image, 48, 48);
            }
            catch (Exception) { avatar = null; }
        }
        Invalidate();
    }

    internal WorkbenchGlyph()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw
            | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        ModernTheme.Changed += OnThemeChanged;
    }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal string Glyph
    {
        get { return glyph; }
        set { glyph = value ?? ""; Invalidate(); }
    }

    /// <summary>Paint a soft rounded tile behind the glyph (draft .wb-avatar).</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal bool Tiled
    {
        get { return tiled; }
        set { tiled = value; Invalidate(); }
    }

    /// <summary>Glyph edge in design pixels; 0 lets the control size decide.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal int IconSize
    {
        get { return iconSize; }
        set { iconSize = Math.Max(0, value); Invalidate(); }
    }

    private int Px(int value) { return DpiLayout.S(this, value); }

    private void OnThemeChanged() { if (!IsDisposed) Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.Clear(Parent == null ? ModernTheme.Surface : Parent.BackColor);
        if (Width < 2 || Height < 2) return;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        Rectangle box = new Rectangle(0, 0, Width - 1, Height - 1);
        if (avatar != null)
        {
            int side = Math.Min(Width, Height);
            Rectangle circle = new Rectangle((Width - side) / 2, (Height - side) / 2, side, side);
            using (GraphicsPath clip = new GraphicsPath())
            {
                clip.AddEllipse(circle);
                GraphicsState saved = g.Save();
                try { g.SetClip(clip, CombineMode.Intersect); g.DrawImage(avatar, circle); }
                finally { g.Restore(saved); }
            }
            return;
        }
        if (tiled)
        {
            using (GraphicsPath tile = ModernTheme.RoundRect(box, Px(9)))
            using (SolidBrush fill = new SolidBrush(ModernTheme.Hover))
                g.FillPath(fill, tile);
        }
        int size = iconSize > 0 ? Px(iconSize) : Math.Max(Px(12), (int)Math.Round(Math.Min(Width, Height) * .44f));
        size = Math.Min(size, Math.Min(Width, Height));
        Rectangle icon = new Rectangle((Width - size) / 2, (Height - size) / 2, size, size);
        DrawGlyph(g, icon, tiled ? ModernTheme.TextSecondary : ModernTheme.TextSecondary);
    }

    private void DrawGlyph(Graphics g, Rectangle box, Color color)
    {
        float scale = DpiLayout.For(this);
        float x = box.Left, y = box.Top, w = box.Width, h = box.Height;
        using (Pen pen = new Pen(color, Math.Max(1f, 1.25f * scale)))
        {
            pen.StartCap = pen.EndCap = LineCap.Round;
            pen.LineJoin = LineJoin.Round;
            string key = (glyph ?? "").ToLowerInvariant();
            if (key == "drive")
            {
                g.DrawRectangle(pen, x + w * .08f, y + h * .22f, w * .84f, h * .56f);
                g.DrawLine(pen, x + w * .22f, y + h * .5f, x + w * .44f, y + h * .5f);
                using (SolidBrush dot = new SolidBrush(color))
                    g.FillEllipse(dot, x + w * .62f, y + h * .44f, w * .12f, h * .12f);
                return;
            }
            // monitor-play: screen, stand and a play triangle inside.
            g.DrawRectangle(pen, x + w * .08f, y + h * .1f, w * .84f, h * .6f);
            g.DrawLine(pen, x + w * .5f, y + h * .71f, x + w * .5f, y + h * .87f);
            g.DrawLine(pen, x + w * .3f, y + h * .9f, x + w * .7f, y + h * .9f);
            g.DrawPolygon(pen, new PointF[]
            {
                new PointF(x + w * .42f, y + h * .24f),
                new PointF(x + w * .42f, y + h * .56f),
                new PointF(x + w * .64f, y + h * .4f)
            });
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            ModernTheme.Changed -= OnThemeChanged;
            if (avatar != null) { avatar.Dispose(); avatar = null; }
        }
        base.Dispose(disposing);
    }
}

internal static class WorkbenchWindowDrag
{
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ReleaseCapture();
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    internal static void Begin(Form form)
    {
        if (form == null || !form.IsHandleCreated) return;
        ReleaseCapture();
        SendMessage(form.Handle, 0xA1, new IntPtr(2), IntPtr.Zero);
    }

    internal static void ToggleMaximize(Form form)
    {
        if (form == null) return;
        if (form.WindowState == FormWindowState.Maximized) { form.WindowState = FormWindowState.Normal; return; }
        form.WindowState = FormWindowState.Maximized;
    }
}

internal sealed class TrafficDot : Control
{
    private readonly string kind;
    private bool hot;
    private bool restore;
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal bool Restore
    {
        get { return restore; }
        set { if (restore != value) { restore = value; AccessibleName = value ? "还原" : "最大化"; Invalidate(); } }
    }
    internal TrafficDot(string kind, Action click)
    {
        this.kind = kind ?? "close";
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw
            | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        Cursor = Cursors.Hand;
        TabStop = true;
        AccessibleRole = AccessibleRole.PushButton;
        AccessibleName = kind == "close" ? "关闭" : kind == "max" ? "最大化" : "最小化";
        Click += delegate { if (click != null) click(); };
    }
    protected override void OnMouseEnter(EventArgs e) { hot = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hot = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space) { OnClick(EventArgs.Empty); e.Handled = e.SuppressKeyPress = true; }
        base.OnKeyDown(e);
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.Clear(Parent != null ? Parent.BackColor : ModernTheme.Surface);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        Color fill = kind == "close" ? Color.FromArgb(0xFF, 0x5F, 0x57)
            : kind == "max" ? Color.FromArgb(0x28, 0xC8, 0x40)
            : Color.FromArgb(0xFE, 0xBC, 0x2E);
        if (ModernTheme.HighContrast) fill = SystemColors.Highlight;
        else if (hot) fill = WorkbenchPalette.Blend(fill, Color.White, .16f);
        Color foreground = ModernTheme.HighContrast ? SystemColors.HighlightText : Color.FromArgb(0x36, 0x26, 0x20);
        int size = Math.Min(DpiLayout.S(this, 18), Math.Min(Width, Height) - DpiLayout.S(this, 2));
        if (size < 4) return;
        Rectangle circle = new Rectangle((Width - size) / 2, (Height - size) / 2, size, size);
        using (SolidBrush brush = new SolidBrush(fill)) g.FillEllipse(brush, circle);
        using (Pen pen = new Pen(foreground, Math.Max(1f, 1.4f * DpiLayout.For(this))))
        {
            Rectangle glyph = new Rectangle((Width - DpiLayout.S(this, 8)) / 2, (Height - DpiLayout.S(this, 8)) / 2,
                DpiLayout.S(this, 8), DpiLayout.S(this, 8));
            if (kind == "close")
            {
                g.DrawLine(pen, glyph.Left, glyph.Top, glyph.Right, glyph.Bottom);
                g.DrawLine(pen, glyph.Right, glyph.Top, glyph.Left, glyph.Bottom);
            }
            else if (kind == "max")
            {
                if (restore)
                {
                    int offset = DpiLayout.S(this, 2);
                    g.DrawRectangle(pen, glyph.Left + offset, glyph.Top, glyph.Width - offset, glyph.Height - offset);
                    using (SolidBrush back = new SolidBrush(fill)) g.FillRectangle(back, glyph.Left, glyph.Top + offset, glyph.Width - offset, glyph.Height - offset);
                    g.DrawRectangle(pen, glyph.Left, glyph.Top + offset, glyph.Width - offset, glyph.Height - offset);
                }
                else g.DrawRectangle(pen, glyph);
            }
            else g.DrawLine(pen, glyph.Left, glyph.Top + glyph.Height / 2, glyph.Right, glyph.Top + glyph.Height / 2);
        }
        if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(g, Rectangle.Inflate(circle, 2, 2));
    }
}
