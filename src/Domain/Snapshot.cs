using System.Collections.Generic;
using StrataTray.Shared;

namespace StrataTray.Domain
{
    // Why there is no data. Unreachable is the only one the poller rides out with the last good reading.
    enum Problem { None, NoAddress, Unreachable, Unauthorized, Untrusted, ApiOnly, NotStrata }

    // What kind of Strata server answers at a configured address.
    enum ServerKind { Unknown, App, Legacy, Cli }

    class LastRequest
    {
        public double? DecodeTps, PrefillTps, PromptTokens, OutputTokens;
    }

    // One reading of the server. It looks the same whether it came from the Strata app or from an older
    // server's /metrics, so the cards, the icon and the mini window never touch JSON key names.
    class Snapshot
    {
        public string State = "idle";   // idle | reading | generating | unloaded | queued | error
        public string Phase;            // finer engine phase while generating, e.g. "thinking"
        public Problem Problem;
        public string Error;            // short text for the tray when State == "error"
        public string Reason;           // the underlying message, for the settings window
        public bool HostBusy;           // the app is loading a model or running a setup job
        public string Model;
        public int Queued;

        public double? DecodeNow, PrefillNow, PromptRead, PromptTotal, PromptTokensNow, GeneratedNow;
        public LastRequest Last;
        public double? ContextMax, ContextUsed, ExpertSlots;

        public double? GpuUtil, VramUsedGb, VramTotalGb, GpuTemp, PowerW, PowerLimitW;
        public double? PcieGen, PcieGenMax, PcieWidth, PcieRxMb;
        public double? Cpu, Cores, Threads, DiskReadMb, DiskWriteMb, RamUsedGb, RamTotalGb;
        public string GpuName;

        // per-second series, oldest first: decode, prefill, gpu, vram (GB), temp, power, pcie, cpu, disk (MB/s)
        public readonly Dictionary<string, List<double>> History = new Dictionary<string, List<double>>();

        public static Snapshot Fail(Problem problem, string message, string reason = null)
        {
            return new Snapshot { State = "error", Problem = problem, Error = message, Reason = reason ?? message };
        }

        public bool HasData { get { return Problem == Problem.None; } }
        public bool Busy { get { return State == "reading" || State == "generating"; } }

        public List<double> Series(string key)
        {
            List<double> s;
            return History.TryGetValue(key, out s) ? s : new List<double>();
        }

        // The state shown on the icon: queued wins over the engine state, as on the Monitor tab.
        public string IconState { get { return State == "error" ? "error" : Queued > 0 ? "queued" : State; } }

        public string Headline
        {
            get
            {
                if (State == "error") return Error;
                if (Queued > 0) return Queued + " queued";
                switch (State)
                {
                    case "reading": return "Reading prompt";
                    case "generating":
                        return string.IsNullOrEmpty(Phase) ? "Generating" : char.ToUpper(Phase[0]) + Phase.Substring(1);
                    case "unloaded": return HostBusy ? "Loading model…" : (Model != null ? "Model unloaded" : "Load a model in the Strata app");
                    default: return "Idle";
                }
            }
        }

        public string Detail
        {
            get
            {
                if (State == "reading")
                {
                    if (PromptTotal != null && PromptTotal > 0)
                        return Fmt.N(PromptRead, 0) + " / " + Fmt.N(PromptTotal, 0) + " tokens · " + Fmt.N(100 * (PromptRead ?? 0) / PromptTotal, 0) + "%";
                    return Fmt.N(PromptTokensNow, 0) + " tokens";
                }
                if (State == "generating")
                    return Fmt.N(GeneratedNow, 0) + " tokens · " + Fmt.N(DecodeNow, 1) + " tok/s";
                if (State == "unloaded") return HostBusy ? "Working on the host" : "Load a model in the Strata app";
                if (Last != null)
                {
                    double? tps = Last.DecodeTps;
                    return "last: " + Fmt.N(Last.OutputTokens, 0) + " tokens" + (tps != null && tps > 0 ? " at " + Fmt.N(tps, 1) + " tok/s" : "");
                }
                return string.IsNullOrEmpty(Model) ? "Waiting for a request" : Model;
            }
        }

        public string Tooltip
        {
            get
            {
                string t = "Strata · " + Headline;
                if (State == "generating") t += " · " + Fmt.N(DecodeNow, 1) + " t/s";
                return t.Length > 63 ? t.Substring(0, 63) : t;   // NotifyIcon.Text limit
            }
        }
    }
}
