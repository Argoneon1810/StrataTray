using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace StrataTray.UI
{
    sealed class DarkTwoLineMenuItem
    {
        public readonly string Title;
        public readonly string Subtitle;
        public readonly string StatusBadge;
        public readonly string StateKey;
        public readonly bool IsChecked;
        public readonly bool IsAlive;

        public DarkTwoLineMenuItem(string title, string subtitle, string statusBadge, string stateKey, bool isChecked, bool isAlive)
        {
            Title = title ?? "";
            Subtitle = subtitle ?? "";
            StatusBadge = statusBadge ?? "";
            StateKey = string.IsNullOrEmpty(stateKey) ? "idle" : stateKey;
            IsChecked = isChecked;
            IsAlive = isAlive;
        }
    }

    sealed class ThemedMenuColorTable : ProfessionalColorTable
    {
        readonly Func<ThemePalette> getPalette;

        public ThemedMenuColorTable(Func<ThemePalette> getPalette)
        {
            this.getPalette = getPalette ?? delegate { return Palette.Current; };
            UseSystemColors = false;
        }

        ThemePalette P { get { return getPalette(); } }

        public override Color ToolStripDropDownBackground { get { return P.Surface; } }
        public override Color MenuBorder { get { return P.Line; } }
        public override Color MenuItemBorder { get { return Color.Transparent; } }
        public override Color MenuItemSelected { get { return P.Surface2; } }
        public override Color MenuItemSelectedGradientBegin { get { return P.Surface2; } }
        public override Color MenuItemSelectedGradientEnd { get { return P.Surface2; } }
        public override Color MenuItemPressedGradientBegin { get { return P.Surface2; } }
        public override Color MenuItemPressedGradientEnd { get { return P.Surface2; } }
        public override Color ImageMarginGradientBegin { get { return P.Surface; } }
        public override Color ImageMarginGradientMiddle { get { return P.Surface; } }
        public override Color ImageMarginGradientEnd { get { return P.Surface; } }
        public override Color SeparatorDark { get { return P.Line; } }
        public override Color SeparatorLight { get { return P.Line; } }
        public override Color CheckBackground { get { return Color.Transparent; } }
        public override Color CheckSelectedBackground { get { return Color.Transparent; } }
        public override Color CheckPressedBackground { get { return Color.Transparent; } }
    }

    // System-theme-aware ToolStrip renderer shared by MiniForm's 2-line deck popup and TrayContext's 1-line menu.
    sealed class DarkMenuRenderer : ToolStripProfessionalRenderer
    {
        readonly Func<ThemePalette> getPalette;

        public DarkMenuRenderer(UiScale scale) : this(delegate { return Palette.Current; }, scale) { }

        public DarkMenuRenderer(Func<ThemePalette> getPalette, UiScale scale) : base(new ThemedMenuColorTable(getPalette))
        {
            this.getPalette = getPalette ?? delegate { return Palette.Current; };
            Scale = scale;
            RoundedEdges = false;
        }

        // The DPI the menu's items were sized for (the monitor it opens on).
        public UiScale Scale { get; set; }

        ThemePalette P { get { return getPalette(); } }

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            using (var b = new SolidBrush(P.Surface))
                e.Graphics.FillRectangle(b, e.AffectedBounds);
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            var r = e.AffectedBounds;
            if (r.Width <= 1 || r.Height <= 1) return;
            using (var pen = new Pen(P.Line))
                e.Graphics.DrawRectangle(pen, r.Left, r.Top, r.Width - 1, r.Height - 1);
        }

        protected override void OnRenderImageMargin(ToolStripRenderEventArgs e)
        {
            using (var b = new SolidBrush(P.Surface))
                e.Graphics.FillRectangle(b, e.AffectedBounds);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            int inset = Scale.S(8);
            int y = e.Item.Height / 2;
            int right = Math.Max(inset, e.Item.Width - inset);
            using (var pen = new Pen(P.Line))
                e.Graphics.DrawLine(pen, inset, y, right, y);
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            var p = P;
            var g = e.Graphics;
            var full = new Rectangle(Point.Empty, e.Item.Size);
            using (var bg = new SolidBrush(p.Surface))
                g.FillRectangle(bg, full);

            if (!e.Item.Selected || !e.Item.Enabled) return;

            int mx = Scale.S(4);
            int my = Scale.S(1);
            var hi = new Rectangle(mx, my, Math.Max(1, e.Item.Width - 2 * mx), Math.Max(1, e.Item.Height - 2 * my));
            using (var path = Rounded(hi, Scale.S(4)))
            using (var fill = new SolidBrush(p.Surface2))
            {
                var prev = g.SmoothingMode;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.FillPath(fill, path);
                g.SmoothingMode = prev;
            }
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            // Fixed-width deck items render their own aligned checkmark inside OnRenderItemText.
            if (!e.Item.AutoSize || e.Item.Tag is DarkTwoLineMenuItem) return;
            DrawCheckmark(e.Graphics, e.ImageRectangle, P.Accent, Scale);
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            var p = P;
            var twoLine = e.Item.Tag as DarkTwoLineMenuItem;
            if (twoLine != null)
            {
                RenderTwoLineItem(e.Graphics, e.Item, twoLine, p, Scale);
                return;
            }

            if (!e.Item.AutoSize)
            {
                RenderFixedSingleLineItem(e.Graphics, e.Item, p, Scale);
                return;
            }

            e.TextColor = e.Item.Enabled ? p.Ink : p.Muted;
            e.TextFormat |= TextFormatFlags.NoPrefix;
            base.OnRenderItemText(e);
        }

        static void RenderFixedSingleLineItem(Graphics g, ToolStripItem item, ThemePalette p, UiScale ui)
        {
            var menuItem = item as ToolStripMenuItem;
            bool isChecked = menuItem != null && menuItem.Checked;
            int padX = ui.S(10);
            int checkSize = ui.S(14);
            if (isChecked)
            {
                var checkRect = new Rectangle(padX, (item.Height - checkSize) / 2, checkSize, checkSize);
                DrawCheckmark(g, checkRect, p.Accent, ui);
            }

            int textX = ui.S(28);
            int textW = Math.Max(ui.S(20), item.Width - textX - padX);
            var textRect = new Rectangle(textX, 0, textW, item.Height);
            Font font = ui.Label;
            Color color = item.Enabled ? p.Ink : p.Muted;
            TextRenderer.DrawText(g, item.Text ?? "", font, textRect, color,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }

        static void RenderTwoLineItem(Graphics g, ToolStripItem item, DarkTwoLineMenuItem model, ThemePalette p, UiScale ui)
        {
            int padX = ui.S(10);
            int checkSize = ui.S(14);
            if (model.IsChecked)
            {
                var checkRect = new Rectangle(padX, ui.S(7), checkSize, checkSize);
                DrawCheckmark(g, checkRect, p.Accent, ui);
            }

            int textX = ui.S(28);
            int right = item.Width - padX;
            Font titleFont = ui.MenuTitle;
            Font subFont = ui.Sub;
            var flags = TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;

            // Right-aligned status dot + status badge on line 1.
            int statusLeft = right;
            if (!string.IsNullOrEmpty(model.StatusBadge))
            {
                Size badgeSz = TextRenderer.MeasureText(g, model.StatusBadge, subFont, Size.Empty, TextFormatFlags.NoPadding);
                int dotSize = ui.S(6);
                int dotGap = ui.S(5);
                int badgeW = Math.Min(badgeSz.Width + ui.S(2), ui.S(96));
                int badgeX = right - badgeW;
                int dotX = badgeX - dotGap - dotSize;
                statusLeft = dotX - ui.S(8);

                var prev = g.SmoothingMode;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var dotBrush = new SolidBrush(p.ForState(model.StateKey)))
                    g.FillEllipse(dotBrush, dotX, ui.S(11), dotSize, dotSize);
                g.SmoothingMode = prev;

                Color badgeColor = model.IsAlive ? p.Muted : p.Danger;
                TextRenderer.DrawText(g, model.StatusBadge, subFont,
                    new Rectangle(badgeX, ui.S(7), badgeW, ui.S(15)),
                    badgeColor, TextFormatFlags.Right | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
            }

            int titleW = Math.Max(ui.S(24), statusLeft - textX);
            Color titleColor = model.IsAlive ? p.Ink : p.Muted;
            TextRenderer.DrawText(g, model.Title, titleFont,
                new Rectangle(textX, ui.S(5), titleW, ui.S(17)),
                titleColor, flags);

            if (!string.IsNullOrEmpty(model.Subtitle))
            {
                int subW = Math.Max(ui.S(24), right - textX);
                TextRenderer.DrawText(g, model.Subtitle, subFont,
                    new Rectangle(textX, ui.S(24), subW, ui.S(15)),
                    p.Muted, flags);
            }
        }

        static void DrawCheckmark(Graphics g, Rectangle bounds, Color accent, UiScale ui)
        {
            if (bounds.Width <= 4 || bounds.Height <= 4) return;
            float cx = bounds.Left + bounds.Width * 0.5f;
            float cy = bounds.Top + bounds.Height * 0.5f;
            float s = Math.Min(bounds.Width, bounds.Height) * 0.32f;
            var pts = new[]
            {
                new PointF(cx - s * 1.15f, cy + s * 0.05f),
                new PointF(cx - s * 0.25f, cy + s * 0.95f),
                new PointF(cx + s * 1.25f, cy - s * 0.85f)
            };

            var prev = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var pen = new Pen(accent, Math.Max(1.6f, ui.S(1.6f))))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                pen.LineJoin = LineJoin.Round;
                g.DrawLines(pen, pts);
            }
            g.SmoothingMode = prev;
        }

        static GraphicsPath Rounded(Rectangle r, int radius)
        {
            int maxD = Math.Max(2, Math.Min(r.Width, r.Height));
            int d = Math.Min(Math.Max(2, radius * 2), maxD);
            var p = new GraphicsPath();
            p.AddArc(r.Left, r.Top, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Top, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }

    static class DarkMenuFactory
    {
        // Called again each time the menu opens: it opens on the monitor under the pointer.
        public static void ApplyTrayStyle(ContextMenuStrip menu)
        {
            if (menu == null) return;
            var p = Palette.TrayCurrent;
            var ui = Ui.AtPoint(Cursor.Position);
            var renderer = menu.Renderer as DarkMenuRenderer;
            if (renderer == null)
                menu.Renderer = new DarkMenuRenderer(delegate { return Palette.TrayCurrent; }, ui);
            else
                renderer.Scale = ui;
            menu.BackColor = p.Surface;
            menu.ForeColor = p.Ink;
            menu.Font = ui.Label;
            menu.ShowImageMargin = true;
            menu.ShowCheckMargin = false;
            menu.Padding = new Padding(0, ui.S(4), 0, ui.S(4));
        }

        public static ContextMenuStrip CreateDeckMenu(UiScale ui)
        {
            var p = Palette.Current;
            var menu = new ContextMenuStrip();
            menu.Renderer = new DarkMenuRenderer(delegate { return Palette.Current; }, ui);
            menu.BackColor = p.Surface;
            menu.ForeColor = p.Ink;
            menu.Font = ui.Label;
            menu.ShowImageMargin = false;
            menu.ShowCheckMargin = false;
            menu.LayoutStyle = ToolStripLayoutStyle.VerticalStackWithOverflow;
            menu.Padding = new Padding(0, ui.S(4), 0, ui.S(4));
            return menu;
        }

        // Locks ContextMenuStrip dimensions so WinForms AutoSize never shrinks the 2-line popup below deck width.
        public static void FinalizeDeckMenu(ContextMenuStrip menu, int menuWidth, UiScale ui)
        {
            if (menu == null) return;
            int width = Math.Max(ui.S(200), menuWidth);
            int itemWidth = width - 2;
            int totalHeight = menu.Padding.Vertical + 2;
            for (int i = 0; i < menu.Items.Count; i++)
            {
                var item = menu.Items[i];
                item.AutoSize = false;
                item.Margin = Padding.Empty;
                item.Width = itemWidth;
                totalHeight += item.Height;
            }
            menu.AutoSize = false;
            var size = new Size(width, totalHeight);
            menu.MinimumSize = size;
            menu.MaximumSize = size;
            menu.Size = size;
        }

        public static ToolStripMenuItem CreateFixedSingleItem(string text, int itemWidth, bool isChecked, EventHandler onClick, UiScale ui)
        {
            var item = new ToolStripMenuItem(text, null, onClick);
            item.AutoSize = false;
            item.Margin = Padding.Empty;
            item.Size = new Size(itemWidth, ui.S(28));
            item.Checked = isChecked;
            return item;
        }

        public static ToolStripMenuItem CreateTwoLineItem(InstanceMenuItemView entry, int itemWidth, EventHandler onClick, UiScale ui)
        {
            var item = new ToolStripMenuItem(entry.Title, null, onClick);
            item.AutoSize = false;
            item.Margin = Padding.Empty;
            item.Size = new Size(itemWidth, ui.S(46));
            item.Checked = entry.IsSelected;
            item.Tag = new DarkTwoLineMenuItem(
                entry.Title,
                entry.Subtitle,
                entry.StatusBadge,
                entry.StateKey,
                entry.IsSelected,
                entry.IsAlive);
            return item;
        }

        public static ToolStripSeparator CreateFixedSeparator(int itemWidth, UiScale ui)
        {
            var sep = new ToolStripSeparator();
            sep.AutoSize = false;
            sep.Margin = Padding.Empty;
            sep.Size = new Size(itemWidth, ui.S(7));
            return sep;
        }
    }
}
