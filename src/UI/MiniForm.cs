using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using StrataTray.Domain;
using StrataTray.UI.Chat;

namespace StrataTray.UI
{
    // The dashboard look and the header. The chat look is in MiniForm.Chat.cs.
    partial class MiniForm : ScaledForm
    {
        public event EventHandler OpenFullRequested, SettingsRequested;
        public event Action<bool, int, int> LayoutChanged;
        public event Action<string> InstanceSelected;

        readonly MiniPopupHost popupHost;
        MiniViewOptions options;
        Snapshot snap;
        string baseUrl = "";
        InstanceRosterView roster;
        string transientNotice = "";
        DateTime autoHiddenAt = DateTime.MinValue;
        Rectangle btnSwitch, btnSettings, btnPin, btnFull, header, bannerRect;
        int hoverHit;   // 0=none, 1=switch, 2=settings, 3=pin, 4=full, 5=banner, 6=dashboard tab, 7=chat tab
        bool dragging;
        Point dragFrom;

        // Segoe MDL2 Assets: Settings, Pin, Pinned, FullScreen
        const string GlyphSettings = "\uE713", GlyphPin = "\uE718", GlyphPinned = "\uE840", GlyphFull = "\uE740";

        public MiniForm(MiniViewOptions options)
        {
            this.options = options;
            popupHost = new MiniPopupHost(this, delegate { return this.options != null && this.options.Pinned; }, AutoHideNow);
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            DoubleBuffered = true;
            BackColor = Palette.Bg;
            KeyPreview = true;
            InitChat();
            ApplyOptions(options);
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x80;   // WS_EX_TOOLWINDOW: no Alt+Tab entry
                return cp;
            }
        }

        public bool JustAutoHidden { get { return (DateTime.UtcNow - autoHiddenAt).TotalMilliseconds < 300; } }

        bool HasBanner
        {
            get
            {
                if (!string.IsNullOrEmpty(transientNotice)) return true;
                if (chatTab) return chat.Band.Length > 0;
                if (roster == null) return false;
                if (!string.IsNullOrEmpty(roster.MismatchNotice)) return true;
                if (!roster.IsInitialScanPending && !roster.HasAnyAlive && !roster.SelectedIsPinnedOffline) return true;
                return false;
            }
        }

        public void ApplyOptions(MiniViewOptions next)
        {
            bool countChanged = options == null || options.MiniCount != next.MiniCount;
            options = next;
            UpdateWindowSize(countChanged);
            Invalidate();
        }

        public void ApplyRoster(InstanceRosterView next)
        {
            bool hadBanner = HasBanner;
            roster = next;
            if (roster == null || !roster.SelectedIsPinnedOffline)
                transientNotice = "";
            if (hadBanner != HasBanner)
                UpdateWindowSize(false);
            if (Visible) Invalidate();
        }

        public void ApplyTheme()
        {
            BackColor = Palette.Bg;
            pane.ApplyTheme();
            Invalidate();
        }

        public void ShowNearTray()
        {
            ChooseTabForOpening();
            PlaceWindow();
            Show();
            Activate();
            if (chatTab) pane.FocusPage();
        }

        public void UpdateSnapshot(Snapshot s, string url)
        {
            snap = s;
            baseUrl = url ?? "";
            if (Visible) Invalidate();
        }

        void AutoHideNow()
        {
            autoHiddenAt = DateTime.UtcNow;
            Hide();
        }

        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            if (MiniTabs.ShouldHide(options.Pinned, popupHost.IsOpen, ownDialogTakesOver)) AutoHideNow();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && popupHost != null) popupHost.Dispose();
            if (disposing) grow.Dispose();
            base.Dispose(disposing);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Escape) Hide();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            int tab = MiniTabs.Hit(MiniTabs.Row(ClientSize, ui), e.Location);
            if (tab >= 0) { ShowTab(tab == 1); return; }
            if (btnSettings.Contains(e.Location)) { Hide(); Raise(SettingsRequested); return; }
            if (btnFull.Contains(e.Location))
            {
                if (FullDisabled)
                {
                    bool hadBanner = HasBanner;
                    transientNotice = "선택한 서버가 꺼져 있습니다 · 전환 ▾";
                    if (!hadBanner) UpdateWindowSize(false);
                    Invalidate();
                    ShowInstanceMenu(new Point(ui.S(8), header.Bottom - ui.S(2)));
                    return;
                }
                if (!options.Pinned) Hide();
                Raise(OpenFullRequested);
                return;
            }
            if (btnSwitch.Contains(e.Location))
            {
                ShowInstanceMenu(new Point(ui.S(8), header.Bottom - ui.S(2)));
                return;
            }
            if (HasBanner && bannerRect.Contains(e.Location))
            {
                if (chatTab && string.IsNullOrEmpty(transientNotice))
                {
                    if (chat.BandAction != ChatAction.None) OnChatAction(chat.BandAction);
                }
                else if (string.IsNullOrEmpty(transientNotice)
                    && roster != null
                    && string.IsNullOrEmpty(roster.MismatchNotice)
                    && !roster.HasAnyAlive
                    && !roster.SelectedIsPinnedOffline)
                {
                    Hide();
                    Raise(SettingsRequested);
                }
                else
                {
                    ShowInstanceMenu(new Point(ui.S(8), bannerRect.Bottom + ui.S(2)));
                }
                return;
            }
            if (btnPin.Contains(e.Location))
            {
                bool nextPinned = !options.Pinned;
                Point place = SavedPlace();
                int nextX = nextPinned ? place.X : options.MiniX;
                int nextY = nextPinned ? place.Y : options.MiniY;
                RaiseLayoutChanged(nextPinned, nextX, nextY);
                return;
            }
            if (header.Contains(e.Location)) { dragging = true; dragFrom = e.Location; }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (dragging) Location = new Point(Left + e.X - dragFrom.X, Top + e.Y - dragFrom.Y);
            int nextHover = 0;
            if (btnSwitch.Contains(e.Location)) nextHover = 1;
            else if (btnSettings.Contains(e.Location)) nextHover = 2;
            else if (btnPin.Contains(e.Location)) nextHover = 3;
            else if (btnFull.Contains(e.Location)) nextHover = 4;
            else if (HasBanner && bannerRect.Contains(e.Location)) nextHover = 5;
            else if (MiniTabs.Hit(MiniTabs.Row(ClientSize, ui), e.Location) >= 0) nextHover = 6 + MiniTabs.Hit(MiniTabs.Row(ClientSize, ui), e.Location);
            if (nextHover != hoverHit)
            {
                hoverHit = nextHover;
                Invalidate(header);
                Invalidate(MiniTabs.Row(ClientSize, ui));
                if (HasBanner) Invalidate(bannerRect);
            }
            Cursor = nextHover != 0 ? Cursors.Hand : Cursors.Default;
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hoverHit != 0)
            {
                hoverHit = 0;
                Invalidate(header);
                Invalidate(MiniTabs.Row(ClientSize, ui));
                if (HasBanner) Invalidate(bannerRect);
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (!dragging) return;
            dragging = false;
            AnchorHere();
            if (options.Pinned)
            {
                RaiseLayoutChanged(true, SavedPlace().X, SavedPlace().Y);
            }
        }

        bool FullDisabled
        {
            get
            {
                if (chatTab && chat.InstanceId.Length > 0) return !chat.IsAlive;
                return roster != null && roster.SelectedIsPinnedOffline;
            }
        }

        void ShowInstanceMenu(Point anchor)
        {
            int menuWidth = Math.Max(ui.S(200), ClientSize.Width - ui.S(16));
            popupHost.Show(anchor, menuWidth, roster, RaiseInstanceSelected, delegate
            {
                Hide();
                Raise(SettingsRequested);
            });
        }

        void Raise(EventHandler handler) { if (handler != null) handler(this, EventArgs.Empty); }

        void RaiseLayoutChanged(bool pinned, int x, int y)
        {
            var handler = LayoutChanged;
            if (handler != null) handler(pinned, x, y);
        }

        void RaiseInstanceSelected(string idOrAuto)
        {
            transientNotice = "";
            var handler = InstanceSelected;
            if (handler != null) handler(idOrAuto);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int pad = ui.S(8);

            using (var border = new Pen(Palette.Line)) g.DrawRectangle(border, 0, 0, Width - 1, Height - 1);

            // Header: Row 1 = state dot + headline + right utility icons; Row 2 = integrated instance selector pill + detail.
            bool bound = chatTab && chat.InstanceId.Length > 0;
            header = new Rectangle(1, 1, Width - 2, MiniTabs.HeaderHeight(ui));
            string state = (roster != null && roster.IsInitialScanPending)
                ? "unloaded"
                : (snap == null ? "idle" : snap.IconState);
            if (bound) state = chat.StateKey;
            int dot = ui.S(10);
            using (var b = new SolidBrush(Palette.ForState(state))) g.FillEllipse(b, ui.S(14), ui.S(14), dot, dot);

            int textLeft = ui.S(32), btn = ui.S(26);
            btnFull = new Rectangle(Width - ui.S(8) - btn, ui.S(6), btn, btn);
            btnPin = new Rectangle(btnFull.Left - btn - ui.S(2), ui.S(6), btn, btn);
            btnSettings = new Rectangle(btnPin.Left - btn - ui.S(2), ui.S(6), btn, btn);

            int headlineW = Math.Max(ui.S(40), btnSettings.Left - textLeft - ui.S(8));
            string headline;
            string pillText;
            string subDetail;
            if (bound)
            {
                headline = chat.Headline;
                pillText = chat.Title;
                subDetail = "";
            }
            else if (roster != null && roster.IsInitialScanPending)
            {
                headline = "서버 탐색 중…";
                pillText = "서버 탐색 중";
                subDetail = "47831·8080·8095";
            }
            else if (roster != null && !roster.HasAnyAlive && !roster.SelectedIsPinnedOffline)
            {
                headline = "실행 중인 기본 서버 없음";
                pillText = "서버 없음";
                subDetail = "설정에서 추가";
            }
            else
            {
                headline = snap == null ? "연결 중…" : snap.Headline;
                pillText = (roster != null && !string.IsNullOrEmpty(roster.SelectedTitle))
                    ? roster.SelectedTitle
                    : (!string.IsNullOrEmpty(baseUrl) ? baseUrl : "서버 선택");
                subDetail = (snap == null || snap.State == "error") ? "" : (snap.Detail ?? "");
            }

            TextRenderer.DrawText(g, headline, ui.Title, new Rectangle(textLeft, ui.S(8), headlineW, ui.S(20)), Palette.Ink,
                TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

            // Row 2: Integrated instance switcher pill (server name + crisp vector chevron) + optional detail text.
            Font pillFont = ui.Sub ?? SystemFonts.MenuFont;
            Size pillTextSz = TextRenderer.MeasureText(g, pillText, pillFont, Size.Empty, TextFormatFlags.NoPadding);
            int pillPadL = ui.S(7);
            int chevGap = ui.S(6);
            int chevW = ui.S(8);
            int pillPadR = ui.S(7);
            int maxPillW = string.IsNullOrEmpty(subDetail) ? (Width - textLeft - ui.S(8)) : ui.S(186);
            int pillW = Math.Max(ui.S(72), Math.Min(maxPillW, pillPadL + pillTextSz.Width + chevGap + chevW + pillPadR));
            btnSwitch = new Rectangle(textLeft - ui.S(2), ui.S(32), pillW, ui.S(22));

            using (var swPath = Rounded(btnSwitch, ui.S(5)))
            using (var swFill = new SolidBrush(hoverHit == 1 ? Palette.Surface2 : Palette.Surface))
            using (var swLine = new Pen(hoverHit == 1 ? Palette.Muted : Palette.Line))
            {
                g.FillPath(swFill, swPath);
                g.DrawPath(swLine, swPath);
            }
            int pillTextW = Math.Max(ui.S(20), btnSwitch.Width - pillPadL - chevGap - chevW - pillPadR);
            TextRenderer.DrawText(g, pillText, pillFont,
                new Rectangle(btnSwitch.Left + pillPadL, btnSwitch.Top + ui.S(3), pillTextW, btnSwitch.Height - ui.S(6)),
                hoverHit == 1 ? Palette.Ink : Palette.Ink,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
            DrawChevron(g, btnSwitch.Right - pillPadR - chevW, btnSwitch.Top + btnSwitch.Height / 2, chevW, hoverHit == 1 ? Palette.Ink : Palette.Muted);

            if (!string.IsNullOrEmpty(subDetail))
            {
                int subX = btnSwitch.Right + ui.S(8);
                int subW = Width - subX - ui.S(10);
                if (subW > ui.S(24))
                {
                    TextRenderer.DrawText(g, subDetail, pillFont,
                        new Rectangle(subX, btnSwitch.Top + ui.S(3), subW, btnSwitch.Height - ui.S(6)),
                        Palette.Muted, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
                }
            }

            DrawHeaderIcon(g, GlyphSettings, btnSettings, hoverHit == 2 ? Palette.Ink : Palette.Muted, hoverHit == 2);
            DrawHeaderIcon(g, options.Pinned ? GlyphPinned : GlyphPin, btnPin, options.Pinned ? Palette.Accent : (hoverHit == 3 ? Palette.Ink : Palette.Muted), hoverHit == 3);
            bool fullDisabled = FullDisabled;
            DrawHeaderIcon(g, GlyphFull, btnFull, fullDisabled ? Palette.Unloaded : (hoverHit == 4 ? Palette.Ink : Palette.Muted), hoverHit == 4 && !fullDisabled);

            // Optional 1-line banner (Pinned mismatch notice, Pinned+Offline hint, or empty recovery action).
            int top = ui.S(60);
            bannerRect = Rectangle.Empty;
            if (HasBanner)
            {
                bannerRect = new Rectangle(pad, top, Width - 2 * pad, ui.S(22));
                string bannerText;
                Color bannerColor;
                if (!string.IsNullOrEmpty(transientNotice))
                {
                    bannerText = transientNotice;
                    bannerColor = Palette.Warn;
                }
                else if (chatTab)
                {
                    bannerText = chat.Band;
                    bannerColor = Palette.Warn;
                }
                else if (roster != null && !string.IsNullOrEmpty(roster.MismatchNotice))
                {
                    bannerText = roster.MismatchNotice;
                    bannerColor = Palette.Info;
                }
                else
                {
                    bannerText = "설정에서 인스턴스 추가…";
                    bannerColor = Palette.Accent;
                }

                using (var bp = Rounded(bannerRect, ui.S(5)))
                using (var bf = new SolidBrush(Palette.Surface2))
                using (var bl = new Pen(Palette.Line))
                {
                    g.FillPath(bf, bp);
                    g.DrawPath(bl, bp);
                }
                TextRenderer.DrawText(g, bannerText, ui.Sub,
                    new Rectangle(bannerRect.Left + ui.S(8), bannerRect.Top + ui.S(3), bannerRect.Width - ui.S(16), bannerRect.Height - ui.S(4)),
                    bannerColor, TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                top += ui.S(26);
            }

            MiniTabs.Draw(g, MiniTabs.Row(ClientSize, ui), chatTab, hoverHit - 6, chat.NewAnswer && !chatTab, ui);
            if (chatTab) return;

            // Cards: one row of two, or two rows of two.
            int count = options.MiniCount == 2 ? 2 : 4;
            int cardW = (Width - 3 * pad) / 2, cardH = ui.S(84);
            for (int i = 0; i < count; i++)
            {
                var rect = new Rectangle(pad + (i % 2) * (cardW + pad), top + (i / 2) * (cardH + pad), cardW, cardH);
                var def = CardDefs.Find(options.MiniCards[i]);
                DrawCard(g, rect, def, snap == null || !snap.HasData ? null : def.Build(snap));
            }
        }

        void DrawHeaderIcon(Graphics g, string glyph, Rectangle r, Color c, bool hovered)
        {
            if (hovered)
            {
                using (var hp = Rounded(new Rectangle(r.Left + ui.S(1), r.Top + ui.S(1), r.Width - ui.S(2), r.Height - ui.S(2)), ui.S(5)))
                using (var hb = new SolidBrush(Palette.Surface2))
                    g.FillPath(hb, hp);
            }
            TextRenderer.DrawText(g, glyph, ui.Glyph, r, c, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        }

        void DrawChevron(Graphics g, int x, int midY, int width, Color c)
        {
            float halfW = width * 0.42f;
            float halfH = width * 0.24f;
            float cx = x + width * 0.5f;
            var pts = new[]
            {
                new PointF(cx - halfW, midY - halfH),
                new PointF(cx, midY + halfH),
                new PointF(cx + halfW, midY - halfH)
            };
            using (var pen = new Pen(c, Math.Max(1.3f, ui.S(1.3f))))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                pen.LineJoin = LineJoin.Round;
                g.DrawLines(pen, pts);
            }
        }

        void DrawCard(Graphics g, Rectangle r, CardDef def, CardView v)
        {
            using (var path = Rounded(r, ui.S(8)))
            {
                using (var fill = new SolidBrush(Palette.Surface)) g.FillPath(fill, path);
                using (var line = new Pen(Palette.Line)) g.DrawPath(line, path);
            }
            int x = r.Left + ui.S(10), w = r.Width - ui.S(20);
            var flags = TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;
            TextRenderer.DrawText(g, def.Label, ui.Label, new Rectangle(x, r.Top + ui.S(7), w, ui.S(16)), Palette.Muted, flags);

            string value = v == null || v.Value == null ? "–" : v.Value;
            var valueRect = new Rectangle(x, r.Top + ui.S(22), w, ui.S(28));
            TextRenderer.DrawText(g, value, ui.Value, valueRect, Palette.Ink, flags);
            if (v != null && v.Value != null && !string.IsNullOrEmpty(v.Unit))
            {
                int vw = TextRenderer.MeasureText(g, value, ui.Value, Size.Empty, TextFormatFlags.NoPadding).Width;
                TextRenderer.DrawText(g, v.Unit, ui.Unit, new Rectangle(x + vw + ui.S(3), r.Top + ui.S(32), w - vw, ui.S(18)), Palette.Muted, flags);
            }
            if (v != null && !string.IsNullOrEmpty(v.Sub))
                TextRenderer.DrawText(g, v.Sub, ui.Sub, new Rectangle(x, r.Top + ui.S(51), w, ui.S(14)), Palette.Muted, flags);

            var bottom = new Rectangle(x, r.Bottom - ui.S(15), w, ui.S(10));
            if (v == null) return;
            if (v.Bar != null) DrawBar(g, bottom, v.Bar.Value, def.Tone);
            else if (v.Spark != null && v.Spark.Count > 1) DrawSpark(g, bottom, v.Spark, v.SparkMax, def.Tone);
        }

        void DrawBar(Graphics g, Rectangle r, double frac, Color tone)
        {
            var track = new Rectangle(r.Left, r.Bottom - ui.S(5), r.Width, ui.S(5));
            using (var b = new SolidBrush(Palette.Surface2)) g.FillRectangle(b, track);
            int w = (int)(track.Width * Math.Max(0, Math.Min(1, frac)));
            if (w > 0) using (var b = new SolidBrush(tone)) g.FillRectangle(b, track.Left, track.Top, w, track.Height);
        }

        void DrawSpark(Graphics g, Rectangle r, List<double> values, double max, Color tone)
        {
            double top = Math.Max(1, max);
            foreach (var x in values) if (x > top) top = x;
            var pts = new PointF[values.Count];
            for (int i = 0; i < values.Count; i++)
                pts[i] = new PointF(r.Left + (float)i / (values.Count - 1) * r.Width, r.Bottom - (float)(values[i] / top) * r.Height);
            using (var area = new GraphicsPath())
            {
                area.AddLines(pts);
                area.AddLine(pts[pts.Length - 1], new PointF(r.Right, r.Bottom));
                area.AddLine(new PointF(r.Right, r.Bottom), new PointF(r.Left, r.Bottom));
                area.CloseFigure();
                using (var b = new SolidBrush(Color.FromArgb(40, tone))) g.FillPath(b, area);
            }
            using (var pen = new Pen(tone, Math.Max(1f, ui.S(1.5f)))) { pen.LineJoin = LineJoin.Round; g.DrawLines(pen, pts); }
        }

        static GraphicsPath Rounded(Rectangle r, int radius) { return MiniTabs.Rounded(r, radius); }
    }
}
