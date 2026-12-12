using System;
using System.Collections;
using System.Collections.Generic;
using StrataTray.Domain;
using StrataTray.Shared;

namespace StrataTray.Infra
{
    // A CLI server's GET /v1/telemetry (schema v1), built by serve/server.py from the same engine metrics,
    // status and GPU sampler that the terminal's own strata monitor reads. Unlike /metrics it reports each
    // card in devices[] (mem bytes, temp C) plus ram{} and hardware_static{}, has no history array of its
    // own (the terminal keeps its last 32 polls instead), and names requests recent[] with rates for live speeds.
    static class TelemetryParser
    {
        static double? Gb(double? bytes) { return bytes == null ? null : bytes / Fmt.GiB; }

        public static Snapshot FromTelemetry(object root)
        {
            var s = new Snapshot();
            object model = J.Get(root, "model"), inst = J.Get(root, "work");

            string instanceState = J.Str(inst, "state");
            s.Queued = (int)(J.Num(inst, "queued") ?? 0);
            double? active = J.Num(inst, "active");
            if (instanceState == "draining") s.State = "unloaded";   // the server is closing down
            else if ((active ?? 0) > 0 || s.Queued > 0) s.State = "generating";
            else s.State = (J.Get(model, "loaded") as bool?) == true ? "idle" : "unloaded";

            s.Model = J.Str(model, "id");
            s.ContextMax = J.Num(model, "context");

            // The engine's own rates carry the live speeds; without them a token counter is still worth showing.
            object rates = J.Get(root, "rates");
            if (rates != null)
            {
                s.DecodeNow = J.Num(rates, "answer_tok_s");
                s.PrefillNow = J.Num(rates, "prefill_tok_s");
            }

            // Slot progress: the newest row that still holds work. States are idle | reading | decoding.
            foreach (var slot in Reversed(J.List(J.Get(inst, "slots"))))
            {
                string st = J.Str(slot, "state");
                var read = J.Num(slot, "prompt_read"); var held = J.Num(slot, "held_tokens"); var gen = J.Num(slot, "generated");
                if (st == "reading" || ((read ?? 0) > 0 && (held ?? 0) > (read ?? 0)))
                    { s.State = "reading"; s.PromptRead = read; s.PromptTotal = held; break; }
                if (st == "decoding" || (gen ?? 0) > 0)
                    { s.State = "generating"; s.GeneratedNow = gen; s.DecodeNow = J.Num(slot, "tok_s") ?? s.DecodeNow; break; }
            }

            // Host sensors: devices[] is the per-card sampler row set (mem in bytes), hardware_static the
            // fields that sampler cannot measure (cores, threads, GPU name, PCIe).
            foreach (var dev in Reversed(J.List(J.Get(root, "devices"))))
            {
                if (s.VramUsedGb == null) s.VramUsedGb = Gb(J.Num(dev, "mem_used"));
                if (s.VramTotalGb == null) s.VramTotalGb = Gb(J.Num(dev, "mem_total"));
                if (s.GpuUtil == null) s.GpuUtil = J.Num(dev, "util");
                if (s.GpuTemp == null) s.GpuTemp = J.Num(dev, "temp");
                if (s.PowerW == null) s.PowerW = J.Num(dev, "power");
            }

            object ram = J.Get(root, "ram");
            if (ram != null)
            {
                s.RamUsedGb = Gb(J.Num(ram, "used"));
                s.RamTotalGb = Gb(J.Num(ram, "total"));
            }

            object stat = J.Get(root, "hardware_static");
            if (stat != null)
            {
                if (s.GpuName == null) s.GpuName = J.Str(stat, "gpu_name");
                if (s.Cores == null) s.Cores = J.Num(stat, "cores");
                if (s.Threads == null) s.Threads = J.Num(stat, "threads");
                if (s.RamTotalGb == null) s.RamTotalGb = Gb(J.Num(stat, "ram_total"));
                if (s.RamUsedGb == null) s.RamUsedGb = Gb(J.Num(stat, "ram_used"));
            }

            var lastRequest = J.First(J.Get(root, "recent"));   // the ring's head is the newest request
            if (lastRequest != null)
            {
                double promptMs = J.Num(lastRequest, "prompt_ms") ?? 0;
                var prompt = J.Num(lastRequest, "prompt_tokens");
                double decodeMs = J.Num(lastRequest, "decode_ms") ?? 0;
                s.Last = new LastRequest
                {
                    DecodeTps = decodeMs > 0 ? (J.Num(lastRequest, "output_tokens") ?? 0) / (decodeMs / 1000) : (double?)null,
                    PromptTokens = prompt,
                    OutputTokens = J.Num(lastRequest, "output_tokens"),
                    PrefillTps = promptMs > 0 ? Math.Max(0, (prompt ?? 0) - (J.Num(lastRequest, "reused") ?? 0)) / (promptMs / 1000) : (double?)null,
                };
            }

            return s;
        }

        static IEnumerable<object> Reversed(IList list)
        {
            for (int i = list.Count - 1; i >= 0; i--)
            {
                var o = list[i];
                if (o != null) yield return o;
            }
        }
    }

    // Per-instance 32-sample history buffer for CLI servers (replaces global static localHistory).
    class TelemetryHistory
    {
        const int MaxLocalHistory = 32;   // the window the terminal's own monitor keeps
        static readonly string[] HistoryKeys = { "decode", "prefill", "gpu", "vram", "temp", "power", "cpu" };

        DateTime lastPollAt = DateTime.MinValue;
        string lastModel;
        readonly Dictionary<string, List<double>> history = new Dictionary<string, List<double>>();

        public void Append(Snapshot s)
        {
            Append(s, DateTime.Now);
        }

        public void Append(Snapshot s, DateTime now)
        {
            bool fresh = (now - lastPollAt).TotalSeconds >= 0.5 || s.Model != lastModel;
            lastPollAt = now;
            lastModel = s.Model;
            if (!fresh) return;
            foreach (var k in HistoryKeys)
            {
                List<double> list;
                if (!history.TryGetValue(k, out list)) { list = new List<double>(); history[k] = list; }
                list.Add(HistoryValue(s, k));
                while (list.Count > MaxLocalHistory) list.RemoveAt(0);
                s.History[k] = new List<double>(list);
            }
        }

        static double HistoryValue(Snapshot s, string k)
        {
            switch (k)
            {
                case "decode": return s.DecodeNow ?? 0;
                case "prefill": return s.PrefillNow ?? 0;
                case "gpu": return s.GpuUtil ?? 0;
                case "vram": return s.VramUsedGb ?? 0;
                case "temp": return s.GpuTemp ?? 0;
                case "power": return s.PowerW ?? 0;
                default: return s.Cpu ?? 0;
            }
        }
    }

    static class SnapshotParser
    {
        // The engine's own /metrics JSON. An older Strata server serves it directly; the Strata app passes
        // each loaded model's copy through GET /api/native as instances[].metrics. Byte counts become GB.
        public static Snapshot FromEngineMetrics(object root)
        {
            var s = new Snapshot();
            object live = J.Get(root, "live"), hw = J.Get(root, "hardware"), stat = J.Get(root, "hardware_static");
            object engine = J.Get(root, "engine"), hist = J.Get(root, "history");

            s.State = J.Str(live, "state") ?? "idle";
            s.Phase = J.Str(live, "phase");
            s.Queued = (int)(J.Num(live, "queued") ?? 0);
            s.DecodeNow = J.Num(live, "tok_s");
            s.PrefillNow = J.Num(live, "prefill_tok_s_mean");
            s.PromptRead = J.Num(live, "prompt_read");
            s.PromptTotal = J.Num(live, "prompt_total");
            s.PromptTokensNow = J.Num(live, "prompt_tokens");
            s.GeneratedNow = J.Num(live, "generated");

            s.Model = J.Str(engine, "model");
            s.ContextMax = J.Num(engine, "max_context");
            s.ExpertSlots = J.Num(engine, "expert_slots");

            var gpu = J.First(J.Get(hw, "gpus"));   // newer engines also list each GPU on its own
            s.GpuUtil = J.Num(hw, "gpu_util") ?? J.Num(gpu, "util");
            s.VramUsedGb = Gb(J.Num(hw, "gpu_mem_used") ?? J.Num(gpu, "mem_used"));
            s.VramTotalGb = Gb(J.Num(hw, "gpu_mem_total") ?? J.Num(gpu, "mem_total"));
            s.GpuTemp = J.Num(hw, "gpu_temp") ?? J.Num(gpu, "temp");
            s.PowerW = J.Num(hw, "gpu_power") ?? J.Num(gpu, "power");
            s.PowerLimitW = J.Num(hw, "gpu_power_limit") ?? J.Num(gpu, "power_limit");
            s.PcieGen = J.Num(hw, "gpu_pcie_gen") ?? J.Num(gpu, "pcie_gen");
            s.PcieGenMax = J.Num(hw, "gpu_pcie_gen_max") ?? J.Num(gpu, "pcie_gen_max");
            s.PcieWidth = J.Num(hw, "gpu_pcie_width") ?? J.Num(gpu, "pcie_width");
            s.PcieRxMb = J.Num(hw, "gpu_pcie_rx_mb") ?? J.Num(gpu, "pcie_rx_mb");
            s.Cpu = J.Num(hw, "cpu");
            s.DiskReadMb = J.Num(hw, "disk_read_mb");
            s.DiskWriteMb = J.Num(hw, "disk_write_mb");
            s.RamUsedGb = Gb(J.Num(hw, "ram_used"));
            s.RamTotalGb = Gb(J.Num(hw, "ram_total"));
            s.GpuName = J.Str(stat, "gpu_name");
            s.Cores = J.Num(stat, "cores");
            s.Threads = J.Num(stat, "threads");

            var last = J.First(J.Get(root, "requests"));
            if (last != null)
            {
                double ms = J.Num(last, "prompt_ms") ?? 0;
                double? prompt = J.Num(last, "prompt_tokens");
                s.Last = new LastRequest
                {
                    DecodeTps = J.Num(last, "decode_tok_s"),
                    PromptTokens = prompt,
                    OutputTokens = J.Num(last, "output_tokens"),
                    PrefillTps = ms > 0 ? Math.Max(0, (prompt ?? 0) - (J.Num(last, "reused") ?? 0)) / (ms / 1000) : (double?)null,
                };
            }

            s.History["decode"] = J.Series(J.Get(hist, "tok_s"));
            s.History["prefill"] = J.Series(J.Get(hist, "prefill_tok_s_mean"));
            s.History["gpu"] = J.Series(J.Get(hist, "gpu_util"));
            s.History["vram"] = J.Series(J.Get(hist, "gpu_mem_used"), 1 / Fmt.GiB);
            s.History["temp"] = J.Series(J.Get(hist, "gpu_temp"));
            s.History["power"] = J.Series(J.Get(hist, "gpu_power"));
            s.History["pcie"] = J.Series(J.Get(hist, "gpu_pcie_rx_mb"));
            s.History["cpu"] = J.Series(J.Get(hist, "cpu"));
            s.History["disk"] = J.Series(J.Get(hist, "disk_read_mb"));
            return s;
        }

        // The Strata app's GET /api/monitor: the host's own sensors (always there, model or not) and the
        // built-in engine slot. Values are already in GB, MB/s and tok/s.
        public static Snapshot FromAppMonitor(object root)
        {
            var s = new Snapshot();
            string phase = J.Str(root, "phase") ?? "idle";
            if (phase == "generating" || phase == "thinking") { s.State = "generating"; s.Phase = phase == "thinking" ? phase : null; }
            else if (phase == "reading") s.State = "reading";
            else if (phase == "error") { s.State = "error"; s.Error = J.Str(root, "phaseLabel") ?? "Engine error"; }
            else s.State = "idle";

            object prompt = J.Get(root, "prompt"), context = J.Get(root, "context"), hw = J.Get(root, "hardware");
            s.Queued = (int)(J.Num(J.Get(root, "queue"), "waiting") ?? 0);
            s.PromptRead = J.Num(prompt, "done");
            s.PromptTotal = J.Num(prompt, "total");
            s.GeneratedNow = J.Num(J.Get(root, "generation"), "done");
            s.Model = J.Str(J.Get(root, "engine"), "modelId");

            // as the Monitor page does: while reading, the prompt being read is what fills the context
            s.ContextMax = J.Num(context, "maxTokens");
            s.ContextUsed = s.State == "reading" && (s.PromptTotal ?? 0) > 0 ? s.PromptTotal : J.Num(context, "usedTokens");
            if (J.Str(J.Get(root, "expertCache"), "source") == "engine") s.ExpertSlots = J.Num(J.Get(root, "expertCache"), "used");

            var gpu = J.First(J.Get(hw, "gpus"));
            s.GpuUtil = J.Num(hw, "gpuLoad");
            s.VramUsedGb = J.Num(hw, "vramUsedGb");
            s.VramTotalGb = J.Num(hw, "vramTotalGb");
            s.GpuTemp = J.Num(hw, "gpuTempC");
            s.PowerW = J.Num(hw, "powerW");
            s.PowerLimitW = J.Num(hw, "powerLimitW");
            s.PcieGen = J.Num(gpu, "pcieGen");
            s.PcieGenMax = J.Num(gpu, "pcieGenMax");
            s.PcieWidth = J.Num(gpu, "pcieWidth");
            s.PcieRxMb = J.Num(hw, "pcieRxMbs");
            s.Cpu = J.Num(hw, "cpuLoad");
            s.DiskReadMb = MbFromGb(J.Num(hw, "diskReadGbs"));
            s.DiskWriteMb = J.Num(hw, "diskWriteMbs");
            s.RamUsedGb = J.Num(hw, "ramUsedGb");
            s.RamTotalGb = J.Num(hw, "ramTotalGb");

            // throughput "none" means nothing measured it; show a dash rather than a made-up 0
            string throughput = J.Str(J.Get(root, "telemetry"), "throughput");
            bool speeds = throughput != null && throughput != "none" && throughput != "unavailable";
            if (speeds)
            {
                s.DecodeNow = J.Num(root, "outputTps");
                s.PrefillNow = J.Num(root, "promptTps");
                foreach (var r in J.List(J.Get(root, "requests")))
                {
                    if (J.Str(r, "state") != "done") continue;
                    s.Last = new LastRequest { DecodeTps = J.Num(r, "tps"), PrefillTps = J.Num(r, "promptTps"),
                                               PromptTokens = J.Num(r, "tokensIn"), OutputTokens = J.Num(r, "tokensOut") };
                    break;
                }
            }

            var hist = J.List(J.Get(root, "history"));
            if (speeds)
            {
                s.History["decode"] = Column(hist, "outputTps", 1);
                s.History["prefill"] = Column(hist, "promptTps", 1);
            }
            s.History["gpu"] = Column(hist, "gpuLoad", 1);
            s.History["vram"] = Column(hist, "vramUsedGb", 1);
            s.History["temp"] = Column(hist, "gpuTempC", 1);
            s.History["power"] = Column(hist, "powerW", 1);
            s.History["pcie"] = Column(hist, "pcieRxMbs", 1);
            s.History["cpu"] = Column(hist, "cpuLoad", 1);
            s.History["disk"] = Column(hist, "diskReadGbs", 1024);
            return s;
        }

        static double? Gb(double? bytes) { return bytes == null ? null : bytes / Fmt.GiB; }

        static double? MbFromGb(double? gb) { return gb == null ? null : gb * 1024; }

        static List<double> Column(IList rows, string key, double scale)
        {
            var result = new List<double>();
            foreach (var row in rows) result.Add((J.Num(row, key) ?? 0) * scale);
            return result;
        }
    }
}
