using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace StrataTray.UI
{
    sealed class ThemedGroupBox : GroupBox
    {
        public ThemedGroupBox()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            var p = Palette.Current;
            var ui = Ui.Of(this);
            using (var bg = new SolidBrush(p.Bg))
                g.FillRectangle(bg, ClientRectangle);

            Font font = Font ?? SystemFonts.DefaultFont;
            string caption = Text ?? "";
            Size textSz = TextRenderer.MeasureText(g, caption, font, Size.Empty, TextFormatFlags.NoPadding);
            int topY = Math.Max(ui.S(7), textSz.Height / 2);
            var box = new Rectangle(0, topY, Math.Max(4, Width - 1), Math.Max(4, Height - topY - 1));

            var prev = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var path = Rounded(box, ui.S(6)))
            using (var pen = new Pen(p.Line))
                g.DrawPath(pen, path);
            g.SmoothingMode = prev;

            if (caption.Length > 0)
            {
                int tx = ui.S(10);
                var clearRect = new Rectangle(tx - ui.S(4), 0, Math.Min(Width - tx, textSz.Width + ui.S(8)), textSz.Height + ui.S(2));
                using (var bg = new SolidBrush(p.Bg))
                    g.FillRectangle(bg, clearRect);
                TextRenderer.DrawText(g, caption, font, new Rectangle(tx, 0, Width - tx - ui.S(8), textSz.Height + ui.S(2)),
                    p.Muted, TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
            }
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

    // ComboBox that paints its border and dropdown arrow button with Palette tokens (eliminates white WinForms chrome in Dark Mode).
    sealed class ThemedComboBox : ComboBox
    {
        const int WmPaint = 0x000F;
        const int WmPrint = 0x0317;
        const int WmPrintClient = 0x0318;
        const int SmCxVScroll = 2;

        public ThemedComboBox(UiScale ui)
        {
            DropDownStyle = ComboBoxStyle.DropDownList;
            FlatStyle = FlatStyle.Flat;
            DrawMode = DrawMode.OwnerDrawFixed;
            ItemHeight = ui.S(18);
        }

        protected override void OnDrawItem(DrawItemEventArgs e)
        {
            var p = Palette.Current;
            bool selected = (e.State & DrawItemState.Selected) != 0 && (e.State & DrawItemState.ComboBoxEdit) == 0;
            Color bgColor = !Enabled ? p.Bg : (selected ? p.Surface2 : p.Surface);
            using (var bg = new SolidBrush(bgColor))
                e.Graphics.FillRectangle(bg, e.Bounds);

            if (e.Index < 0 || e.Index >= Items.Count) return;
            string text = Items[e.Index] as string ?? "";
            Color fg = Enabled ? p.Ink : p.Muted;
            var ui = Ui.Of(this);
            var rect = new Rectangle(e.Bounds.Left + ui.S(4), e.Bounds.Top, Math.Max(10, e.Bounds.Width - ui.S(6)), e.Bounds.Height);
            TextRenderer.DrawText(e.Graphics, text, Font, rect, fg,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (m.Msg == WmPaint)
            {
                using (var g = Graphics.FromHwnd(Handle))
                    PaintChrome(g);
            }
            else if ((m.Msg == WmPrint || m.Msg == WmPrintClient) && m.WParam != IntPtr.Zero)
            {
                using (var g = Graphics.FromHdc(m.WParam))
                    PaintChrome(g);
            }
        }

        void PaintChrome(Graphics g)
        {
            var p = Palette.Current;
            var ui = Ui.Of(this);
            int btnW = Ui.Metric(SmCxVScroll, ui, SystemInformation.VerticalScrollBarWidth);
            Color fill = Enabled ? p.Surface : p.Bg;

            // Clean inner ring to cover WinForms' default 2px white frame.
            using (var innerPen = new Pen(fill, 2f))
                g.DrawRectangle(innerPen, 1, 1, Width - 3, Height - 3);

            // Repaint dropdown arrow button area cleanly (including the 2px left divider of WinForms' flat button).
            var btnRect = new Rectangle(Width - btnW - 3, 1, btnW + 2, Height - 2);
            using (var btnBg = new SolidBrush(fill))
                g.FillRectangle(btnBg, btnRect);

            // Crisp vector chevron centered in the arrow button.
            float cx = (Width - btnW - 1) + btnW * 0.5f;
            float cy = btnRect.Top + btnRect.Height * 0.5f;
            float hw = ui.S(3.5f);
            float hh = ui.S(2f);
            var pts = new[]
            {
                new PointF(cx - hw, cy - hh),
                new PointF(cx, cy + hh),
                new PointF(cx + hw, cy - hh)
            };
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var chevPen = new Pen(Enabled ? p.Muted : p.Unloaded, Math.Max(1.3f, ui.S(1.3f))))
            {
                chevPen.StartCap = LineCap.Round;
                chevPen.EndCap = LineCap.Round;
                chevPen.LineJoin = LineJoin.Round;
                g.DrawLines(chevPen, pts);
            }

            // Crisp 1px outer border.
            using (var border = new Pen(Focused ? p.Accent : p.Line))
                g.DrawRectangle(border, 0, 0, Width - 1, Height - 1);
        }
    }

    static class ThemedControls
    {
        public static void ConfigureListBox(ListBox lb, UiScale ui)
        {
            lb.BorderStyle = BorderStyle.FixedSingle;
            lb.DrawMode = DrawMode.OwnerDrawFixed;
            lb.ItemHeight = ui.S(24);
            lb.DrawItem += delegate(object sender, DrawItemEventArgs e)
            {
                var p = Palette.Current;
                var at = Ui.Of(lb);
                bool selected = (e.State & DrawItemState.Selected) != 0;
                using (var bg = new SolidBrush(selected ? p.SelectionBg : p.Surface))
                    e.Graphics.FillRectangle(bg, e.Bounds);

                if (e.Index < 0 || e.Index >= lb.Items.Count) return;

                if (selected)
                {
                    using (var bar = new SolidBrush(p.Accent))
                        e.Graphics.FillRectangle(bar, e.Bounds.Left, e.Bounds.Top + at.S(3), at.S(3), Math.Max(2, e.Bounds.Height - at.S(6)));
                }

                string text = lb.Items[e.Index] as string ?? "";
                var rect = new Rectangle(e.Bounds.Left + at.S(9), e.Bounds.Top, Math.Max(10, e.Bounds.Width - at.S(14)), e.Bounds.Height);
                TextRenderer.DrawText(e.Graphics, text, lb.Font, rect, p.Ink,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            };
        }

        public static void ApplyButton(Button btn, bool isPrimary)
        {
            var p = Palette.Current;
            btn.FlatStyle = FlatStyle.Flat;
            btn.BackColor = isPrimary ? p.SelectionBg : p.Surface2;
            btn.ForeColor = p.Ink;
            btn.FlatAppearance.BorderSize = 1;
            btn.FlatAppearance.BorderColor = isPrimary ? p.Accent : p.Line;
            btn.FlatAppearance.MouseOverBackColor = p.ControlHover;
            btn.FlatAppearance.MouseDownBackColor = p.Line;
        }

        public static void ApplyTextBox(TextBox tb)
        {
            var p = Palette.Current;
            tb.BorderStyle = BorderStyle.FixedSingle;
            tb.BackColor = p.Surface;
            tb.ForeColor = p.Ink;
        }
    }
}
