using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace StrataTray.UI
{
    // The mini window's two looks: sizes, placement, and the tab row at the bottom. Holds no state.
    static class MiniTabs
    {
        const string GlyphDashboard = "", GlyphChat = "";

        public static int RowHeight(UiScale ui) { return ui.S(34); }
        public static int HeaderHeight(UiScale ui) { return ui.S(60); }
        public static int BannerHeight(UiScale ui) { return ui.S(26); }

        public static Size Dashboard(int cards, bool banner, UiScale ui)
        {
            int rows = cards == 2 ? 1 : 2;
            return new Size(ui.S(340), HeaderHeight(ui) + (banner ? BannerHeight(ui) : 0) + rows * ui.S(92) + ui.S(8) + RowHeight(ui));
        }

        public static Size ChatMinimum(UiScale ui) { return new Size(ui.S(340), ui.S(420)); }

        // width, height: unscaled, as saved. A size that makes no sense becomes the nearest that does.
        public static Size Chat(int width, int height, Rectangle workingArea, UiScale ui)
        {
            return new Size(
                Math.Min(Math.Max(ui.S(Math.Min(width, 10000)), ChatMinimum(ui).Width), workingArea.Width),
                Math.Min(Math.Max(ui.S(Math.Min(height, 10000)), ChatMinimum(ui).Height), workingArea.Height));
        }

        // Where dragging resizes the chat: a WM_NCHITTEST code, or 0 inside.
        public static int ResizeHit(Size client, Point p, UiScale ui)
        {
            int grip = ui.S(5);
            bool left = p.X < grip, right = p.X >= client.Width - grip, top = p.Y < grip, bottom = p.Y >= client.Height - grip;
            if (top) return left ? 13 : right ? 14 : 12;         // HTTOPLEFT, HTTOPRIGHT, HTTOP
            if (bottom) return left ? 16 : right ? 17 : 15;      // HTBOTTOMLEFT, HTBOTTOMRIGHT, HTBOTTOM
            return left ? 10 : right ? 11 : 0;                   // HTLEFT, HTRIGHT
        }

        // anchor: the window's bottom-right corner, so the tabs stay where they are when the size changes.
        // Staying inside the working area comes first.
        public static Rectangle Place(Point anchor, Size size, Rectangle workingArea)
        {
            int x = Math.Max(workingArea.Left, Math.Min(anchor.X - size.Width, workingArea.Right - size.Width));
            int y = Math.Max(workingArea.Top, Math.Min(anchor.Y - size.Height, workingArea.Bottom - size.Height));
            return new Rectangle(x, y, size.Width, size.Height);
        }

        // What is saved is the top-left corner of the dashboard without its banner, whatever is showing now.
        public static Point ToSaved(Point anchor, int cards, UiScale ui) { return anchor - Dashboard(cards, false, ui); }
        public static Point FromSaved(Point saved, int cards, UiScale ui) { return saved + Dashboard(cards, false, ui); }

        // As wide as the dashboard and at the right edge, so a wider chat does not move the tabs under the pointer.
        public static Rectangle Row(Size client, UiScale ui)
        {
            int width = Math.Min(client.Width, ui.S(340)) - 2;
            return new Rectangle(client.Width - 1 - width, client.Height - RowHeight(ui), width, RowHeight(ui) - 1);
        }

        // 0 dashboard, 1 chat, -1 neither
        public static int Hit(Rectangle row, Point p)
        {
            if (!row.Contains(p)) return -1;
            return p.X < row.Left + row.Width / 2 ? 0 : 1;
        }

        public static void Draw(Graphics g, Rectangle row, bool chatShown, int hover, bool newAnswer, UiScale ui)
        {
            using (var line = new Pen(Palette.Line)) g.DrawLine(line, 1, row.Top, row.Right, row.Top);
            for (int i = 0; i < 2; i++)
            {
                bool on = (i == 1) == chatShown;
                int half = row.Width / 2;
                var r = new Rectangle(row.Left + i * half, row.Top, half, row.Height);
                var ink = on ? Palette.Accent : hover == i ? Palette.Ink : Palette.Muted;
                string text = i == 0 ? "대시보드" : "채팅";
                var flags = TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine;
                int tw = TextRenderer.MeasureText(g, text, on ? ui.MenuTitle : ui.Label, Size.Empty, flags).Width, gw = ui.S(16), gap = ui.S(5);
                int x = r.Left + (r.Width - gw - gap - tw) / 2;
                TextRenderer.DrawText(g, i == 0 ? GlyphDashboard : GlyphChat, ui.Glyph, new Rectangle(x, r.Top, gw + ui.S(4), r.Height), ink, flags);
                TextRenderer.DrawText(g, text, on ? ui.MenuTitle : ui.Label, new Rectangle(x + gw + gap, r.Top, tw + ui.S(6), r.Height), ink, flags);
                if (on)
                    using (var b = new SolidBrush(Palette.Accent)) g.FillRectangle(b, r.Left + ui.S(16), r.Top, r.Width - ui.S(32), ui.S(2));
                if (i == 1 && newAnswer)
                    using (var b = new SolidBrush(Palette.Danger)) g.FillEllipse(b, x + gw + gap + tw + ui.S(4), r.Top + ui.S(8), ui.S(7), ui.S(7));
            }
        }

        // Losing activation hides the window, unless it is pinned, its own menu is open, or the window that takes over is
        // its own dialog (the page's file picker belongs to another process but is owned by this window).
        public static bool ShouldHide(bool pinned, bool menuOpen, bool ownDialogTakesOver)
        {
            return !pinned && !menuOpen && !ownDialogTakesOver;
        }

        public static GraphicsPath Rounded(Rectangle r, int radius)
        {
            int d = radius * 2;
            var p = new GraphicsPath();
            p.AddArc(r.Left, r.Top, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Top, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }
}
