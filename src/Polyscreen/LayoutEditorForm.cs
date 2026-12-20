namespace Polyscreen;

/// <summary>
/// Fullscreen visual layout editor (FancyZones-style). Click a zone to split it
/// vertically, Shift+click to split horizontally, drag shared borders to resize
/// (snaps to halves/thirds/quarters), right-click a zone to remove it, Enter to
/// save, Esc to cancel. Every monitor gets its own canvas and its own binary
/// split tree, so every edit keeps each monitor fully tiled with no gaps or overlaps.
/// The form spans the whole virtual desktop; all rectangles below are form-relative.
/// </summary>
public class LayoutEditorForm : Form
{
    private class Node
    {
        public Node? A, B;
        public bool Vertical;      // true: A and B side by side (vertical divider)
        public double Ratio = 0.5; // fraction of this node's rect given to A
        public string? Name;       // preserved zone name (leaves only)
        public bool IsLeaf => A == null;
    }

    /// <summary>One physical monitor: its bounds, work area and split tree.</summary>
    private class Monitor
    {
        public Rectangle Full; // form-relative monitor bounds
        public Rectangle Work; // form-relative work area (taskbar excluded)
        public Node Root = new();
    }

    private const int MinZonePx = 150;
    private const int GrabPx = 8;
    private static readonly double[] SnapFractions = { 0.25, 1 / 3.0, 0.5, 2 / 3.0, 0.75 };
    private const int SnapPx = 14;

    private readonly Rectangle _virtual;
    private readonly List<Monitor> _monitors;
    private readonly string _layoutName;
    private readonly Action<string, List<Zone>, bool> _onSave;
    private bool _overTaskbar;
    private readonly int _droppedZones; // zones of the imported layout that fit no current monitor

    private Node? _drag;
    private Rectangle _dragRect;

    public LayoutEditorForm(string layoutName, IReadOnlyList<Zone> zones,
        bool overTaskbar, Action<string, List<Zone>, bool> onSave)
    {
        _virtual = SystemInformation.VirtualScreen;
        _monitors = Screen.AllScreens
            .OrderBy(s => s.Bounds.X).ThenBy(s => s.Bounds.Y)
            .Select(s => new Monitor { Full = ToForm(s.Bounds), Work = ToForm(s.WorkingArea) })
            .ToList();
        _layoutName = layoutName;
        _overTaskbar = overTaskbar;
        _onSave = onSave;
        _droppedZones = Import(zones);

        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer, true);
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        Bounds = _virtual;
        BackColor = Color.FromArgb(8, 8, 10); // dead space between monitors of different sizes
        Opacity = 0.97;
        TopMost = true;
        ShowInTaskbar = false;
        KeyPreview = true;
        Cursor = Cursors.Cross;
    }

    private Rectangle ToForm(Rectangle screenRect) =>
        new(screenRect.X - _virtual.X, screenRect.Y - _virtual.Y, screenRect.Width, screenRect.Height);

    /// <summary>
    /// The form spans monitors that may have different DPIs; ignore DPI-change
    /// notifications so WinForms never rescales it away from the virtual-desktop bounds.
    /// </summary>
    protected override void WndProc(ref Message m)
    {
        if (m.Msg == Native.WM_DPICHANGED) return;
        base.WndProc(ref m);
    }

    /// <summary>The space zones are designed against — full monitor or its taskbar-free work area.</summary>
    private Rectangle RootRect(Monitor m) => _overTaskbar ? m.Full : m.Work;

    // ---- tree layout ----

    private void Walk(Node n, Rectangle r, List<(Node n, Rectangle r)>? leaves,
        List<(Node n, Rectangle r)>? dividers)
    {
        if (n.IsLeaf)
        {
            leaves?.Add((n, r));
            return;
        }
        dividers?.Add((n, r));
        var (ra, rb) = ChildRects(n, r);
        Walk(n.A!, ra, leaves, dividers);
        Walk(n.B!, rb, leaves, dividers);
    }

    private static (Rectangle a, Rectangle b) ChildRects(Node n, Rectangle r)
    {
        if (n.Vertical)
        {
            int wA = Math.Max(1, (int)Math.Round(r.Width * n.Ratio));
            return (new Rectangle(r.X, r.Y, wA, r.Height),
                    new Rectangle(r.X + wA, r.Y, r.Width - wA, r.Height));
        }
        int hA = Math.Max(1, (int)Math.Round(r.Height * n.Ratio));
        return (new Rectangle(r.X, r.Y, r.Width, hA),
                new Rectangle(r.X, r.Y + hA, r.Width, r.Height - hA));
    }

    /// <summary>All zones, numbered monitor by monitor (left to right), then left-to-right within each.</summary>
    private List<(Node n, Rectangle r)> Leaves()
    {
        var all = new List<(Node n, Rectangle r)>();
        foreach (var m in _monitors)
        {
            var list = new List<(Node n, Rectangle r)>();
            Walk(m.Root, RootRect(m), list, null);
            all.AddRange(list.OrderBy(t => t.r.X).ThenBy(t => t.r.Y));
        }
        return all;
    }

    private List<(Node n, Rectangle r)> Dividers()
    {
        var list = new List<(Node, Rectangle)>();
        foreach (var m in _monitors) Walk(m.Root, RootRect(m), null, list);
        return list;
    }

    private static int DividerPos(Node n, Rectangle r) => n.Vertical
        ? r.X + (int)Math.Round(r.Width * n.Ratio)
        : r.Y + (int)Math.Round(r.Height * n.Ratio);

    private (Node n, Rectangle r)? HitDivider(Point p)
    {
        foreach (var (n, r) in Dividers())
        {
            int pos = DividerPos(n, r);
            bool hit = n.Vertical
                ? Math.Abs(p.X - pos) <= GrabPx && p.Y >= r.Y && p.Y <= r.Bottom
                : Math.Abs(p.Y - pos) <= GrabPx && p.X >= r.X && p.X <= r.Right;
            if (hit) return (n, r);
        }
        return null;
    }

    private (Node n, Rectangle r)? HitLeaf(Point p) =>
        Leaves().Where(t => t.r.Contains(p)).Cast<(Node, Rectangle)?>().FirstOrDefault();

    private static Node? FindParent(Node current, Node child)
    {
        if (current.IsLeaf) return null;
        if (current.A == child || current.B == child) return current;
        return FindParent(current.A!, child) ?? FindParent(current.B!, child);
    }

    // ---- editing ----

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left)
        {
            if ((ModifierKeys & Keys.Control) != 0)
            {
                var target = HitLeaf(e.Location);
                if (target != null) RenameZone(target.Value.n);
                return;
            }
            var divider = HitDivider(e.Location);
            if (divider != null)
            {
                (_drag, _dragRect) = divider.Value;
                return;
            }
            var leaf = HitLeaf(e.Location);
            if (leaf != null) Split(leaf.Value.n, leaf.Value.r, e.Location,
                horizontal: (ModifierKeys & Keys.Shift) != 0);
        }
        else if (e.Button == MouseButtons.Right)
        {
            var leaf = HitLeaf(e.Location);
            if (leaf != null) Remove(leaf.Value.n);
        }
    }

    private void Split(Node leaf, Rectangle r, Point at, bool horizontal)
    {
        int span = horizontal ? r.Height : r.Width;
        if (span < 2 * MinZonePx) return; // too small to split

        int px = horizontal ? at.Y - r.Y : at.X - r.X;
        px = Snap(px, span);
        px = Math.Clamp(px, MinZonePx, span - MinZonePx);

        leaf.A = new Node { Name = leaf.Name };
        leaf.B = new Node();
        leaf.Vertical = !horizontal;
        leaf.Ratio = (double)px / span;
        leaf.Name = null;
        Invalidate();
    }

    private void RenameZone(Node leaf)
    {
        using var prompt = new NamePrompt("Rename zone", "Zone name:", leaf.Name ?? "");
        if (prompt.ShowDialog(this) != DialogResult.OK) return;
        leaf.Name = prompt.Value.Length == 0 ? null : prompt.Value;
        Invalidate();
    }

    private void Remove(Node leaf)
    {
        foreach (var m in _monitors)
        {
            var parent = FindParent(m.Root, leaf);
            if (parent == null) continue; // not in this monitor's tree, or its last remaining zone
            var sibling = parent.A == leaf ? parent.B! : parent.A!;
            var grand = FindParent(m.Root, parent);
            if (grand == null) m.Root = sibling;
            else if (grand.A == parent) grand.A = sibling;
            else grand.B = sibling;
            Invalidate();
            return;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_drag != null)
        {
            int span = _drag.Vertical ? _dragRect.Width : _dragRect.Height;
            int px = _drag.Vertical ? e.X - _dragRect.X : e.Y - _dragRect.Y;
            px = Snap(px, span);
            px = Math.Clamp(px, MinZonePx, Math.Max(MinZonePx, span - MinZonePx));
            _drag.Ratio = (double)px / span;
            Invalidate();
            return;
        }
        var divider = HitDivider(e.Location);
        Cursor = divider == null ? Cursors.Cross
            : divider.Value.n.Vertical ? Cursors.SizeWE : Cursors.SizeNS;
    }

    private static int Snap(int px, int span)
    {
        foreach (var f in SnapFractions)
        {
            int target = (int)Math.Round(span * f);
            if (Math.Abs(px - target) <= SnapPx) return target;
        }
        return px;
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        _drag = null;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Escape) Close();
        else if (e.KeyCode == Keys.Enter) SaveAndClose();
        else if (e.KeyCode == Keys.T)
        {
            // Zones are ratio-based, so they re-map live between the two canvases and
            // every label shows the real size a window will get.
            _overTaskbar = !_overTaskbar;
            Invalidate();
        }
    }

    private void SaveAndClose()
    {
        using var prompt = new NamePrompt("Save layout", "Layout name (existing name overwrites):", _layoutName);
        if (prompt.ShowDialog(this) != DialogResult.OK || prompt.Value.Length == 0) return;

        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var zones = new List<Zone>();
        foreach (var (n, r) in Leaves())
        {
            string? name = n.Name;
            if (name == null || used.Contains(name))
            {
                int k = 1;
                do { name = "zone" + k++; } while (used.Contains(name));
            }
            used.Add(name);
            zones.Add(new Zone
            {
                Name = name,
                X = r.X + _virtual.X,
                Y = r.Y + _virtual.Y,
                Width = r.Width,
                Height = r.Height,
            });
        }
        _onSave(prompt.Value, zones, _overTaskbar);
        Close();
    }

    // ---- import: rebuild the split tree from an existing layout ----

    /// <summary>
    /// Rebuild each monitor's tree from the zones whose center lies on it. Returns how many
    /// zones could not be placed: off every current monitor (e.g. a layout made for a
    /// different display setup), or on a monitor whose zones don't tile it — those monitors
    /// start over as a single zone.
    /// </summary>
    private int Import(IReadOnlyList<Zone> zones)
    {
        var items = zones.Select(z => (
            r: ToForm(new Rectangle(z.X, z.Y, z.Width, z.Height)),
            name: z.Name)).ToList();
        int placed = 0;
        foreach (var m in _monitors)
        {
            var mine = items.Where(i => m.Full.Contains(
                i.r.X + i.r.Width / 2, i.r.Y + i.r.Height / 2)).ToList();
            if (mine.Count == 0) continue;
            // Older layouts may tile the full screen regardless of their flag; accept either space.
            var root = Build(mine, RootRect(m)) ?? Build(mine, _overTaskbar ? m.Work : m.Full);
            if (root == null) continue;
            m.Root = root;
            placed += mine.Count;
        }
        return zones.Count - placed;
    }

    /// <summary>Recursive guillotine-cut recovery; null if the rects don't tile the bounds.</summary>
    private static Node? Build(List<(Rectangle r, string name)> items, Rectangle bounds)
    {
        if (items.Count == 0) return null;
        if (items.Count == 1)
            return RectsClose(items[0].r, bounds) ? new Node { Name = items[0].name } : null;

        foreach (int x in items.Select(i => i.r.Right).Distinct())
        {
            if (x <= bounds.Left + 2 || x >= bounds.Right - 2) continue;
            var left = items.Where(i => i.r.Right <= x + 2).ToList();
            var right = items.Where(i => i.r.Left >= x - 2).ToList();
            if (left.Count == 0 || right.Count == 0 || left.Count + right.Count != items.Count) continue;
            var a = Build(left, new Rectangle(bounds.X, bounds.Y, x - bounds.X, bounds.Height));
            var b = Build(right, new Rectangle(x, bounds.Y, bounds.Right - x, bounds.Height));
            if (a != null && b != null)
                return new Node { Vertical = true, Ratio = (double)(x - bounds.X) / bounds.Width, A = a, B = b };
        }
        foreach (int y in items.Select(i => i.r.Bottom).Distinct())
        {
            if (y <= bounds.Top + 2 || y >= bounds.Bottom - 2) continue;
            var top = items.Where(i => i.r.Bottom <= y + 2).ToList();
            var bottom = items.Where(i => i.r.Top >= y - 2).ToList();
            if (top.Count == 0 || bottom.Count == 0 || top.Count + bottom.Count != items.Count) continue;
            var a = Build(top, new Rectangle(bounds.X, bounds.Y, bounds.Width, y - bounds.Y));
            var b = Build(bottom, new Rectangle(bounds.X, y, bounds.Width, bounds.Bottom - y));
            if (a != null && b != null)
                return new Node { Vertical = false, Ratio = (double)(y - bounds.Y) / bounds.Height, A = a, B = b };
        }
        return null;
    }

    private static bool RectsClose(Rectangle a, Rectangle b) =>
        Math.Abs(a.Left - b.Left) <= 2 && Math.Abs(a.Top - b.Top) <= 2 &&
        Math.Abs(a.Right - b.Right) <= 2 && Math.Abs(a.Bottom - b.Bottom) <= 2;

    // ---- painting ----

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        var leaves = Leaves();

        using var numberFont = new Font("Segoe UI", 44, FontStyle.Bold);
        using var infoFont = new Font("Segoe UI", 13);
        using var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };

        for (int i = 0; i < leaves.Count; i++)
        {
            var (n, r) = leaves[i];
            var c = OverlayForm.Palette[i % OverlayForm.Palette.Length];
            using var fill = new SolidBrush(Color.FromArgb(46, c));
            using var pen = new Pen(c, 2);
            g.FillRectangle(fill, r);
            g.DrawRectangle(pen, Rectangle.Inflate(r, -1, -1));

            string label = $"{i + 1}";
            string info = $"{n.Name ?? "new zone"}\n{r.Width} × {r.Height}";
            var mid = new RectangleF(r.X, r.Y, r.Width, r.Height);
            using var white = new SolidBrush(Color.FromArgb(235, 235, 235));
            using var gray = new SolidBrush(Color.FromArgb(160, 160, 160));
            g.DrawString(label, numberFont, white, new RectangleF(mid.X, mid.Y - 30, mid.Width, mid.Height), center);
            g.DrawString(info, infoFont, gray, new RectangleF(mid.X, mid.Y + 45, mid.Width, mid.Height), center);
        }

        // Everything outside the design canvas (the taskbar area) is hatched out.
        if (!_overTaskbar)
        {
            using var tbBrush = new SolidBrush(Color.FromArgb(66, 30, 34));
            using var tbText = new SolidBrush(Color.FromArgb(200, 160, 160));
            using var tbFont = new Font("Segoe UI", 11);
            foreach (var m in _monitors)
            {
                var full = m.Full;
                var wa = m.Work;
                var strips = new List<Rectangle>();
                if (wa.Top > full.Top) strips.Add(full with { Height = wa.Top - full.Top });
                if (full.Bottom > wa.Bottom)
                    strips.Add(new Rectangle(full.X, wa.Bottom, full.Width, full.Bottom - wa.Bottom));
                if (wa.Left > full.Left) strips.Add(new Rectangle(full.X, wa.Y, wa.Left - full.Left, wa.Height));
                if (full.Right > wa.Right)
                    strips.Add(new Rectangle(wa.Right, wa.Y, full.Right - wa.Right, wa.Height));
                foreach (var s in strips)
                {
                    g.FillRectangle(tbBrush, s);
                    if (s.Width >= 260 && s.Height >= 16)
                        g.DrawString("taskbar — zones stop here (T places them over it)", tbFont, tbText, s, center);
                }
            }
        }

        string help = "Click: split   Shift+Click: split horizontally   Ctrl+Click: rename   " +
                      "Right-click: remove   Drag borders: resize   " +
                      $"T: over taskbar {(_overTaskbar ? "ON" : "OFF")}   Enter: save   Esc: cancel";
        string? warning = _droppedZones == 0 ? null :
            $"{_droppedZones} zone(s) of this layout didn't fit your current monitors and were left out — " +
            "saving replaces them with what you see here";
        using var barBrush = new SolidBrush(Color.FromArgb(200, 12, 12, 14));
        using var warnBrush = new SolidBrush(Color.FromArgb(220, 120, 40, 20));
        using var helpBrush = new SolidBrush(Color.FromArgb(220, 220, 220));
        using var helpFont = new Font("Segoe UI", 12);
        for (int i = 0; i < _monitors.Count; i++)
        {
            var full = _monitors[i].Full;
            var bar = new RectangleF(full.X, full.Y, full.Width, 40);
            g.FillRectangle(barBrush, bar);
            string text = _monitors.Count > 1 ? $"Monitor {i + 1}   ·   {help}" : help;
            g.DrawString(text, helpFont, helpBrush, bar, center);
            if (warning != null)
            {
                var warnBar = new RectangleF(full.X, full.Y + 40, full.Width, 32);
                g.FillRectangle(warnBrush, warnBar);
                g.DrawString(warning, helpFont, helpBrush, warnBar, center);
            }
        }
    }

    private sealed class NamePrompt : Form
    {
        private readonly TextBox _box = new();
        public string Value => _box.Text.Trim();

        public NamePrompt(string title, string labelText, string initial)
        {
            Text = title;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            // Center on the monitor under the cursor, not across the desktop-wide editor.
            StartPosition = FormStartPosition.Manual;
            ClientSize = new Size(320, 106);
            var wa = Screen.FromPoint(Cursor.Position).WorkingArea;
            Location = new Point(wa.X + (wa.Width - Width) / 2, wa.Y + (wa.Height - Height) / 2);
            MinimizeBox = MaximizeBox = false;
            ShowInTaskbar = false;
            TopMost = true;

            var label = new Label { Text = labelText, Left = 12, Top = 10, AutoSize = true };
            _box.SetBounds(12, 32, 296, 24);
            _box.Text = initial;
            _box.SelectAll();
            var ok = new Button { Text = "Save", DialogResult = DialogResult.OK };
            ok.SetBounds(152, 68, 75, 28);
            var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel };
            cancel.SetBounds(233, 68, 75, 28);
            AcceptButton = ok;
            CancelButton = cancel;
            Controls.AddRange(new Control[] { label, _box, ok, cancel });
        }
    }
}
