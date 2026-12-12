using System;
using System.Web.Script.Serialization;
using StrataTray.Domain;
using StrataTray.Infra;
using StrataTray.Shared;

namespace StrataTray.Tests
{
    static class Program
    {
        static int passed;
        static int failed;

        [STAThread]
        static int Main()
        {
            Run("Fmt_N_K_Ctx", TestFmt);
            Run("CardKeys_Default_And_All", TestCardKeys);
            Run("SnapshotParser_FromEngineMetrics_BasicAndGpusFallback", TestFromEngineMetrics);
            Run("SnapshotParser_FromAppMonitor_StatesAndThroughputNone", TestFromAppMonitor);
            Run("TelemetryParser_FromTelemetry_SlotsDevicesAndRecent", TestFromTelemetry);
            PollerAndBackendTests.RunAll(Run);
            Step3SettingsAndProbeTests.RunAll(Run);
            Step4StartupAndRecoveryTests.RunAll(Run);
            MultiInstanceDomainTests.RunAll(Run);
            MultiInstanceDiscoveryTests.RunAll(Run);
            MultiInstanceCoordinatorTests.RunAll(Run);
            TrayIconTests.RunAll(Run);
            ChatTransportTests.RunAll(Run);
            ChatUiTests.RunAll(Run);
            DpiTests.RunAll(Run);
            ChatCoordinatorTests.RunAll(Run);

            Console.WriteLine("Summary: " + passed + " passed, " + failed + " failed.");
            return failed == 0 ? 0 : 1;
        }

        static void Run(string name, Action test)
        {
            try
            {
                test();
                passed++;
                Console.WriteLine("  [PASS] " + name);
            }
            catch (Exception e)
            {
                failed++;
                Console.WriteLine("  [FAIL] " + name + ": " + e.Message);
            }
        }

        static void Assert(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }

        static void AssertNear(double? actual, double expected, double eps, string message)
        {
            if (actual == null || Math.Abs(actual.Value - expected) > eps)
                throw new Exception(message + " (expected " + expected + ", actual " + (actual == null ? "null" : actual.Value.ToString()) + ")");
        }

        static object ParseJson(string json)
        {
            return new JavaScriptSerializer().DeserializeObject(json);
        }

        static void TestFmt()
        {
            Assert(Fmt.N(null, 1) == "–", "null should format as en-dash");
            Assert(Fmt.Ctx(8192) == "8K", "8192 should format as 8K");
            Assert(Fmt.K(1500) == "1.5k", "1500 should format as 1.5k");
            Assert(Fmt.K(500) == "500", "500 should format as 500");
        }

        static void TestCardKeys()
        {
            Assert(CardKeys.Default.Length == 4, "Default must have 4 keys");
            Assert(CardKeys.Default[0] == "speed" && CardKeys.Default[1] == "gpu" && CardKeys.Default[2] == "vram" && CardKeys.Default[3] == "context",
                "Default order mismatch");
            Assert(CardKeys.All.Length == 11, "All must have 11 keys");
            Assert(CardKeys.All[0] == "speed" && CardKeys.All[1] == "prefill" && CardKeys.All[2] == "gpu" && CardKeys.All[3] == "vram",
                "All prefix order mismatch");
        }

        static void TestFromEngineMetrics()
        {
            string json = @"
            {
                ""live"": { ""state"": ""generating"", ""phase"": ""thinking"", ""queued"": 2, ""tok_s"": 42.5, ""generated"": 120 },
                ""engine"": { ""model"": ""qwen-32b"", ""max_context"": 32768, ""expert_slots"": 8 },
                ""hardware"": {
                    ""gpus"": [ { ""util"": 88, ""mem_used"": 10737418240, ""mem_total"": 25769803776, ""temp"": 67, ""power"": 280 } ],
                    ""cpu"": 15, ""ram_used"": 17179869184, ""ram_total"": 68719476736
                },
                ""hardware_static"": { ""gpu_name"": ""RTX 4090"", ""cores"": 16, ""threads"": 32 },
                ""requests"": [ { ""decode_tok_s"": 40.2, ""prompt_tokens"": 1000, ""reused"": 200, ""prompt_ms"": 500, ""output_tokens"": 250 } ],
                ""history"": { ""tok_s"": [10, 20, 30], ""gpu_mem_used"": [1073741824, 2147483648] }
            }";

            var s = SnapshotParser.FromEngineMetrics(ParseJson(json));
            Assert(s.HasData, "HasData should be true");
            Assert(s.State == "generating", "State should be generating");
            Assert(s.Phase == "thinking", "Phase should be thinking");
            Assert(s.IconState == "queued", "Queued > 0 should win for IconState");
            Assert(s.Model == "qwen-32b", "Model mismatch");
            AssertNear(s.VramUsedGb, 10.0, 0.001, "VramUsedGb mismatch");
            AssertNear(s.VramTotalGb, 24.0, 0.001, "VramTotalGb mismatch");
            AssertNear(s.RamUsedGb, 16.0, 0.001, "RamUsedGb mismatch");
            Assert(s.GpuName == "RTX 4090", "GpuName mismatch");
            Assert(s.Last != null, "LastRequest should exist");
            AssertNear(s.Last.DecodeTps, 40.2, 0.001, "Last.DecodeTps mismatch");
            AssertNear(s.Last.PrefillTps, 1600.0, 0.001, "Last.PrefillTps should exclude reused tokens");
            Assert(s.Series("decode").Count == 3, "decode history count mismatch");
            AssertNear(s.Series("vram")[1], 2.0, 0.001, "vram history should convert bytes to GiB");
        }

        static void TestFromAppMonitor()
        {
            string readingJson = @"
            {
                ""phase"": ""reading"",
                ""prompt"": { ""done"": 500, ""total"": 2000 },
                ""context"": { ""maxTokens"": 16384, ""usedTokens"": 100 },
                ""hardware"": { ""gpuLoad"": 75, ""vramUsedGb"": 12.5, ""vramTotalGb"": 24.0, ""diskReadGbs"": 0.5 },
                ""telemetry"": { ""throughput"": ""none"" },
                ""outputTps"": 99.9,
                ""history"": [ { ""gpuLoad"": 50, ""diskReadGbs"": 1.0, ""outputTps"": 88 } ]
            }";

            var s = SnapshotParser.FromAppMonitor(ParseJson(readingJson));
            Assert(s.State == "reading", "State should be reading");
            AssertNear(s.ContextUsed, 2000.0, 0.001, "While reading, ContextUsed should use PromptTotal");
            AssertNear(s.DiskReadMb, 512.0, 0.001, "diskReadGbs should convert to MB/s");
            Assert(s.DecodeNow == null, "throughput=none should omit DecodeNow");
            Assert(s.Series("decode").Count == 0, "throughput=none should omit decode history");
            AssertNear(s.Series("disk")[0], 1024.0, 0.001, "disk history should scale GB/s to MB/s");

            string errJson = @"{ ""phase"": ""error"", ""phaseLabel"": ""OOM"" }";
            var err = SnapshotParser.FromAppMonitor(ParseJson(errJson));
            Assert(err.State == "error" && err.Error == "OOM", "error phase should carry phaseLabel");
        }

        static void TestFromTelemetry()
        {
            string json = @"
            {
                ""model"": { ""id"": ""llama-8b"", ""loaded"": true, ""context"": 8192 },
                ""work"": {
                    ""state"": ""active"",
                    ""queued"": 0,
                    ""active"": 1,
                    ""slots"": [ { ""state"": ""decoding"", ""generated"": 55, ""tok_s"": 61.5 } ]
                },
                ""rates"": { ""answer_tok_s"": 50.0, ""prefill_tok_s"": 400.0 },
                ""devices"": [ { ""mem_used"": 4294967296, ""mem_total"": 17179869184, ""util"": 92, ""temp"": 71, ""power"": 190 } ],
                ""ram"": { ""used"": 8589934592, ""total"": 34359738368 },
                ""hardware_static"": { ""gpu_name"": ""RTX 4080"", ""cores"": 8, ""threads"": 16 },
                ""recent"": [ { ""prompt_tokens"": 600, ""reused"": 100, ""prompt_ms"": 250, ""output_tokens"": 100, ""decode_ms"": 2000 } ]
            }";

            var s = TelemetryParser.FromTelemetry(ParseJson(json));
            Assert(s.State == "generating", "decoding slot should set generating");
            Assert(s.Model == "llama-8b", "Model mismatch");
            AssertNear(s.DecodeNow, 61.5, 0.001, "slot tok_s should override rate");
            AssertNear(s.VramUsedGb, 4.0, 0.001, "device mem_used should convert to GiB");
            AssertNear(s.RamTotalGb, 32.0, 0.001, "ram total should convert to GiB");
            Assert(s.Last != null, "recent[0] should populate Last");
            AssertNear(s.Last.DecodeTps, 50.0, 0.001, "Last.DecodeTps mismatch");
            AssertNear(s.Last.PrefillTps, 2000.0, 0.001, "Last.PrefillTps mismatch");
            Assert(s.Series("decode").Count == 0, "TelemetryParser must be stateless; TelemetryHistory appends samples");

            string drainingJson = @"{ ""model"": { ""id"": ""llama-8b-drain"", ""loaded"": true }, ""work"": { ""state"": ""draining"", ""queued"": 0, ""active"": 0 } }";
            var drain = TelemetryParser.FromTelemetry(ParseJson(drainingJson));
            Assert(drain.State == "unloaded", "draining should report unloaded");
        }
    }
}
