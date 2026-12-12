using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace StrataTray.UI
{
    // Sizes and fonts for one DPI. The process is per-monitor DPI aware, so each window draws with the one for the monitor
    // it is on, and a window that moves to another monitor or sees the scale change switches to another one.
    // Fonts are made in pixels: a font in points follows the DPI the process started with, not the monitor's.
    sealed class UiScale
    {
        public readonly int Dpi;
        public readonly float Scale;
        public readonly Font Label, MenuTitle, Value, Unit, Sub, Title, Glyph, Body;

        internal UiScale(int dpi)
        {
            Dpi = dpi;
            Scale = dpi / 96f;
            Label = Make("Segoe UI", 8.5f);
            MenuTitle = Make("Segoe UI Semibold", 8.5f);
            Value = Make("Segoe UI Semibold", 15f);
            Unit = Make("Segoe UI", 9f);
            Sub = Make("Segoe UI", 7.5f);
            Title = Make("Segoe UI Semibold", 10f);
            Glyph = Make("Segoe MDL2 Assets", 10f);
            Body = Make("Segoe UI", 9f);
        }

        Font Make(string family, float points) { return new Font(family, points * Dpi / 72f, GraphicsUnit.Pixel); }

        public int S(float px) { return (int)Math.Round(px * Scale); }

        // The same font at another DPI: one of these, or a copy scaled by the ratio.
        public Font FontAt(Font f, UiScale to)
        {
            if (f == null || to == this) return f;
            if (f == Label) return to.Label;
            if (f == MenuTitle) return to.MenuTitle;
            if (f == Value) return to.Value;
            if (f == Unit) return to.Unit;
            if (f == Sub) return to.Sub;
            if (f == Title) return to.Title;
            if (f == Glyph) return to.Glyph;
            if (f == Body) return to.Body;
            float px = f.Unit == GraphicsUnit.Pixel ? f.Size * to.Scale / Scale : f.SizeInPoints * to.Dpi / 72f;
            return new Font(f.FontFamily, px, f.Style, GraphicsUnit.Pixel);
        }
    }

    static class Ui
    {
        [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr value);
        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr hwnd);
        [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(PointStruct pt, uint flags);
        [DllImport("shcore.dll")] static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint x, out uint y);
        [DllImport("user32.dll")] static extern int GetSystemMetricsForDpi(int index, uint dpi);
        [StructLayout(LayoutKind.Sequential)] struct PointStruct { public int X, Y; }

        static readonly IntPtr PerMonitorAwareV2 = new IntPtr(-4);
        const uint MonitorDefaultToNearest = 2;
        static readonly Dictionary<int, UiScale> cache = new Dictionary<int, UiScale>();
        static int systemDpi;

        public static bool PerMonitor { get; private set; }

        // Before the first window. Where per-monitor V2 is missing (before Windows 10 1703) the old way stays:
        // one DPI for the whole process, stretched by Windows on other monitors.
        public static void UseMonitorDpi()
        {
            try { PerMonitor = SetProcessDpiAwarenessContext(PerMonitorAwareV2); }
            catch (EntryPointNotFoundException) { PerMonitor = false; }
            if (!PerMonitor)
            {
                try { SetProcessDPIAware(); } catch { }
            }
        }

        public static UiScale At(int dpi)
        {
            if (dpi < 48 || dpi > 960) dpi = 96;
            UiScale s;
            if (!cache.TryGetValue(dpi, out s))
            {
                s = new UiScale(dpi);
                cache[dpi] = s;
            }
            return s;
        }

        // The monitor at a point on the screen, for a window that is about to be placed there.
        public static UiScale AtPoint(Point p)
        {
            if (PerMonitor)
            {
                try
                {
                    uint x, y;
                    IntPtr monitor = MonitorFromPoint(new PointStruct { X = p.X, Y = p.Y }, MonitorDefaultToNearest);
                    if (monitor != IntPtr.Zero && GetDpiForMonitor(monitor, 0, out x, out y) == 0) return At((int)x);
                }
                catch (DllNotFoundException) { }
                catch (EntryPointNotFoundException) { }
            }
            return At(SystemDpi());
        }

        // The monitor the control's window is on, or the pointer's while it has no window yet.
        public static UiScale Of(Control c)
        {
            if (PerMonitor && c != null && c.IsHandleCreated)
            {
                try
                {
                    uint dpi = GetDpiForWindow(c.Handle);
                    if (dpi != 0) return At((int)dpi);
                }
                catch (EntryPointNotFoundException) { }
            }
            return PerMonitor ? AtPoint(Cursor.Position) : At(SystemDpi());
        }

        // A system metric (SM_*) at a DPI. GetSystemMetrics gives it at the DPI the process started with.
        public static int Metric(int index, UiScale at, int fallback)
        {
            if (PerMonitor)
            {
                try { return GetSystemMetricsForDpi(index, (uint)at.Dpi); }
                catch (EntryPointNotFoundException) { }
            }
            return fallback;
        }

        static int SystemDpi()
        {
            if (systemDpi == 0)
            {
                try { using (var g = Graphics.FromHwnd(IntPtr.Zero)) systemDpi = (int)Math.Round(g.DpiX); }
                catch { systemDpi = 96; }
            }
            return systemDpi;
        }
    }

    // A window that follows the DPI of its monitor. Laid out once with Ui at the pointer (where CenterScreen puts it);
    // when the window turns out to be on, or moves to, a monitor with another DPI, RescaleContent adjusts it.
    class ScaledForm : Form
    {
        const int WmDpiChanged = 0x02E0;

        protected UiScale ui;

        protected ScaledForm()
        {
            AutoScaleMode = AutoScaleMode.None;   // sizes are scaled by hand with ui.S
            ui = Ui.Of(null);
        }

        // Checked again after loading: CenterScreen may move the window to another monitor only then.
        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Switch(Ui.Of(this), null);
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            Switch(Ui.Of(this), null);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WmDpiChanged)
            {
                int dpi = m.WParam.ToInt32() & 0xFFFF;
                var r = (Rect)Marshal.PtrToStructure(m.LParam, typeof(Rect));
                Switch(Ui.At(dpi), Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom));
                m.Result = IntPtr.Zero;
                return;
            }
            base.WndProc(ref m);
        }

        void Switch(UiScale to, Rectangle? suggested)
        {
            if (to == ui) return;
            var from = ui;
            ui = to;
            RescaleContent(from, to, suggested);
        }

        // By default every control is scaled by the ratio and its font swapped; the window keeps its place
        // (Windows' suggestion when it moved, its centre otherwise).
        protected virtual void RescaleContent(UiScale from, UiScale to, Rectangle? suggested)
        {
            float r = to.Scale / from.Scale;
            var client = ClientSize;
            var centre = new Point(Left + Width / 2, Top + Height / 2);
            SuspendLayout();
            Font = from.FontAt(Font, to);
            foreach (Control c in Controls)
            {
                c.Scale(new SizeF(r, r));
                SwapFonts(c, from, to, r);
            }
            ClientSize = new Size((int)Math.Round(client.Width * r), (int)Math.Round(client.Height * r));
            if (suggested.HasValue) Location = suggested.Value.Location;
            else Location = new Point(centre.X - Width / 2, centre.Y - Height / 2);
            ResumeLayout();
            Invalidate(true);
        }

        static void SwapFonts(Control c, UiScale from, UiScale to, float r)
        {
            var parentFont = c.Parent != null ? c.Parent.Font : null;
            if (c.Font != parentFont) c.Font = from.FontAt(c.Font, to);
            var list = c as ListBox;
            if (list != null && list.DrawMode == DrawMode.OwnerDrawFixed) list.ItemHeight = Math.Max(1, (int)Math.Round(list.ItemHeight * r));
            var combo = c as ComboBox;
            if (combo != null && combo.DrawMode == DrawMode.OwnerDrawFixed) combo.ItemHeight = Math.Max(1, (int)Math.Round(combo.ItemHeight * r));
            foreach (Control child in c.Controls) SwapFonts(child, from, to, r);
        }

        [StructLayout(LayoutKind.Sequential)] struct Rect { public int Left, Top, Right, Bottom; }
    }
}
