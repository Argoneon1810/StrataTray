using System;
using System.Collections.Generic;
using System.Drawing;
using StrataTray.Domain;
using StrataTray.Shared;

namespace StrataTray.UI
{
    class CardView
    {
        public string Value, Unit, Sub;
        public List<double> Spark;
        public double SparkMax;
        public double? Bar;      // 0..1, drawn instead of a sparkline
    }

    class CardDef
    {
        public string Key, Label;
        readonly Func<Color> toneGetter;
        public Color Tone { get { return toneGetter(); } }
        public Func<Snapshot, CardView> Build;
        public CardDef(string key, string label, Func<Color> tone, Func<Snapshot, CardView> build) { Key = key; Label = label; toneGetter = tone; Build = build; }
    }

    // Each card computes its value the way the Monitor page does (renderMonitor() in the old web app,
    // the monitor dashboard in the Strata app). The keys are saved in settings, so they never change.
    static class CardDefs
    {
        static Color AccentTone() { return Palette.Accent; }
        static Color WarnTone() { return Palette.Warn; }
        static Color InfoTone() { return Palette.Info; }

        public static readonly List<CardDef> All = new List<CardDef>
        {
            new CardDef("speed", "Speed", AccentTone, delegate(Snapshot m) {
                bool gen = m.State == "generating";
                double? v = gen ? m.DecodeNow : m.Last != null ? m.Last.DecodeTps : null;
                return new CardView { Value = Num(v, 1), Unit = "t/s",
                    Sub = gen ? "Decode now" : m.Last != null ? "Decode last request" : "Decode",
                    Spark = m.Series("decode") };
            }),
            new CardDef("prefill", "Prefill", AccentTone, delegate(Snapshot m) {
                double? v = m.Busy ? m.PrefillNow : m.Last != null ? m.Last.PrefillTps : null;
                string sub = m.State == "reading" ? "Prefill now" : m.State == "generating" ? "Prefill this request"
                           : m.Last != null ? "Prefill last request" : "Prefill";
                return new CardView { Value = Num(v, 0), Unit = "t/s", Sub = sub, Spark = m.Series("prefill") };
            }),
            new CardDef("gpu", "GPU load", AccentTone, delegate(Snapshot m) {
                return new CardView { Value = Num(m.GpuUtil, 0), Unit = "%", Sub = m.GpuName,
                    Spark = m.Series("gpu"), SparkMax = 100 };
            }),
            new CardDef("vram", "VRAM", AccentTone, delegate(Snapshot m) {
                double? total = m.VramTotalGb, slots = m.ExpertSlots;
                return new CardView { Value = Num(m.VramUsedGb, 1), Unit = total != null ? "/ " + Fmt.N(total, 0) + " GB" : "GB",
                    Sub = slots != null && slots > 0 ? Fmt.N(slots, 0) + " experts cached" : "",
                    Spark = m.Series("vram"), SparkMax = total ?? 0 };
            }),
            new CardDef("temp", "GPU temp", WarnTone, delegate(Snapshot m) {
                return new CardView { Value = Num(m.GpuTemp, 0), Unit = "°C", Sub = "",
                    Spark = m.Series("temp"), SparkMax = 90 };
            }),
            new CardDef("power", "Power", AccentTone, delegate(Snapshot m) {
                double? limit = m.PowerLimitW;
                return new CardView { Value = Num(m.PowerW, 0), Unit = "W", Sub = limit != null ? "of " + Fmt.N(limit, 0) + " W limit" : "",
                    Spark = m.Series("power"), SparkMax = limit ?? 0 };
            }),
            new CardDef("pcie", "PCIe", InfoTone, delegate(Snapshot m) {
                double? genNow = m.PcieGen, gen = m.PcieGenMax ?? genNow, width = m.PcieWidth, rx = m.PcieRxMb;
                string sub = rx == null ? "" : "to GPU " + Fmt.N(rx, rx < 10 ? 1 : 0) + " MB/s";
                if (rx != null && genNow != null && gen != null && genNow < gen) sub += " · idle Gen" + Fmt.N(genNow, 0);
                return new CardView { Value = gen == null ? null : "Gen" + Fmt.N(gen, 0), Unit = width != null ? "x" + Fmt.N(width, 0) : "", Sub = sub,
                    Spark = m.Series("pcie") };
            }),
            new CardDef("cpu", "CPU", AccentTone, delegate(Snapshot m) {
                string sub = m.Threads == null ? "" : (m.Cores != null ? Fmt.N(m.Cores, 0) + " cores · " : "") + Fmt.N(m.Threads, 0) + " threads";
                return new CardView { Value = Num(m.Cpu, 0), Unit = "%", Sub = sub,
                    Spark = m.Series("cpu"), SparkMax = 100 };
            }),
            new CardDef("disk", "Disk read", InfoTone, delegate(Snapshot m) {
                double? r = m.DiskReadMb, w = m.DiskWriteMb;
                var c = new CardView { Spark = m.Series("disk"), Sub = w == null ? "" : "write " + Fmt.N(w, 1) + " MB/s" };
                if (r != null)
                {
                    bool big = r >= 1000;
                    c.Value = big ? Fmt.N(r / 1024, 2) : Fmt.N(r, r < 10 ? 1 : 0);
                    c.Unit = big ? "GB/s" : "MB/s";
                }
                return c;
            }),
            new CardDef("ram", "System RAM", AccentTone, delegate(Snapshot m) {
                double? used = m.RamUsedGb, total = m.RamTotalGb;
                double? frac = used != null && total != null && total > 0 ? used / total : null;
                return new CardView { Value = Num(used, 1), Unit = total != null ? "/ " + Fmt.N(total, 0) + " GB" : "GB",
                    Sub = frac == null ? "" : Fmt.N(frac * 100, 0) + "% used", Bar = frac };
            }),
            new CardDef("context", "Context fill", AccentTone, delegate(Snapshot m) {
                double ctx = m.ContextMax ?? 0;
                double used = m.ContextUsed ?? ContextFromRequests(m);
                double frac = ctx > 0 ? Math.Min(1, used / ctx) : 0;
                return new CardView { Value = ctx > 0 ? Fmt.N(frac * 100, 0) : null, Unit = "%",
                    Sub = ctx > 0 ? Fmt.K(used) + " / " + Fmt.Ctx(ctx) : "", Bar = frac };
            }),
        };

        public static CardDef Find(string key)
        {
            foreach (var c in All) if (c.Key == key) return c;
            return All[0];
        }

        static string Num(double? v, int decimals) { return v == null ? null : Fmt.N(v, decimals); }

        // the engine's /metrics has no context total of its own: the request in flight, else the last one
        static double ContextFromRequests(Snapshot m)
        {
            if (m.Busy) return (m.PromptTokensNow ?? 0) + (m.GeneratedNow ?? 0);
            if (m.Last != null) return (m.Last.PromptTokens ?? 0) + (m.Last.OutputTokens ?? 0);
            return 0;
        }
    }
}

