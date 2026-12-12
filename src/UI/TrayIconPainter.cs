using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;

namespace StrataTray.UI
{
    // What the tray icon shows: the selected server as one circle, the other running servers as at most two small
    // circles below it. The small ones count servers (how many run, how many work); they do not stand for a server each.
    struct TrayIconSpec : IEquatable<TrayIconSpec>
    {
        public const int MaxOthers = 2;

        public readonly string State;
        public readonly int Others, Busy;

        public TrayIconSpec(string state, int others, int busy)
        {
            State = state ?? "idle";
            Others = Math.Max(0, Math.Min(MaxOthers, others));
            Busy = Math.Max(0, Math.Min(Others, busy));
        }

        public static TrayIconSpec From(string state, InstanceRosterView view)
        {
            int others = 0, busy = 0;
            if (view != null && !view.IsInitialScanPending && view.Items != null)
                foreach (var item in view.Items)
                {
                    if (item.IsSelected || !item.IsAlive) continue;
                    others++;
                    if (item.StateKey == "reading" || item.StateKey == "generating" || item.StateKey == "queued") busy++;
                }
            return new TrayIconSpec(state, others, busy);
        }

        public bool Equals(TrayIconSpec o) { return State == o.State && Others == o.Others && Busy == o.Busy; }
        public override bool Equals(object o) { return o is TrayIconSpec && Equals((TrayIconSpec)o); }
        public override int GetHashCode() { return (State ?? "").GetHashCode() * 31 + Others * 3 + Busy; }
    }

    // GDI+ draws a circle of this size lopsided, so each pixel's coverage is computed here instead.
    static class TrayIconPainter
    {
        const int Lit = 245, Dim = 110, Samples = 16;

        // Every circle starts on a whole pixel and all widths share one parity, so all of them have the same centre line.
        public static List<Rectangle> Layout(int size, int others)
        {
            var at = new List<Rectangle>();
            if (others <= 0)
            {
                int one = SameParity(size * 12 / 16, size);
                at.Add(new Rectangle((size - one) / 2, (size - one) / 2, one, one));
                return at;
            }
            int small = Math.Max(2, (int)Math.Round(size * 3 / 16.0));
            int gap = small % 2 == 1 ? 1 : 2;
            int big = SameParity(size - small - 1, small);
            at.Add(new Rectangle((size - big) / 2, 0, big, big));
            int left = (size - (others * small + (others - 1) * gap)) / 2;
            for (int i = 0; i < others; i++) at.Add(new Rectangle(left + i * (small + gap), size - small, small, small));
            return at;
        }

        public static Bitmap Draw(TrayIconSpec spec, Color color, int size)
        {
            var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            var at = Layout(size, spec.Others);
            for (int i = 0; i < at.Count; i++)
                Circle(bmp, i == 0 ? color : Color.FromArgb(i <= spec.Busy ? Lit : Dim, color), at[i]);
            return bmp;
        }

        // Bitmap.GetHicon multiplies the colour by alpha and Windows does it again, which darkens every soft edge.
        // An .ico written by hand keeps the colour as it is. The Icon owns its handle.
        public static Icon ToIcon(Bitmap bmp)
        {
            int n = bmp.Width, mask = (n + 31) / 32 * 4 * n;
            using (var m = new MemoryStream())
            using (var w = new BinaryWriter(m))
            {
                w.Write((short)0); w.Write((short)1); w.Write((short)1);              // ICONDIR: one icon
                w.Write((byte)n); w.Write((byte)n); w.Write((short)0);
                w.Write((short)1); w.Write((short)32); w.Write(40 + n * n * 4 + mask); w.Write(22);
                w.Write(40); w.Write(n); w.Write(n * 2); w.Write((short)1); w.Write((short)32);   // BITMAPINFOHEADER
                for (int i = 0; i < 6; i++) w.Write(0);
                for (int y = n - 1; y >= 0; y--)
                    for (int x = 0; x < n; x++) w.Write(bmp.GetPixel(x, y).ToArgb());
                w.Write(new byte[mask]);
                w.Flush();
                m.Position = 0;
                return new Icon(m, n, n);
            }
        }

        static int SameParity(int width, int like) { return (width - like) % 2 == 0 ? width : width - 1; }

        static void Circle(Bitmap bmp, Color c, Rectangle at)
        {
            double r = at.Width / 2.0;
            for (int y = 0; y < at.Height; y++)
                for (int x = 0; x < at.Width; x++)
                {
                    int hit = 0;
                    for (int j = 0; j < Samples; j++)
                        for (int i = 0; i < Samples; i++)
                        {
                            double dx = x + (i + 0.5) / Samples - r, dy = y + (j + 0.5) / Samples - r;
                            if (dx * dx + dy * dy <= r * r) hit++;
                        }
                    if (hit > 0) bmp.SetPixel(at.X + x, at.Y + y, Color.FromArgb(c.A * hit / (Samples * Samples), c));
                }
        }
    }
}
