using System;
using System.Collections.Generic;
using System.Threading;
using StrataTray.Domain;
using StrataTray.Infra;
using StrataTray.UI;

namespace StrataTray.Tests
{
    static class PollerAndBackendTests
    {
        public static void RunAll(Action<string, Action> run)
        {
            run("ConnectionTarget_NormalizeBase_And_AuthorityOf", TestConnectionTarget);
            run("MiniViewOptions_DefensiveCopy_And_CountClamping", TestMiniViewOptions);
            run("TelemetryHistory_PerInstance_Isolation_And_32Cap", TestTelemetryHistoryIsolation);
            run("Poller_Smooth_ThreeConsecutiveUnreachable", TestPollerSmooth);
            run("Poller_Configure_CancelsGeneration_DropsStale_DisposesOnLoopThread", TestPollerConfigureGenerationAndDispose);
            run("Poller_UnstartedDispose_ReleasesQueuedSource", TestPollerUnstartedDispose);
            run("StrataClient_InjectedBackends_CachesDetectedKind", TestStrataClientBackends);
            run("Http_GetJson_PreCanceledToken_ThrowsOperationCanceled", TestHttpPreCanceled);
        }

        static void Assert(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }

        static void TestConnectionTarget()
        {
            Assert(ConnectionTarget.NormalizeBase("192.0.2.10:44445/") == "http://192.0.2.10:44445", "bare host:port failed");
            Assert(ConnectionTarget.NormalizeBase("https://host:44446/v1/chat/completions") == "https://host:44446", "/v1 strip failed");
            Assert(ConnectionTarget.NormalizeBase("https://host:44446/proxy/api/native") == "https://host:44446/proxy", "prefix + /api strip failed");
            Assert(ConnectionTarget.AuthorityOf("https://HOST.Local:44446/x") == "host.local:44446", "AuthorityOf lowercase failed");
            Assert(ConnectionTarget.NormalizeBase("") == "", "empty should stay empty");

            var a = new ConnectionTarget("http://127.0.0.1:47831", "k1");
            var b = new ConnectionTarget("http://127.0.0.1:47831", "k1");
            var c = new ConnectionTarget("http://127.0.0.1:47831", "k2");
            Assert(a.SameConnectionAs(b), "same target should match");
            Assert(!a.SameConnectionAs(c), "different key should not match");
        }

        static void TestMiniViewOptions()
        {
            var src = new List<string> { "speed", "gpu" };
            var opt = new MiniViewOptions(2, src, true, 100, 200);
            src[0] = "ram";
            Assert(opt.MiniCount == 2, "MiniCount should be 2");
            Assert(opt.MiniCards.Length == 4, "MiniCards must have 4 slots");
            Assert(opt.MiniCards[0] == "speed", "MiniCards should be defensively copied");
            Assert(opt.MiniCards[2] == CardKeys.All[2], "missing slots should pad from CardKeys.All");

            var optInvalid = new MiniViewOptions(3, null, false, -1, -1);
            Assert(optInvalid.MiniCount == 4, "non-2 MiniCount should clamp to 4");
        }

        static void TestTelemetryHistoryIsolation()
        {
            var h1 = new TelemetryHistory();
            var h2 = new TelemetryHistory();
            var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

            for (int i = 0; i < 35; i++)
            {
                var s = new Snapshot { Model = "m1", DecodeNow = i + 1 };
                h1.Append(s, t0.AddSeconds(i));
                if (i == 34)
                {
                    Assert(s.Series("decode").Count == 32, "history cap should be 32");
                    Assert(s.Series("decode")[0] == 4, "oldest samples beyond 32 should drop");
                    Assert(s.Series("decode")[31] == 35, "newest sample should be 35");
                }
            }

            // Second instance must be completely unaffected by h1.
            var s2 = new Snapshot { Model = "m2", DecodeNow = 99 };
            h2.Append(s2, t0);
            Assert(s2.Series("decode").Count == 1 && s2.Series("decode")[0] == 99, "second TelemetryHistory must be isolated");
        }

        class ScriptedSource : ISnapshotSource
        {
            readonly Queue<PollResult> queue;
            readonly Action onExhausted;
            public int DisposeCount;

            public ScriptedSource(IEnumerable<PollResult> results, Action onExhausted)
            {
                queue = new Queue<PollResult>(results);
                this.onExhausted = onExhausted;
            }

            public PollResult Fetch(int timeoutMs, CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested();
                if (queue.Count > 0) return queue.Dequeue();
                if (onExhausted != null) onExhausted();
                ct.WaitHandle.WaitOne(2000);
                ct.ThrowIfCancellationRequested();
                return new PollResult(new Snapshot { Model = "idle" }, 100);
            }

            public void Dispose() { Interlocked.Increment(ref DisposeCount); }
        }

        static void TestPollerSmooth()
        {
            var received = new List<Snapshot>();
            var done = new ManualResetEventSlim(false);
            var good = new Snapshot { Model = "ok-model", State = "idle" };
            var unreach = Snapshot.Fail(Problem.Unreachable, "down");
            var recovered = new Snapshot { Model = "recovered", State = "idle" };

            var script = new[]
            {
                new PollResult(good, 10),
                new PollResult(unreach, 10),
                new PollResult(unreach, 10),
                new PollResult(unreach, 10),
                new PollResult(recovered, 10),
            };

            using (var poller = new Poller(
                delegate(Action a) { a(); },
                delegate(Snapshot s)
                {
                    received.Add(s);
                    if (received.Count >= 5) done.Set();
                }))
            {
                poller.Configure(new ScriptedSource(script, null));
                poller.Start();
                Assert(done.Wait(3000), "Poller did not deliver 5 snapshots in time");
            }

            Assert(received[0].Model == "ok-model", "0 should be good");
            Assert(received[1].Model == "ok-model" && received[1].HasData, "1st miss should hold lastGood");
            Assert(received[2].Model == "ok-model" && received[2].HasData, "2nd miss should hold lastGood");
            Assert(received[3].Problem == Problem.Unreachable, "3rd miss should surface Unreachable");
            Assert(received[4].Model == "recovered" && received[4].HasData, "recovery should reset failures");
        }

        class BlockingSource : ISnapshotSource
        {
            public readonly ManualResetEventSlim EnteredFetch = new ManualResetEventSlim(false);
            public readonly ManualResetEventSlim Disposed = new ManualResetEventSlim(false);
            public int FetchThreadId;
            public int DisposeThreadId;
            public int DisposeCount;
            public bool ObservedCancellation;

            public PollResult Fetch(int timeoutMs, CancellationToken ct)
            {
                FetchThreadId = Thread.CurrentThread.ManagedThreadId;
                EnteredFetch.Set();
                ct.WaitHandle.WaitOne(5000);
                if (ct.IsCancellationRequested)
                {
                    ObservedCancellation = true;
                    throw new OperationCanceledException(ct);
                }
                return new PollResult(new Snapshot { Model = "stale-should-never-appear" }, 1000);
            }

            public void Dispose()
            {
                DisposeThreadId = Thread.CurrentThread.ManagedThreadId;
                Interlocked.Increment(ref DisposeCount);
                Disposed.Set();
            }
        }

        static void TestPollerConfigureGenerationAndDispose()
        {
            int callerThreadId = Thread.CurrentThread.ManagedThreadId;
            var oldSrc = new BlockingSource();
            var gotNew = new ManualResetEventSlim(false);
            var seenModels = new List<string>();

            var newSrc = new ScriptedSource(
                new[] { new PollResult(new Snapshot { Model = "gen2-model" }, 1000) },
                null);

            using (var poller = new Poller(
                delegate(Action a) { a(); },
                delegate(Snapshot s)
                {
                    lock (seenModels) seenModels.Add(s.Model);
                    if (s.Model == "gen2-model") gotNew.Set();
                }))
            {
                poller.Configure(oldSrc);
                poller.Start();
                Assert(oldSrc.EnteredFetch.Wait(2000), "oldSrc never entered Fetch");

                // Switch source from caller (UI) thread: must cancel oldSrc and let Loop thread dispose it.
                poller.Configure(newSrc);

                Assert(oldSrc.Disposed.Wait(2000), "oldSrc was not disposed after Configure");
                Assert(gotNew.Wait(2000), "newSrc never produced snapshot");
            }

            Assert(oldSrc.ObservedCancellation, "oldSrc Fetch should have been canceled immediately");
            Assert(oldSrc.DisposeCount == 1, "oldSrc should be disposed exactly once");
            Assert(oldSrc.DisposeThreadId == oldSrc.FetchThreadId, "oldSrc must be disposed on the Loop thread");
            Assert(oldSrc.DisposeThreadId != callerThreadId, "oldSrc must not be disposed on the Configure caller thread");
            Assert(newSrc.DisposeCount == 1, "newSrc should be disposed on Poller.Dispose");
            lock (seenModels)
            {
                Assert(!seenModels.Contains("stale-should-never-appear"), "stale snapshot leaked to UI");
                Assert(seenModels.Contains("gen2-model"), "new generation snapshot missing");
            }
        }

        static void TestPollerUnstartedDispose()
        {
            var src = new ScriptedSource(new PollResult[0], null);
            var poller = new Poller(delegate(Action a) { a(); }, delegate { });
            poller.Configure(src);
            poller.Dispose();
            Assert(src.DisposeCount == 1, "unstarted Poller.Dispose must dispose queued source");

            // Also verify Configure() called after Stop() (once Loop exits) is released by Dispose().
            var lateSrc = new ScriptedSource(new PollResult[0], null);
            var poller2 = new Poller(delegate(Action a) { a(); }, delegate { });
            poller2.Start();
            poller2.Stop();
            Thread.Sleep(50);
            poller2.Configure(lateSrc);
            poller2.Dispose();
            Assert(lateSrc.DisposeCount == 1, "Poller.Dispose must release source queued after Stop()");
        }

        class FakeBackend : IStrataBackend
        {
            readonly ServerKind kind;
            readonly PollResult result;
            public int Calls;

            public ServerKind Kind { get { return kind; } }

            public FakeBackend(ServerKind kind, PollResult result)
            {
                this.kind = kind;
                this.result = result;
            }

            public BackendAttempt TryFetch(ConnectionTarget target, int timeoutMs, CancellationToken ct, HttpRequestOptions options)
            {
                Calls++;
                return result == null ? null : BackendAttempt.Success(result);
            }
        }

        static void TestStrataClientBackends()
        {
            using (var empty = new StrataClient(new ConnectionTarget("", ""), new IStrataBackend[0]))
            {
                var r = empty.Fetch(100, CancellationToken.None);
                Assert(r.Snapshot.Problem == Problem.NoAddress, "empty URL should return NoAddress");
            }

            var b1 = new FakeBackend(ServerKind.App, null);
            var b2 = new FakeBackend(ServerKind.Legacy, new PollResult(new Snapshot { Model = "leg" }, 1000));
            var b3 = new FakeBackend(ServerKind.Cli, new PollResult(new Snapshot { Model = "cli" }, 1000));
            using (var client = new StrataClient(new ConnectionTarget("http://127.0.0.1:1", ""), new IStrataBackend[] { b1, b2, b3 }))
            {
                var r1 = client.Fetch(100, CancellationToken.None);
                Assert(r1.Snapshot.Model == "leg", "should match Legacy backend");
                Assert(client.DetectedKind == ServerKind.Legacy, "DetectedKind should be Legacy");
                Assert(b1.Calls == 1 && b2.Calls == 1 && b3.Calls == 0, "first fetch should stop after matching backend");

                // Second fetch should hit cached activeBackend directly without re-probing b1.
                var r2 = client.Fetch(100, CancellationToken.None);
                Assert(r2.Snapshot.Model == "leg", "cached fetch should match Legacy");
                Assert(b1.Calls == 1 && b2.Calls == 2, "cached activeBackend should skip b1");
            }
        }

        static void TestHttpPreCanceled()
        {
            using (var cts = new CancellationTokenSource())
            {
                cts.Cancel();
                bool threw = false;
                try
                {
                    Http.GetJson("http://127.0.0.1:1/v1/models", "", 100, cts.Token);
                }
                catch (OperationCanceledException)
                {
                    threw = true;
                }
                Assert(threw, "Http.GetJson must throw OperationCanceledException on canceled token");
            }
        }
    }
}
