using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using StrataTray.Domain.Chat;

namespace StrataTray.UI.Chat
{
    // What the chat asks of the window that shows it. UI thread only.
    interface IChatShell
    {
        void Attach(IChatSurface surface);       // hidden, so the page can load
        void ShowOpening(string text);
        void ShowPage(IChatSurface surface);
        void ShowNotice(string text, ChatAction[] actions);
        void UpdateChat(ChatHeaderView view);
        void HideWindow();
        void CloseMenus();
    }

    // The place between the header and the tabs: a page, a notice with buttons, or the shape of a page that is still loading.
    class ChatPane : Panel
    {
        public event Action<ChatAction> ActionChosen;

        readonly Timer slow = new Timer { Interval = 1000 };
        IChatSurface page;
        string notice = "", openingText = "";
        ChatAction[] actions = new ChatAction[0];
        bool opening, showSlowText, held;
        UiScale ui = Ui.At(96);                       // the window's, see ApplyScale

        public ChatPane()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Palette.Bg;
            slow.Tick += delegate { slow.Stop(); showSlowText = true; Invalidate(); };
        }

        public bool HasPage { get { return page != null; } }

        // While the window grows only the loading shape is drawn: resizing a page on every step would stutter.
        public bool Held
        {
            get { return held; }
            set
            {
                held = value;
                Arrange();
            }
        }

        public void Attach(IChatSurface surface)
        {
            var v = surface as IChatView;
            if (v == null) return;
            v.View.Dock = DockStyle.Fill;
            Controls.Add(v.View);
        }

        // Saying something else while it is still opening does not start the second over.
        public void ShowOpening(string text)
        {
            openingText = text;
            if (opening) { Invalidate(); return; }
            SetState(null, "", null);
            opening = true;
            showSlowText = false;
            slow.Stop();
            slow.Start();
            Invalidate();
        }

        public void ShowPage(IChatSurface surface) { SetState(surface, "", null); }

        public void ShowNotice(string text, ChatAction[] buttons) { SetState(null, text, buttons); }

        void SetState(IChatSurface next, string text, ChatAction[] buttons)
        {
            slow.Stop();
            opening = false;
            if (page != null && page != next) page.HidePage();
            page = next;
            notice = text ?? "";
            actions = buttons ?? new ChatAction[0];
            for (int i = Controls.Count - 1; i >= 0; i--)
            {
                var old = Controls[i] as Button;
                if (old == null) continue;
                Controls.Remove(old);
                old.Dispose();
            }
            foreach (var action in actions)
            {
                ChatAction chosen = action;
                var b = new Button { Text = ChatText.Label(action), Font = ui.Label, TabStop = true };
                ThemedControls.ApplyButton(b, action == actions[0]);
                b.Click += delegate { var handler = ActionChosen; if (handler != null) handler(chosen); };
                Controls.Add(b);
            }
            Arrange();
            Invalidate();
        }

        void Arrange()
        {
            foreach (Control c in Controls)
                if (c is Button) c.Visible = !held;
            if (page != null)
            {
                if (held) page.HidePage(); else page.ShowPage();
            }
            PlaceButtons();
            Invalidate();
        }

        public void ForgetPage(IChatSurface surface)
        {
            if (page == surface) page = null;
        }

        public void FocusPage()
        {
            if (page != null && !held) page.FocusInput();
        }

        // The window moved to a monitor with another DPI, or is about to.
        public void ApplyScale(UiScale next)
        {
            ui = next;
            foreach (Control c in Controls)
                if (c is Button) c.Font = ui.Label;
            PlaceButtons();
            Invalidate();
        }

        public void ApplyTheme()
        {
            BackColor = Palette.Bg;
            foreach (Control c in Controls)
            {
                var b = c as Button;
                if (b != null) ThemedControls.ApplyButton(b, b.Text == (actions.Length > 0 ? ChatText.Label(actions[0]) : ""));
            }
            Invalidate();
        }

        Rectangle NoticeRect()
        {
            int pad = ui.S(24);
            return new Rectangle(pad, Math.Max(ui.S(16), Height / 2 - ui.S(130)), Math.Max(1, Width - 2 * pad), ui.S(120));
        }

        void PlaceButtons()
        {
            int w = Math.Min(ui.S(200), Math.Max(1, Width - ui.S(48))), h = ui.S(32), y = NoticeRect().Bottom + ui.S(12);
            foreach (Control c in Controls)
            {
                var b = c as Button;
                if (b == null) continue;
                b.SetBounds((Width - w) / 2, y, w, h);
                y += h + ui.S(8);
            }
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            PlaceButtons();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Palette.Bg);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            if (notice.Length > 0 && !held)
            {
                TextRenderer.DrawText(g, notice, ui.Label, NoticeRect(), Palette.Ink,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.Bottom | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
                return;
            }
            if (!opening && !held) return;
            // the shape of the page's message box, where it will be
            var box = new Rectangle(ui.S(12), Height - ui.S(112), Math.Max(1, Width - ui.S(24)), ui.S(100));
            using (var path = MiniTabs.Rounded(box, ui.S(12)))
            using (var fill = new SolidBrush(Palette.Surface))
            using (var line = new Pen(Palette.Line))
            {
                g.FillPath(fill, path);
                g.DrawPath(line, path);
            }
            if (opening && showSlowText)
                TextRenderer.DrawText(g, openingText, ui.Label, new Rectangle(0, 0, Width, Math.Max(1, box.Top)), Palette.Muted,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) slow.Dispose();
            base.Dispose(disposing);
        }
    }
}
