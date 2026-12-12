using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using StrataTray.UI;

namespace StrataTray.Tests
{
    static class TrayIconTests
    {
        public static void RunAll(Action<string, Action> run)
        {
            run("TrayIcon_CirclesAreRoundAndShareOneCentre", TestRound);
            run("TrayIcon_CountsRunningServersOnly_UpToTwo", TestCount);
            run("TrayIcon_SmallCirclesTellHowManyWork", TestPicture);
            run("TrayIcon_WindowsDrawsTheColoursAsPainted", TestAsDrawnByWindows);
        }

        static void Assert(bool ok, string message) { if (!ok) throw new Exception(message); }

        static void TestRound()
        {
            for (int size = 16; size <= 64; size++)
                for (int others = 0; others <= 2; others++)
                {
                    string where = size + "px, " + others + " others";
                    var at = TrayIconPainter.Layout(size, others);
                    Assert(at.Count == others + 1, where + ": one circle each");
                    for (int i = 0; i < at.Count; i++)
                    {
                        Assert(at[i].Width == at[i].Height, where + ": a circle, not an oval");
                        Assert(new Rectangle(0, 0, size, size).Contains(at[i]), where + ": inside the icon");
                        for (int j = 0; j < i; j++) Assert(!at[i].IntersectsWith(at[j]), where + ": apart");
                    }
                    if (others > 0)
                    {
                        Assert(at[1].Top - at[0].Bottom >= 1, where + ": a clear pixel below the big circle");
                        Assert(at[1].Left + at[others].Right == at[0].Left + at[0].Right, where + ": one centre line");
                        Assert(at[0].Width >= at[1].Width * 2, where + ": the selected server leads");
                    }
                    using (var bmp = TrayIconPainter.Draw(new TrayIconSpec("idle", others, others), Color.White, size))
                        foreach (var r in at)
                            for (int y = 0; y < r.Height; y++)
                                for (int x = 0; x < r.Width; x++)
                                {
                                    int v = bmp.GetPixel(r.X + x, r.Y + y).A, n = r.Width - 1;
                                    Assert(v == bmp.GetPixel(r.X + n - x, r.Y + y).A && v == bmp.GetPixel(r.X + x, r.Y + n - y).A
                                        && v == bmp.GetPixel(r.X + y, r.Y + x).A, where + ": lopsided circle");
                                }
                }
        }

        static InstanceRosterView View(params string[] items)
        {
            var view = new InstanceRosterView();
            foreach (var s in items)
                view.Items.Add(new InstanceMenuItemView { IsSelected = s[0] == '*', IsAlive = !s.EndsWith("off"), StateKey = s.TrimStart('*') });
            return view;
        }

        static void Expect(InstanceRosterView view, int others, int busy, string why)
        {
            var spec = TrayIconSpec.From("idle", view);
            Assert(spec.Others == others && spec.Busy == busy, why + ": " + spec.Others + "/" + spec.Busy);
        }

        static void TestCount()
        {
            Expect(null, 0, 0, "nothing known");
            Expect(View("*generating"), 0, 0, "the selected one is not another");
            Expect(View("*idle", "idle"), 1, 0, "one at rest");
            Expect(View("*idle", "reading"), 1, 1, "reading works");
            Expect(View("*idle", "queued", "idle"), 2, 1, "one of two");
            Expect(View("*idle", "idle", "queued"), 2, 1, "order does not matter");
            Expect(View("*idle", "unloaded", "error"), 2, 0, "running, not working");
            Expect(View("*idle", "idle", "idle", "idle", "generating"), 2, 1, "two at most");
            Expect(View("*idle", "generating", "generating", "generating"), 2, 2, "two at most, all at work");
            Expect(View("*idle", "off", "generating"), 1, 1, "a server that is off is not drawn");
            Expect(View("*off", "idle"), 1, 0, "pinned and off: the others still show");
            var scanning = View("*idle", "idle");
            scanning.IsInitialScanPending = true;
            Expect(scanning, 0, 0, "still looking");
            Assert(!TrayIconSpec.From("idle", View("*idle")).Equals(TrayIconSpec.From("idle", View("*idle", "idle"))), "the icon is redrawn when a server comes up");
            Assert(new TrayIconSpec("idle", 3, 0).Equals(new TrayIconSpec("idle", 2, 0)), "and not when the picture stays the same");
        }

        static int Alpha(int others, int busy, int circle)
        {
            using (var bmp = TrayIconPainter.Draw(new TrayIconSpec("idle", others, busy), Color.FromArgb(255, 10, 200, 30), 16))
            {
                var r = TrayIconPainter.Layout(16, others)[circle];
                var c = bmp.GetPixel(r.X + r.Width / 2, r.Y + r.Height / 2);
                Assert(c.R == 10 && c.G == 200 && c.B == 30, "every circle has the selected server's colour");
                return c.A;
            }
        }

        static void TestPicture()
        {
            Assert(Alpha(0, 0, 0) == 255 && Alpha(2, 0, 0) == 255, "the selected server is always solid");
            int dim = Alpha(1, 0, 1), lit = Alpha(1, 1, 1);
            Assert(dim > 0 && dim < lit && lit < 255, "at rest fainter than at work, both below the selected one");
            Assert(Alpha(2, 1, 1) == lit && Alpha(2, 1, 2) == dim, "one of two");
            Assert(Alpha(2, 2, 1) == lit && Alpha(2, 2, 2) == lit, "both");
        }

        [StructLayout(LayoutKind.Sequential)]
        struct BitmapInfo { public int Size, Width, Height; public short Planes, Bits; public int Compression, ImageSize, XPels, YPels, Used, Important, Quad; }
        [DllImport("user32.dll")] static extern bool DrawIconEx(IntPtr dc, int x, int y, IntPtr icon, int w, int h, int step, IntPtr brush, int flags);
        [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr o);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr o);
        [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfo info, int usage, out IntPtr bits, IntPtr section, int offset);

        static void TestAsDrawnByWindows()
        {
            foreach (int n in new[] { 16, 20, 24, 32 })
                foreach (var bg in new[] { Color.FromArgb(28, 31, 34), Color.FromArgb(238, 241, 245) })
                    using (var raw = TrayIconPainter.Draw(new TrayIconSpec("reading", 2, 1), Color.FromArgb(58, 169, 255), n))
                    using (var icon = TrayIconPainter.ToIcon(raw))
                    {
                        var info = new BitmapInfo { Size = 40, Width = n, Height = -n, Planes = 1, Bits = 32 };
                        IntPtr bits, dc = CreateCompatibleDC(IntPtr.Zero), dib = CreateDIBSection(dc, ref info, 0, out bits, IntPtr.Zero, 0);
                        IntPtr before = SelectObject(dc, dib);
                        try
                        {
                            for (int i = 0; i < n * n; i++) Marshal.WriteInt32(bits, i * 4, bg.ToArgb() & 0xffffff);
                            Assert(DrawIconEx(dc, 0, 0, icon.Handle, n, n, 0, IntPtr.Zero, 3), "draw");
                            for (int i = 0; i < n * n; i++)
                            {
                                Color want = raw.GetPixel(i % n, i / n), got = Color.FromArgb(Marshal.ReadInt32(bits, i * 4));
                                Assert(Near(want.R, want.A, bg.R, got.R) && Near(want.G, want.A, bg.G, got.G) && Near(want.B, want.A, bg.B, got.B),
                                    n + "px on " + bg.R + ": pixel " + i + " drawn as " + got);
                            }
                        }
                        finally { SelectObject(dc, before); DeleteObject(dib); DeleteDC(dc); }
                    }
        }

        static bool Near(int colour, int alpha, int under, int got)
        {
            return Math.Abs((colour * alpha + under * (255 - alpha)) / 255 - got) <= 2;
        }
    }
}
