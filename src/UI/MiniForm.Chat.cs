using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using StrataTray.Domain.Chat;
using StrataTray.UI.Chat;

namespace StrataTray.UI
{
    // The mini window as the chat's shell: the two looks, growing and shrinking, and not closing under its own dialogs.
    partial class MiniForm : IChatShell
    {
        [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr hWnd, uint flags);
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll", SetLastError = true)]
        static extern bool SystemParametersInfo(uint action, uint param, out bool value, uint winIni);

        const int WmActivate = 0x0006, WmGetMinMaxInfo = 0x0024, WmNcHitTest = 0x0084, WmExitSizeMove = 0x0232;
        const uint GaRootOwner = 3, SpiGetClientAreaAnimation = 0x1042;
        const int GrowMs = 200;

        public event Action<bool> ChatVisibleChanged;         // the chat is on screen, or no longer is
        public event Action<ChatAction> ChatActionRequested;
        public event Action PagePressed;                      // for menus this window does not own
        public event Action<int, int, Point> ChatResized;    // unscaled width and height, and where the window is now
        public Func<bool> ReopensAsChat;                     // asked each time the window is opened

        readonly ChatPane pane = new ChatPane { Visible = false };
        readonly Timer grow = new Timer { Interval = 15 };
        ChatHeaderView chat = new ChatHeaderView();
        Point anchor;                                         // bottom-right corner, see MiniTabs.Place
        Rectangle growFrom, growTo;
        DateTime growStart;
        bool chatTab, reportedVisible, ownDialogTakesOver;

        public bool ChatShown { get { return chatTab; } }

        void InitChat()
        {
            pane.ApplyScale(ui);
            Controls.Add(pane);
            grow.Tick += delegate { GrowStep(); };
            pane.ActionChosen += OnChatAction;
        }

        void OnChatAction(ChatAction action)
        {
            if (action == ChatAction.SwitchServer) { ShowInstanceMenu(new Point(ui.S(8), header.Bottom - ui.S(2))); return; }
            if (action == ChatAction.OpenSettings) Hide();
            var handler = ChatActionRequested;
            if (handler != null) handler(action);
        }

        // ------------------------------------------------------------ the two looks
        Size SizeNow()
        {
            return chatTab ? MiniTabs.Chat(options.ChatWidth, options.ChatHeight, WorkingArea(), ui) : MiniTabs.Dashboard(options != null ? options.MiniCount : 4, HasBanner, ui);
        }

        Rectangle WorkingArea()
        {
            return Screen.FromPoint(new Point(anchor.X - ui.S(170), anchor.Y - ui.S(20))).WorkingArea;
        }

        void ShowTab(bool toChat)
        {
            if (chatTab == toChat)
            {
                if (toChat) pane.FocusPage();
                return;
            }
            chatTab = toChat;
            pane.Visible = toChat;
            var target = MiniTabs.Place(anchor, SizeNow(), WorkingArea());
            if (Visible && AnimationsOn())
            {
                pane.Held = true;
                growFrom = Bounds;
                growTo = target;
                growStart = DateTime.UtcNow;
                grow.Start();
            }
            else Settle(target);
            ReportChatVisible();
        }

        void GrowStep()
        {
            double t = Math.Min(1, (DateTime.UtcNow - growStart).TotalMilliseconds / GrowMs);
            if (t >= 1) { Settle(growTo); return; }
            double eased = 1 - (1 - t) * (1 - t);
            Func<int, int, int> mid = delegate(int a, int b) { return a + (int)Math.Round((b - a) * eased); };
            Bounds = Rectangle.FromLTRB(mid(growFrom.Left, growTo.Left), mid(growFrom.Top, growTo.Top),
                mid(growFrom.Right, growTo.Right), mid(growFrom.Bottom, growTo.Bottom));
            Refresh();
        }

        void Settle(Rectangle target)
        {
            grow.Stop();
            Bounds = target;
            pane.Held = false;
            Invalidate();
            if (chatTab) pane.FocusPage();
        }

        static bool AnimationsOn()
        {
            bool on;
            return SystemParametersInfo(SpiGetClientAreaAnimation, 0, out on, 0) && on;
        }

        // The size changed for another reason than the tabs (cards, banner): keep the bottom edge.
        void UpdateWindowSize(bool reposition)
        {
            if (reposition && Visible) { PlaceWindow(); return; }
            if (grow.Enabled) grow.Stop();
            Settle(MiniTabs.Place(anchor, SizeNow(), WorkingArea()));
        }

        // Sized for the monitor it is going to, so arriving there does not change it again.
        void PlaceWindow()
        {
            int cards = options.MiniCount;
            if (options.Pinned && options.MiniX >= 0 && options.MiniY >= 0)
            {
                var p = new Point(options.MiniX, options.MiniY);
                foreach (var sc in Screen.AllScreens)
                    if (sc.WorkingArea.Contains(p))
                    {
                        UseScaleOf(p);
                        anchor = MiniTabs.FromSaved(p, cards, ui);
                        Settle(MiniTabs.Place(anchor, SizeNow(), sc.WorkingArea));
                        return;
                    }
            }
            var wa = Screen.FromPoint(Cursor.Position).WorkingArea;
            UseScaleOf(new Point(wa.Right - 1, wa.Bottom - 1));
            anchor = new Point(wa.Right - ui.S(12), wa.Bottom - ui.S(12));
            Settle(MiniTabs.Place(anchor, SizeNow(), wa));
        }

        void UseScaleOf(Point p)
        {
            var next = Ui.AtPoint(p);
            if (next == ui) return;
            ui = next;
            pane.ApplyScale(ui);
        }

        // Moved to a monitor with another DPI, or the scale changed: the same window at the new size, its tabs where
        // Windows suggests (the bottom-right corner, see MiniTabs.Place).
        protected override void RescaleContent(UiScale from, UiScale to, Rectangle? suggested)
        {
            pane.ApplyScale(ui);
            if (suggested.HasValue) anchor = new Point(suggested.Value.Right, suggested.Value.Bottom);
            if (grow.Enabled) { grow.Stop(); pane.Held = false; }
            Bounds = MiniTabs.Place(anchor, SizeNow(), WorkingArea());
            PlacePane();
            Invalidate();
        }

        // After a drag the window is where the user wants it.
        void AnchorHere() { anchor = new Point(Right, Bottom); }

        Point SavedPlace() { return MiniTabs.ToSaved(anchor, options.MiniCount, ui); }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            PlacePane();
        }

        void PlacePane()
        {
            if (pane == null) return;
            int top = MiniTabs.HeaderHeight(ui) + (HasBanner ? MiniTabs.BannerHeight(ui) : 0);
            int edge = ui.S(5);                               // the page must leave the resize edges free
            pane.SetBounds(edge, top, Math.Max(1, ClientSize.Width - 2 * edge), Math.Max(1, ClientSize.Height - top - MiniTabs.RowHeight(ui) - ui.S(8)));
        }

        // ------------------------------------------------------------ opening, hiding, being seen
        void ChooseTabForOpening()
        {
            bool asChat = ReopensAsChat != null && ReopensAsChat();
            chatTab = asChat;
            pane.Visible = asChat;
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (!Visible && grow != null && grow.Enabled) Settle(growTo);
            ReportChatVisible();
        }

        void ReportChatVisible()
        {
            bool now = Visible && chatTab;
            if (now == reportedVisible) return;
            reportedVisible = now;
            var handler = ChatVisibleChanged;
            if (handler != null) handler(now);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WmActivate && (m.WParam.ToInt64() & 0xFFFF) == 0)
            {
                // the window taking over; not given when it belongs to another process
                IntPtr next = m.LParam != IntPtr.Zero ? m.LParam : GetForegroundWindow();
                ownDialogTakesOver = next != IntPtr.Zero && next != Handle && GetAncestor(next, GaRootOwner) == Handle;
            }
            if (m.Msg == WmNcHitTest && chatTab && !grow.Enabled)
            {
                long at = m.LParam.ToInt64();
                int hit = MiniTabs.ResizeHit(ClientSize, PointToClient(new Point((short)(at & 0xFFFF), (short)((at >> 16) & 0xFFFF))), ui);
                if (hit != 0) { m.Result = new IntPtr(hit); return; }
            }
            base.WndProc(ref m);
            if (m.Msg == WmGetMinMaxInfo && chatTab && !grow.Enabled)
            {
                // POINT ptMinTrackSize is the fourth of five points
                Size least = MiniTabs.ChatMinimum(ui);
                Marshal.WriteInt32(m.LParam, 24, least.Width);
                Marshal.WriteInt32(m.LParam, 28, least.Height);
            }
            else if (m.Msg == WmExitSizeMove && chatTab) OnResizedByUser();
        }

        void OnResizedByUser()
        {
            AnchorHere();
            var handler = ChatResized;
            if (handler != null) handler((int)Math.Round(Width / ui.Scale), (int)Math.Round(Height / ui.Scale), SavedPlace());
        }

        // ------------------------------------------------------------ IChatShell
        void IChatShell.Attach(IChatSurface surface) { pane.Attach(surface); }
        void IChatShell.ShowOpening(string text) { pane.ShowOpening(text); }

        void IChatShell.ShowPage(IChatSurface surface)
        {
            pane.ShowPage(surface);
            if (Visible && chatTab) pane.FocusPage();
        }

        void IChatShell.ShowNotice(string text, ChatAction[] actions) { pane.ShowNotice(text, actions); }
        void IChatShell.HideWindow() { Hide(); }

        void IChatShell.CloseMenus()
        {
            popupHost.CloseByClick();
            var handler = PagePressed;
            if (handler != null) handler();
        }

        void IChatShell.UpdateChat(ChatHeaderView view)
        {
            chat = view ?? new ChatHeaderView();
            PlacePane();
            if (Visible) Invalidate();
        }
    }
}
