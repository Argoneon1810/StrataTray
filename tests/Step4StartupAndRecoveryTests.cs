using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using StrataTray.App;
using StrataTray.Domain;
using StrataTray.Infra;
using StrataTray.UI;

namespace StrataTray.Tests
{
    static class Step4StartupAndRecoveryTests
    {
        public static void RunAll(Action<string, Action> run)
        {
            run("Settings_LoadStrict_ZeroByteAndNull_ThrowsInvalidData", TestLoadStrictEdgeCases);
            run("AppBuilder_MissingAndDpapiFailed_OpensSettingsOnStart", TestMissingAndDpapiStartup);
            run("AppBuilder_CorruptWithValidBak_PreValidatesAndRestores", TestRestoreValidBak);
            run("AppBuilder_CorruptWithCorruptBak_FallsBackToTwoButton", TestCorruptBakFallback);
            run("AppBuilder_CorruptNoBak_ResetAndExit", TestNoBakResetAndExit);
            run("TrayContext_IdempotentDispose_ReleasesPollerAndHandles", TestTrayContextIdempotentDispose);
        }

        static void Assert(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }

        static string MakeTempDir()
        {
            string dir = Path.Combine(Path.GetTempPath(), "StrataTray.step4test." + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        static void CleanupDir(string dir)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        }

        static void AssertThrowsInvalidData(string path, string label)
        {
            bool threw = false;
            try { Settings.LoadStrict(path); }
            catch (InvalidDataException) { threw = true; }
            Assert(threw, label + " must throw InvalidDataException");
        }

        static void TestLoadStrictEdgeCases()
        {
            string dir = MakeTempDir();
            try
            {
                string missing = Path.Combine(dir, "missing.json");
                Assert(Settings.LoadStrict(missing) == null, "missing file should return null");

                string zero = Path.Combine(dir, "zero.json");
                File.WriteAllBytes(zero, new byte[0]);
                AssertThrowsInvalidData(zero, "0-byte file");

                string nullJson = Path.Combine(dir, "null.json");
                File.WriteAllText(nullJson, "null", Encoding.UTF8);
                AssertThrowsInvalidData(nullJson, "literal null JSON");

                string broken = Path.Combine(dir, "broken.json");
                File.WriteAllText(broken, "{not-json", Encoding.UTF8);
                AssertThrowsInvalidData(broken, "malformed JSON");
            }
            finally { CleanupDir(dir); }
        }

        static void TestMissingAndDpapiStartup()
        {
            string dir = MakeTempDir();
            try
            {
                string missing = Path.Combine(dir, "settings.json");
                var r1 = AppBuilder.LoadOrRecoverSettings(missing, null, null);
                Assert(!r1.Aborted && r1.Settings != null && r1.Settings.SchemaVersion == 2, "missing settings must return default v2");
                Assert(!r1.OpenSettingsOnStart && r1.ShowMiniOnStart, "first run must not force SettingsForm and must set ShowMiniOnStart");
                Assert(!File.Exists(missing), "LoadOrRecoverSettings must stay read-only without creating settings.json");

                string dpapiPath = Path.Combine(dir, "dpapi.json");
                string fakeCipher = Convert.ToBase64String(Encoding.UTF8.GetBytes("unreadable-other-account-dpapi"));
                File.WriteAllText(dpapiPath, "{\"BaseUrl\":\"http://127.0.0.1:47831\",\"ApiKeyProtected\":\"" + fakeCipher + "\"}", Encoding.UTF8);
                var r2 = AppBuilder.LoadOrRecoverSettings(dpapiPath, null, null);
                Assert(!r2.Aborted && r2.Settings != null && r2.Settings.HasAnyDecryptFailure && r2.OpenSettingsOnStart && !r2.ShowMiniOnStart,
                    "DPAPI decrypt failure must flag OpenSettingsOnStart and not ShowMiniOnStart");
                Assert(r2.Settings.CustomInstances[0].RawEncryptedApiKey == fakeCipher, "RawEncryptedApiKey must be preserved on startup");

                string incompletePath = Path.Combine(dir, "incomplete.json");
                File.WriteAllText(incompletePath, "{\"BaseUrl\":\"\",\"PinnedSha256\":\"AA:BB:CC\"}", Encoding.UTF8);
                var r3 = AppBuilder.LoadOrRecoverSettings(incompletePath, null, null);
                Assert(!r3.Aborted && r3.Settings != null && r3.Settings.HasIncompleteMigratedEntry && r3.OpenSettingsOnStart && !r3.ShowMiniOnStart,
                    "empty-URL migrated entry with pin must open SettingsForm on start");
            }
            finally { CleanupDir(dir); }
        }

        static void TestRestoreValidBak()
        {
            string dir = MakeTempDir();
            try
            {
                string path = Path.Combine(dir, "settings.json");
                string bak = path + ".bak";
                var bakSettings = Settings.CreateDefault();
                bakSettings.MiniCount = 2;
                bakSettings.CustomInstances.Add(new CustomInstanceEntry { Id = "custom:bak", Name = "Bak", BaseUrl = "http://127.0.0.1:49999" });
                bakSettings.Save(bak);
                File.WriteAllText(path, "{broken", Encoding.UTF8);

                bool sawHasBak = false;
                var outcome = AppBuilder.LoadOrRecoverSettings(
                    path,
                    delegate(string reason, bool hasBak)
                    {
                        sawHasBak = hasBak;
                        return RecoveryChoice.RestoreBackup;
                    },
                    null);

                Assert(sawHasBak, "askUser should be told .bak exists");
                Assert(!outcome.Aborted && outcome.Settings != null, "restore should succeed");
                Assert(outcome.Settings.CustomInstances.Count == 1
                    && outcome.Settings.CustomInstances[0].BaseUrl == "http://127.0.0.1:49999"
                    && outcome.Settings.MiniCount == 2,
                    "restored settings mismatch");
                Assert(!outcome.OpenSettingsOnStart && !outcome.ShowMiniOnStart, "valid restored settings should not force open settings or first-run mini");
                Assert(Directory.GetFiles(dir, "settings.json.corrupt.*").Length == 1, "original corrupt file must be backed up");
                Assert(Settings.LoadStrict(path).CustomInstances[0].BaseUrl == "http://127.0.0.1:49999", "settings.json on disk must be restored from .bak");
            }
            finally { CleanupDir(dir); }
        }

        static void TestCorruptBakFallback()
        {
            string dir = MakeTempDir();
            try
            {
                string path = Path.Combine(dir, "settings.json");
                string bak = path + ".bak";
                File.WriteAllText(path, "{broken-main", Encoding.UTF8);
                File.WriteAllText(bak, "null", Encoding.UTF8);

                // First: choose RestoreBackup -> pre-validation fails -> fallback 2-button asks Exit -> original untouched.
                int calls = 0;
                bool secondHasBak = true;
                var exitOutcome = AppBuilder.LoadOrRecoverSettings(
                    path,
                    delegate(string reason, bool hasBak)
                    {
                        calls++;
                        if (calls == 1) return RecoveryChoice.RestoreBackup;
                        secondHasBak = hasBak;
                        return RecoveryChoice.Exit;
                    },
                    null);
                Assert(calls == 2 && !secondHasBak, "corrupt .bak must trigger 2-button fallback");
                Assert(exitOutcome.Aborted, "Exit fallback must abort");
                Assert(File.ReadAllText(path, Encoding.UTF8) == "{broken-main", "Exit after corrupt .bak must not destroy original file");
                Assert(Directory.GetFiles(dir, "settings.json.corrupt.*").Length == 0, "Exit must not create .corrupt backup");

                // Second: fallback chooses ResetWithBackup -> moves corrupt file and starts with defaults.
                calls = 0;
                var resetOutcome = AppBuilder.LoadOrRecoverSettings(
                    path,
                    delegate(string reason, bool hasBak)
                    {
                        calls++;
                        return calls == 1 ? RecoveryChoice.RestoreBackup : RecoveryChoice.ResetWithBackup;
                    },
                    null);
                Assert(!resetOutcome.Aborted && resetOutcome.Settings != null && resetOutcome.OpenSettingsOnStart,
                    "ResetWithBackup fallback must return defaults and open settings");
                Assert(Directory.GetFiles(dir, "settings.json.corrupt.*").Length == 1, "ResetWithBackup must preserve .corrupt backup");
            }
            finally { CleanupDir(dir); }
        }

        static void TestNoBakResetAndExit()
        {
            string dir = MakeTempDir();
            try
            {
                string path = Path.Combine(dir, "settings.json");
                File.WriteAllBytes(path, new byte[0]);   // 0-byte corrupt file, no .bak

                var exitRes = AppBuilder.LoadOrRecoverSettings(path, delegate(string r, bool hasBak) { Assert(!hasBak, "no .bak"); return RecoveryChoice.Exit; }, null);
                Assert(exitRes.Aborted && File.Exists(path), "Exit must abort without modifying file");

                var resetRes = AppBuilder.LoadOrRecoverSettings(path, delegate { return RecoveryChoice.ResetWithBackup; }, null);
                Assert(!resetRes.Aborted && resetRes.OpenSettingsOnStart, "ResetWithBackup must succeed and open settings");
                Assert(!File.Exists(path) && Directory.GetFiles(dir, "settings.json.corrupt.*").Length == 1, "0-byte file must move to .corrupt.*");
            }
            finally { CleanupDir(dir); }
        }

        class DisposableCounterSource : ISnapshotSource
        {
            public int DisposeCount;
            public PollResult Fetch(int timeoutMs, CancellationToken ct) { return new PollResult(new Snapshot(), 1000); }
            public void Dispose() { Interlocked.Increment(ref DisposeCount); }
        }

        class NoOpProbe : IInstanceProbe
        {
            public InstanceProbeResult Probe(InstanceDescriptor descriptor, int timeoutMs, CancellationToken ct)
            {
                return new InstanceProbeResult(Snapshot.Fail(Problem.Unreachable, "down"), ServerKind.Unknown, false);
            }
        }

        static void TestTrayContextIdempotentDispose()
        {
            string dir = MakeTempDir();
            try
            {
                var marshal = new Control();
                marshal.CreateControl();
                Action<Action> dispatch = delegate(Action a) { a(); };
                var reg = new StartupRegistry("");
                var coord = new SettingsCoordinator(reg);
                var probe = new ConnectionProbeService(dispatch);
                var src = new DisposableCounterSource();
                var poller = new Poller(dispatch, delegate { });
                poller.Configure(src);
                var discovery = new InstanceDiscoveryPoller(new NoOpProbe(), dispatch, null, null, 60000);
                var initial = Settings.CreateDefault();
                var manager = new InstanceManager(initial, poller, discovery, delegate { return new DisposableCounterSource(); });
                string tempSettingsPath = Path.Combine(dir, "first-run.json");

                // First-run Start() writes default v2 settings once to injected path without touching %APPDATA%.
                var ctx = new TrayContext(initial, marshal, reg, coord, probe, poller, discovery, manager, false, true, tempSettingsPath,
                    AppBuilder.BuildChat(manager, dispatch));
                ctx.Start();
                Assert(File.Exists(tempSettingsPath), "first-run TrayContext.Start must save default v2 settings once");
                var secondLoad = AppBuilder.LoadOrRecoverSettings(tempSettingsPath, null, null);
                Assert(!secondLoad.Aborted && !secondLoad.ShowMiniOnStart && !secondLoad.OpenSettingsOnStart,
                    "subsequent launch after first-run save must have ShowMiniOnStart == false");

                // Calling Dispose twice must be idempotent and release pollers and marshal control.
                ctx.Dispose();
                ctx.Dispose();

                Assert(src.DisposeCount == 1, "TrayContext.Dispose must release Poller source exactly once");
                Assert(marshal.IsDisposed, "TrayContext.Dispose must dispose hidden marshal control");
            }
            finally { CleanupDir(dir); }
        }
    }
}
