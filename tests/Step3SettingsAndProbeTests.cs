using System;
using System.IO;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using StrataTray.App;
using StrataTray.Domain;
using StrataTray.Infra;
using StrataTray.UI;

namespace StrataTray.Tests
{
    static class Step3SettingsAndProbeTests
    {
        public static void RunAll(Action<string, Action> run)
        {
            run("Settings_AtomicSave_CreatesBak_And_CleansTmp", TestAtomicSave);
            run("Settings_DpapiDecryptFailure_PreservesRawCiphertext_AcrossSaves", TestDpapiPreservation);
            run("SettingsCoordinator_PreservesLatestLayout_And_StartupWarning", TestCoordinatorLayoutAndWarning);
            run("SettingsCoordinator_DpapiKeyActions_KeepClearReplace", TestCoordinatorKeyActions);
            run("CertTrust_StatelessEvaluate_PinMatchMismatchAndCallback", TestCertTrustStateless);
            run("ConnectionProbeService_InvalidUrl_DetectedKind_And_Cancel", TestConnectionProbeService);
            run("StrataClient_Dispose_WithInvalidUrl_DoesNotThrow", TestStrataClientDisposeGuard);
        }

        static void Assert(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }

        static string MakeTempDir()
        {
            string dir = Path.Combine(Path.GetTempPath(), "StrataTray.step3test." + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        static void CleanupDir(string dir)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        }

        static void TestAtomicSave()
        {
            string dir = MakeTempDir();
            try
            {
                string path = Path.Combine(dir, "settings.json");
                string bak = path + ".bak";
                string tmp = path + ".tmp";

                var s1 = Settings.CreateDefault();
                s1.MiniCount = 2;
                s1.CustomInstances.Add(new CustomInstanceEntry { Id = "custom:a", Name = "A", BaseUrl = "http://127.0.0.1:47831" });
                s1.Save(path);
                Assert(File.Exists(path), "first Save must create settings.json");
                Assert(!File.Exists(tmp), "tmp must not remain after first Save");
                Assert(!File.Exists(bak), "bak should not exist after initial Move");

                var s2 = s1.Clone();
                s2.CustomInstances[0].BaseUrl = "http://127.0.0.1:47999";
                s2.MiniCount = 4;
                s2.Save(path);
                Assert(File.Exists(path), "second Save must keep settings.json");
                Assert(File.Exists(bak), "second Save must create .bak via File.Replace");
                Assert(!File.Exists(tmp), "tmp must not remain after second Save");

                var loaded = Settings.Load(path);
                var loadedBak = Settings.Load(bak);
                Assert(loaded.SchemaVersion == 2 && loaded.CustomInstances.Count == 1
                    && loaded.CustomInstances[0].BaseUrl == "http://127.0.0.1:47999" && loaded.MiniCount == 4,
                    "current file should hold s2");
                Assert(loadedBak.CustomInstances.Count == 1
                    && loadedBak.CustomInstances[0].BaseUrl == "http://127.0.0.1:47831" && loadedBak.MiniCount == 2,
                    ".bak should hold s1");
            }
            finally { CleanupDir(dir); }
        }

        static void TestDpapiPreservation()
        {
            string dir = MakeTempDir();
            try
            {
                string path = Path.Combine(dir, "settings.json");
                string fakeCipher = Convert.ToBase64String(Encoding.UTF8.GetBytes("not-valid-dpapi-blob-from-other-user"));
                // Legacy v1 JSON must promote losslessly to custom:migrated while preserving RawEncryptedApiKey.
                string json = "{\"BaseUrl\":\"http://127.0.0.1:47831\",\"ApiKeyProtected\":\"" + fakeCipher + "\",\"MiniCount\":4,\"MiniCards\":[\"speed\",\"gpu\",\"vram\",\"context\"]}";
                File.WriteAllText(path, json, Encoding.UTF8);

                var loaded = Settings.Load(path);
                Assert(loaded.HasAnyDecryptFailure && loaded.CustomInstances.Count == 1, "unreadable DPAPI blob must promote and flag HasAnyDecryptFailure");
                var entry = loaded.CustomInstances[0];
                Assert(entry.ApiKeyDecryptFailed && entry.RawEncryptedApiKey == fakeCipher, "RawEncryptedApiKey must preserve original ciphertext");
                Assert(entry.ApiKey == "", "Poller-facing ApiKey must be empty on decrypt failure");

                // Simulate MiniForm OnLayoutChanged saving cloned settings: ciphertext must survive intact and legacy top-level cleared.
                var layoutCopy = loaded.Clone();
                layoutCopy.Pinned = true;
                layoutCopy.MiniX = 123;
                layoutCopy.MiniY = 456;
                layoutCopy.Save(path);

                var reloaded = Settings.Load(path);
                Assert(reloaded.HasAnyDecryptFailure && reloaded.CustomInstances[0].RawEncryptedApiKey == fakeCipher,
                    "layout save must not overwrite ciphertext");
                Assert(reloaded.ApiKeyProtected == "", "v2 save must clear legacy top-level ApiKeyProtected");
                Assert(reloaded.Pinned && reloaded.MiniX == 123 && reloaded.MiniY == 456, "layout fields must persist");

                // Explicit ClearApiKey clears both ciphertext and flag.
                reloaded.CustomInstances[0].ClearApiKey();
                reloaded.Save(path);
                var cleared = Settings.Load(path);
                Assert(!cleared.HasAnyDecryptFailure && cleared.CustomInstances[0].ApiKeyProtected == "",
                    "ClearApiKey must clear flag and ciphertext");
            }
            finally { CleanupDir(dir); }
        }

        class FakeStartupRegistry : StartupRegistry
        {
            public bool Current;
            public bool ThrowOnSet;
            public int SetCalls;

            public FakeStartupRegistry(bool initial, bool throwOnSet) : base("")
            {
                Current = initial;
                ThrowOnSet = throwOnSet;
            }

            public override bool IsEnabled { get { return Current; } }

            public override void SetEnabled(bool enabled)
            {
                SetCalls++;
                if (ThrowOnSet) throw new UnauthorizedAccessException("access denied");
                Current = enabled;
            }
        }

        static void TestCoordinatorLayoutAndWarning()
        {
            string dir = MakeTempDir();
            try
            {
                string path = Path.Combine(dir, "settings.json");
                var current = Settings.CreateDefault();
                current.Pinned = false;
                current.MiniX = 10;
                current.MiniY = 20;
                var reg = new FakeStartupRegistry(false, throwOnSet: true);
                var coord = new SettingsCoordinator(reg);

                var draft = coord.CreateDraft(current);
                draft.CustomInstances.Add(new CustomInstanceDraft
                {
                    Name = "Workstation",
                    BaseUrl = "192.0.2.10:8443/v1/chat/completions",
                    PinAuthority = "192.0.2.10:8443",
                    PinSha256 = "AA:BB:CC"
                });
                draft.StartWithWindows = true;

                // Simulate non-modal MiniForm drag/pin change while SettingsForm was open.
                current.Pinned = true;
                current.MiniX = 420;
                current.MiniY = 330;

                var outcome = coord.SaveSettings(current, draft, path);
                Assert(outcome.UiResult.Succeeded, "SaveSettings should succeed even when StartupRegistry fails");
                Assert(!string.IsNullOrEmpty(outcome.UiResult.Warning), "StartupRegistry failure must return non-blocking warning");
                Assert(outcome.Committed.CustomInstances.Count == 1 && outcome.Committed.CustomInstances[0].BaseUrl == "http://192.0.2.10:8443",
                    "custom URL should be normalized");
                Assert(outcome.Committed.Pinned && outcome.Committed.MiniX == 420 && outcome.Committed.MiniY == 330,
                    "SaveSettings must preserve latest non-modal layout fields from current");
                Assert(outcome.Committed.CustomInstances[0].PinnedAuthority == "192.0.2.10:8443"
                    && outcome.Committed.CustomInstances[0].PinnedSha256 == "AA:BB:CC",
                    "custom entry must carry updated TlsPin");
                Assert(current.CustomInstances.Count == 0, "SaveSettings must not mutate input current in place");

                // Invalid URL must fail without modifying disk.
                var badDraft = coord.CreateDraft(outcome.Committed);
                badDraft.CustomInstances[0].BaseUrl = "   ";
                var bad = coord.SaveSettings(outcome.Committed, badDraft, path);
                Assert(!bad.UiResult.Succeeded && bad.Committed == null, "empty URL must fail validation");
            }
            finally { CleanupDir(dir); }
        }

        static void TestCoordinatorKeyActions()
        {
            string dir = MakeTempDir();
            try
            {
                string path = Path.Combine(dir, "settings.json");
                string fakeCipher = Convert.ToBase64String(Encoding.UTF8.GetBytes("corrupt-dpapi-from-another-pc"));
                File.WriteAllText(path, "{\"BaseUrl\":\"http://127.0.0.1:47831\",\"ApiKeyProtected\":\"" + fakeCipher + "\"}", Encoding.UTF8);

                var current = Settings.Load(path);
                var reg = new FakeStartupRegistry(false, false);
                var coord = new SettingsCoordinator(reg);

                // 1. KeepCurrent preserves unreadable ciphertext.
                var dKeep = coord.CreateDraft(current);
                Assert(dKeep.CustomInstances.Count == 1 && dKeep.CustomInstances[0].ApiKeyDecryptFailed
                    && dKeep.CustomInstances[0].KeyAction == ApiKeyEditAction.KeepCurrent,
                    "draft should default to KeepCurrent");
                var rKeep = coord.SaveSettings(current, dKeep, path);
                Assert(rKeep.UiResult.Succeeded && rKeep.Committed.HasAnyDecryptFailure
                    && rKeep.Committed.CustomInstances[0].RawEncryptedApiKey == fakeCipher,
                    "KeepCurrent must preserve RawEncryptedApiKey");

                // 2. Replace encrypts new key and clears decrypt failure flag.
                var dRep = coord.CreateDraft(rKeep.Committed);
                dRep.CustomInstances[0].KeyAction = ApiKeyEditAction.Replace;
                dRep.CustomInstances[0].ApiKeyInput = "secret-key-123";
                var rRep = coord.SaveSettings(rKeep.Committed, dRep, path);
                Assert(rRep.UiResult.Succeeded && !rRep.Committed.HasAnyDecryptFailure
                    && rRep.Committed.CustomInstances[0].ApiKey == "secret-key-123",
                    "Replace must encrypt new key and clear decrypt-failed flag");
                Assert(Settings.Load(path).CustomInstances[0].ApiKey == "secret-key-123", "persisted key must decrypt cleanly");

                // 3. Clear removes key.
                var dClr = coord.CreateDraft(rRep.Committed);
                dClr.CustomInstances[0].KeyAction = ApiKeyEditAction.Clear;
                var rClr = coord.SaveSettings(rRep.Committed, dClr, path);
                Assert(rClr.UiResult.Succeeded && rClr.Committed.CustomInstances[0].ApiKey == ""
                    && rClr.Committed.CustomInstances[0].ApiKeyProtected == "",
                    "Clear must remove API key");
            }
            finally { CleanupDir(dir); }
        }

        static void TestCertTrustStateless()
        {
            X509Certificate2 sampleCert = null;
            using (var store = new X509Store(StoreName.Root, StoreLocation.LocalMachine))
            {
                store.Open(OpenFlags.ReadOnly);
                if (store.Certificates.Count > 0) sampleCert = store.Certificates[0];
            }
            Assert(sampleCert != null, "expected at least one certificate in LocalMachine Root store");

            string fp = CertTrust.Fingerprint(sampleCert);
            Assert(fp.Length > 20 && fp.Contains(":"), "Fingerprint should be colon-separated SHA-256");

            // No SSL errors -> always trusted.
            Assert(CertTrust.Evaluate("127.0.0.1:44446", sampleCert, null, SslPolicyErrors.None, TlsPin.None, null),
                "SslPolicyErrors.None must pass");

            // Matching authority + pin -> trusted without firing onRejected.
            RejectedCertInfo captured = null;
            var matchingPin = new TlsPin("127.0.0.1:44446", fp);
            bool ok = CertTrust.Evaluate("127.0.0.1:44446", sampleCert, null, SslPolicyErrors.RemoteCertificateChainErrors, matchingPin, delegate(RejectedCertInfo info) { captured = info; });
            Assert(ok && captured == null, "matching pin must pass without invoking onRejected");

            // Wrong host or wrong pin -> rejected and captured in local closure.
            var wrongHostPin = new TlsPin("other:44446", fp);
            bool bad = CertTrust.Evaluate("127.0.0.1:44446", sampleCert, null, SslPolicyErrors.RemoteCertificateNameMismatch, wrongHostPin, delegate(RejectedCertInfo info) { captured = info; });
            Assert(!bad && captured != null, "mismatched authority must reject and invoke onRejected");
            Assert(captured.Authority == "127.0.0.1:44446" && captured.Sha256 == fp, "captured info must contain authority and fingerprint");
            Assert(captured.Problems.Length > 0, "NameMismatch should produce problem description");
        }

        class ProbeTestBackend : IStrataBackend
        {
            readonly ServerKind kind;
            readonly ManualResetEventSlim entered;
            readonly bool waitForCancel;
            readonly Action<RejectedCertInfo> fakeReject;
            public bool Canceled;

            public ServerKind Kind { get { return kind; } }

            public ProbeTestBackend(ServerKind kind, ManualResetEventSlim entered, bool waitForCancel, Action<RejectedCertInfo> fakeReject)
            {
                this.kind = kind;
                this.entered = entered;
                this.waitForCancel = waitForCancel;
                this.fakeReject = fakeReject;
            }

            public BackendAttempt TryFetch(ConnectionTarget target, int timeoutMs, CancellationToken ct, HttpRequestOptions options)
            {
                if (entered != null) entered.Set();
                if (waitForCancel)
                {
                    ct.WaitHandle.WaitOne(5000);
                    if (ct.IsCancellationRequested)
                    {
                        Canceled = true;
                        throw new OperationCanceledException(ct);
                    }
                }
                if (fakeReject != null)
                {
                    fakeReject(new RejectedCertInfo { Authority = ConnectionTarget.AuthorityOf(target.BaseUrl), Sha256 = "11:22:33", Problems = "untrusted" });
                    return BackendAttempt.Failure(new PollResult(Snapshot.Fail(Problem.Untrusted, "Untrusted"), 1000), BackendErrorKind.TransportOrTls);
                }
                return BackendAttempt.Success(new PollResult(new Snapshot { Model = "probe-ok" }, 1000, kind));
            }
        }

        static void TestConnectionProbeService()
        {
            // 1. Invalid URL returns synchronously without invoking clientFactory.
            bool factoryCalled = false;
            ConnectionTestResult invalidRes = null;
            using (var svc = new ConnectionProbeService(
                delegate(Action a) { a(); },
                delegate(ConnectionTarget t, Action<RejectedCertInfo> onRej) { factoryCalled = true; return new StrataClient(t, new IStrataBackend[0], false, onRej); }))
            {
                svc.TestAsync("   ", "", TlsPin.None, delegate(ConnectionTestResult r) { invalidRes = r; });
            }
            Assert(!factoryCalled && invalidRes != null && invalidRes.InvalidUrl, "invalid URL must fail synchronously");

            // 2. Successful probe delivers DetectedKind + Snapshot + local-closure RejectedCertInfo.
            var done1 = new ManualResetEventSlim(false);
            ConnectionTestResult okRes = null;
            using (var svc = new ConnectionProbeService(
                delegate(Action a) { a(); },
                delegate(ConnectionTarget t, Action<RejectedCertInfo> onRej)
                {
                    return new StrataClient(t, new IStrataBackend[] { new ProbeTestBackend(ServerKind.Cli, null, false, null) }, false, onRej);
                }))
            {
                svc.TestAsync("http://127.0.0.1:47831", "", TlsPin.None, delegate(ConnectionTestResult r) { okRes = r; done1.Set(); });
                Assert(done1.Wait(2000), "probe did not finish in time");
            }
            Assert(okRes != null && okRes.Kind == ServerKind.Cli && okRes.Snapshot.Model == "probe-ok", "probe must deliver DetectedKind and Snapshot");

            // 3. Untrusted probe captures RejectedCertInfo via local closure.
            var done2 = new ManualResetEventSlim(false);
            ConnectionTestResult untrustedRes = null;
            using (var svc = new ConnectionProbeService(
                delegate(Action a) { a(); },
                delegate(ConnectionTarget t, Action<RejectedCertInfo> onRej)
                {
                    return new StrataClient(t, new IStrataBackend[] { new ProbeTestBackend(ServerKind.App, null, false, onRej) }, false, onRej);
                }))
            {
                svc.TestAsync("https://127.0.0.1:44446", "", TlsPin.None, delegate(ConnectionTestResult r) { untrustedRes = r; done2.Set(); });
                Assert(done2.Wait(2000), "untrusted probe did not finish in time");
            }
            Assert(untrustedRes != null && untrustedRes.Snapshot.Problem == Problem.Untrusted
                && untrustedRes.RejectedCert != null && untrustedRes.RejectedCert.Sha256 == "11:22:33",
                "untrusted probe must capture RejectedCertInfo via local closure");

            // 4. CancelCurrent aborts in-flight probe and drops callback.
            var entered = new ManualResetEventSlim(false);
            var slowBackend = new ProbeTestBackend(ServerKind.App, entered, true, null);
            bool callbackFired = false;
            using (var svc = new ConnectionProbeService(
                delegate(Action a) { a(); },
                delegate(ConnectionTarget t, Action<RejectedCertInfo> onRej)
                {
                    return new StrataClient(t, new IStrataBackend[] { slowBackend }, false, onRej);
                }))
            {
                svc.TestAsync("http://127.0.0.1:47831", "", TlsPin.None, delegate { callbackFired = true; });
                Assert(entered.Wait(2000), "slow probe did not start");
                svc.CancelCurrent();
                Thread.Sleep(150);
            }
            Assert(slowBackend.Canceled, "CancelCurrent must cancel in-flight token");
            Assert(!callbackFired, "canceled probe must not invoke onDone callback");
        }

        class OptionsCaptureBackend : IStrataBackend
        {
            public HttpRequestOptions Captured;
            public ServerKind Kind { get { return ServerKind.App; } }

            public BackendAttempt TryFetch(ConnectionTarget target, int timeoutMs, CancellationToken ct, HttpRequestOptions options)
            {
                Captured = options;
                return BackendAttempt.Success(new PollResult(new Snapshot { Model = "ok" }, 1000, ServerKind.App));
            }
        }

        static void TestStrataClientDisposeGuard()
        {
            using (var c1 = new StrataClient(new ConnectionTarget("", ""), true, true)) { }
            using (var c2 = new StrataClient(new ConnectionTarget("not a valid uri", ""), true, true)) { }
            using (var c3 = new StrataClient(new ConnectionTarget("http://127.0.0.1:47831", ""), true, true)) { }

            // 4B path (keepAlive: false) must also assign a unique disposable ConnectionGroupName and dispose safely.
            var cap1 = new OptionsCaptureBackend();
            var cap2 = new OptionsCaptureBackend();
            using (var p1 = new StrataClient(new ConnectionTarget("http://127.0.0.1:47831", ""), new IStrataBackend[] { cap1 }, keepAlive: false))
                p1.Fetch(100, CancellationToken.None);
            using (var p2 = new StrataClient(new ConnectionTarget("http://127.0.0.1:47831", ""), new IStrataBackend[] { cap2 }, keepAlive: false))
                p2.Fetch(100, CancellationToken.None);

            Assert(cap1.Captured != null && !cap1.Captured.KeepAlive, "4B options must keep KeepAlive=false");
            Assert(!string.IsNullOrEmpty(cap1.Captured.ConnectionGroupName), "4B must assign non-empty ConnectionGroupName");
            Assert(cap2.Captured != null && cap1.Captured.ConnectionGroupName != cap2.Captured.ConnectionGroupName,
                "each 4B StrataClient instance must use a unique ConnectionGroupName");
        }
    }
}
