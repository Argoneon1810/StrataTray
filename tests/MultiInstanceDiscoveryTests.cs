using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using StrataTray.Domain;
using StrataTray.Infra;

namespace StrataTray.Tests
{
    static class MultiInstanceDiscoveryTests
    {
        public static void RunAll(Action<string, Action> run)
        {
            run("Discovery_BuiltInPort_SuppressesNonStrata401HtmlOpenAiAnd500", TestBuiltInNonStrataSuppression);
            run("Discovery_BuiltInPort_ActiveCacheReclassifiesOn401AndAppMonitor401FallsThroughToCli", TestActiveCacheAndMonitorFallthrough);
            run("Discovery_CustomFallbackPriority_401BeatsApiOnlyBeats5xx", TestCustomFallbackPriority);
            run("Discovery_CreateForDescriptor_LaunchProbesCliFirstInOneRequest", TestStaticBackendOrderOneRequest);
            run("Discovery_Poller_GenerationServerKindAndSmoothPreservesKind", TestPollerGenerationAndSmoothKind);
            run("Discovery_InstanceDiscoveryPoller_NonBlockingGenerationRoundCompleteAndDispose", TestDiscoveryPollerBehavior);
        }

        static void Assert(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }

        class StubResponse
        {
            public int Status;
            public string ContentType;
            public string Body;

            public StubResponse(int status, string contentType, string body)
            {
                Status = status;
                ContentType = contentType;
                Body = body;
            }
        }

        class LocalHttpStub : IDisposable
        {
            readonly TcpListener listener;
            readonly Thread thread;
            readonly object gate = new object();
            volatile bool stopped;
            public Func<string, StubResponse> Handler;
            public readonly List<string> RequestedPaths = new List<string>();

            public string BaseUrl { get; private set; }

            public LocalHttpStub(Func<string, StubResponse> handler)
            {
                Handler = handler;
                listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                BaseUrl = "http://127.0.0.1:" + port;
                thread = new Thread(ServeLoop) { IsBackground = true };
                thread.Start();
            }

            void ServeLoop()
            {
                while (!stopped)
                {
                    TcpClient client = null;
                    try
                    {
                        client = listener.AcceptTcpClient();
                        HandleClient(client);
                    }
                    catch
                    {
                        if (client != null) try { client.Close(); } catch { }
                    }
                }
            }

            void HandleClient(TcpClient client)
            {
                using (client)
                using (var stream = client.GetStream())
                {
                    stream.ReadTimeout = 1000;
                    var reader = new StreamReader(stream, Encoding.ASCII);
                    string reqLine = reader.ReadLine();
                    if (string.IsNullOrEmpty(reqLine)) return;
                    string line;
                    while (!string.IsNullOrEmpty(line = reader.ReadLine())) { }

                    string[] parts = reqLine.Split(' ');
                    string path = parts.Length >= 2 ? parts[1] : "/";
                    lock (gate) RequestedPaths.Add(path);

                    StubResponse resp = Handler != null
                        ? Handler(path)
                        : new StubResponse(404, "text/plain", "not found");

                    byte[] bodyBytes = Encoding.UTF8.GetBytes(resp.Body ?? "");
                    string header = "HTTP/1.1 " + resp.Status + " OK\r\n"
                        + "Content-Type: " + (resp.ContentType ?? "text/plain") + "\r\n"
                        + "Content-Length: " + bodyBytes.Length + "\r\n"
                        + "Connection: close\r\n\r\n";
                    byte[] headerBytes = Encoding.ASCII.GetBytes(header);
                    stream.Write(headerBytes, 0, headerBytes.Length);
                    if (bodyBytes.Length > 0) stream.Write(bodyBytes, 0, bodyBytes.Length);
                    stream.Flush();
                }
            }

            public void ClearPaths()
            {
                lock (gate) RequestedPaths.Clear();
            }

            public List<string> CopyPaths()
            {
                lock (gate) return new List<string>(RequestedPaths);
            }

            public void Dispose()
            {
                stopped = true;
                try { listener.Stop(); } catch { }
                try { if (thread.IsAlive) thread.Join(500); } catch { }
            }
        }

        const string ValidCliJson = @"{ ""model"": { ""id"": ""qwen-7b"", ""loaded"": true }, ""work"": { ""state"": ""idle"", ""queued"": 0, ""active"": 0 } }";

        static void TestBuiltInNonStrataSuppression()
        {
            using (var stub = new LocalHttpStub(null))
            {
                // 1. 401 HTML (Spring Boot) -> NotStrata + LastAuthRejected == true, never queries /v1/models.
                stub.Handler = delegate { return new StubResponse(401, "text/html", "<html>Login</html>"); };
                using (var c = new StrataClient(new ConnectionTarget(stub.BaseUrl, ""), false, false, null, true))
                {
                    var r = c.Fetch(1000, CancellationToken.None);
                    Assert(r.Snapshot.Problem == Problem.NotStrata, "built-in 401 HTML must be NotStrata, got " + r.Snapshot.Problem);
                    Assert(c.LastAuthRejected, "built-in 401 HTML must set LastAuthRejected = true");
                    Assert(!stub.CopyPaths().Contains("/v1/models"), "built-in must skip /v1/models");
                }

                // 2. OpenAI 401 JSON + /v1/models 200 JSON -> still NotStrata + LastAuthRejected == true on built-in.
                stub.ClearPaths();
                stub.Handler = delegate(string p)
                {
                    if (p == "/v1/models") return new StubResponse(200, "application/json", @"{""data"":[]}");
                    return new StubResponse(401, "application/json", @"{""error"":{""type"":""authentication_error""}}");
                };
                using (var c = new StrataClient(new ConnectionTarget(stub.BaseUrl, ""), false, false, null, true))
                {
                    var r = c.Fetch(1000, CancellationToken.None);
                    Assert(r.Snapshot.Problem == Problem.NotStrata, "built-in OpenAI 401 must be NotStrata");
                    Assert(c.LastAuthRejected, "built-in 401 JSON must set LastAuthRejected");
                    Assert(!stub.CopyPaths().Contains("/v1/models"), "built-in must skip /v1/models");
                }

                // 3. 200 HTML -> NotStrata + LastAuthRejected == false.
                stub.Handler = delegate { return new StubResponse(200, "text/html", "<html>Welcome</html>"); };
                using (var c = new StrataClient(new ConnectionTarget(stub.BaseUrl, ""), false, false, null, true))
                {
                    var r = c.Fetch(1000, CancellationToken.None);
                    Assert(r.Snapshot.Problem == Problem.NotStrata && !c.LastAuthRejected, "built-in 200 HTML must be NotStrata without AuthRejected");
                }

                // 4. 500 -> NotStrata on built-in.
                stub.Handler = delegate { return new StubResponse(500, "text/plain", "boom"); };
                using (var c = new StrataClient(new ConnectionTarget(stub.BaseUrl, ""), false, false, null, true))
                {
                    var r = c.Fetch(1000, CancellationToken.None);
                    Assert(r.Snapshot.Problem == Problem.NotStrata && !c.LastAuthRejected, "built-in 500 must be NotStrata");
                }
            }
        }

        static void TestActiveCacheAndMonitorFallthrough()
        {
            using (var stub = new LocalHttpStub(null))
            {
                // 1. AppBackend /api/native returns instances:[], then /api/monitor returns 401 -> must NOT short-circuit, must reach CliBackend!
                stub.Handler = delegate(string p)
                {
                    if (p == "/api/native") return new StubResponse(200, "application/json", @"{""instances"":[]}");
                    if (p == "/api/monitor") return new StubResponse(401, "application/json", @"{""error"":""denied""}");
                    if (p == "/v1/telemetry") return new StubResponse(200, "application/json", ValidCliJson);
                    return new StubResponse(404, "text/plain", "nope");
                };
                using (var c = new StrataClient(new ConnectionTarget(stub.BaseUrl, ""), false, false, null, true))
                {
                    var r = c.Fetch(1000, CancellationToken.None);
                    Assert(r.Snapshot.HasData && r.Kind == ServerKind.Cli && c.DetectedKind == ServerKind.Cli,
                        "AppBackend /api/monitor 401 must fall through to CliBackend");

                    // 2. Now server on that built-in port switches to a 401 non-Strata app while activeBackend == CliBackend.
                    stub.Handler = delegate { return new StubResponse(401, "text/html", "<html>Auth</html>"); };
                    var r2 = c.Fetch(1000, CancellationToken.None);
                    Assert(r2.Snapshot.Problem == Problem.NotStrata && c.LastAuthRejected && c.DetectedKind == ServerKind.Unknown,
                        "cached activeBackend 401 on built-in port must clear cache and reclassify as NotStrata + AuthRejected");
                }
            }
        }

        static void TestCustomFallbackPriority()
        {
            using (var stub = new LocalHttpStub(null))
            {
                // Priority 1: deferred 401 beats /v1/models 200 JSON (proxy exposing /v1/models but authenticating monitor paths).
                stub.Handler = delegate(string p)
                {
                    if (p == "/v1/models") return new StubResponse(200, "application/json", @"{""data"":[]}");
                    if (p == "/api/native") return new StubResponse(401, "text/plain", "unauthorized");
                    return new StubResponse(404, "text/plain", "not found");
                };
                using (var c = new StrataClient(new ConnectionTarget(stub.BaseUrl, ""), false, false, null, false))
                {
                    var r = c.Fetch(1000, CancellationToken.None);
                    Assert(r.Snapshot.Problem == Problem.Unauthorized, "deferred 401 must beat /v1/models 200 JSON, got " + r.Snapshot.Problem);
                }

                // Priority 2: /v1/models 200 JSON beats deferred 5xx.
                stub.Handler = delegate(string p)
                {
                    if (p == "/v1/models") return new StubResponse(200, "application/json", @"{""data"":[]}");
                    if (p == "/api/native") return new StubResponse(502, "text/plain", "bad gateway");
                    return new StubResponse(404, "text/plain", "not found");
                };
                using (var c = new StrataClient(new ConnectionTarget(stub.BaseUrl, ""), false, false, null, false))
                {
                    var r = c.Fetch(1000, CancellationToken.None);
                    Assert(r.Snapshot.Problem == Problem.ApiOnly, "/v1/models 200 JSON must beat deferred 5xx, got " + r.Snapshot.Problem);
                }

                // Priority 3: deferred 5xx beats /v1/models 401.
                stub.Handler = delegate(string p)
                {
                    if (p == "/v1/models") return new StubResponse(401, "text/plain", "auth");
                    if (p == "/api/native") return new StubResponse(503, "text/plain", "down");
                    return new StubResponse(404, "text/plain", "not found");
                };
                using (var c = new StrataClient(new ConnectionTarget(stub.BaseUrl, ""), false, false, null, false))
                {
                    var r = c.Fetch(1000, CancellationToken.None);
                    Assert(r.Snapshot.Problem == Problem.Unreachable, "deferred 5xx must beat /v1/models 401, got " + r.Snapshot.Problem);
                }

                // Priority 4: /v1/models 401 alone -> ApiOnly.
                stub.Handler = delegate(string p)
                {
                    if (p == "/v1/models") return new StubResponse(401, "text/plain", "auth");
                    return new StubResponse(404, "text/plain", "not found");
                };
                using (var c = new StrataClient(new ConnectionTarget(stub.BaseUrl, ""), false, false, null, false))
                {
                    var r = c.Fetch(1000, CancellationToken.None);
                    Assert(r.Snapshot.Problem == Problem.ApiOnly, "/v1/models 401 must return ApiOnly, got " + r.Snapshot.Problem);
                }
            }
        }

        static void TestStaticBackendOrderOneRequest()
        {
            using (var stub = new LocalHttpStub(delegate(string p)
            {
                if (p == "/v1/telemetry") return new StubResponse(200, "application/json", ValidCliJson);
                return new StubResponse(404, "text/plain", "not found");
            }))
            {
                // BuiltIn Launch descriptor pointing at our stub URL must probe /v1/telemetry first in 1 request.
                var launchDesc = new InstanceDescriptor(BuiltInInstances.LaunchId, InstanceOrigin.BuiltIn, "Strata Launch", new ConnectionTarget(stub.BaseUrl, ""));
                var probe = new StrataInstanceProbe();
                var res = probe.Probe(launchDesc, 1000, CancellationToken.None);
                var paths = stub.CopyPaths();
                Assert(res.Snapshot.HasData && res.Kind == ServerKind.Cli, "StrataInstanceProbe must detect Cli");
                Assert(paths.Count == 1 && paths[0] == "/v1/telemetry", "Launch static order must probe /v1/telemetry in 1 request, got " + paths.Count);
            }
        }

        class SequenceSource : ISnapshotSource
        {
            readonly PollResult[] items;
            int idx;
            public int FetchCalls;
            public SequenceSource(PollResult[] items) { this.items = items; }
            public PollResult Fetch(int timeoutMs, CancellationToken ct)
            {
                int i = Interlocked.Increment(ref idx) - 1;
                Interlocked.Increment(ref FetchCalls);
                if (i >= items.Length)
                {
                    ct.WaitHandle.WaitOne(5000);
                    throw new OperationCanceledException(ct);
                }
                return items[i];
            }
            public void Dispose() { }
        }

        static void TestPollerGenerationAndSmoothKind()
        {
            var received = new List<Tuple<long, Problem, ServerKind>>();
            var done = new ManualResetEventSlim(false);
            var src = new SequenceSource(new[]
            {
                new PollResult(new Snapshot { State = "idle", Model = "m1" }, 10, ServerKind.Cli),
                new PollResult(Snapshot.Fail(Problem.Unreachable, "miss1"), 10, ServerKind.Unknown),
                new PollResult(Snapshot.Fail(Problem.Unreachable, "miss2"), 10, ServerKind.Unknown),
                new PollResult(Snapshot.Fail(Problem.Unreachable, "miss3"), 10, ServerKind.Unknown)
            });

            using (var poller = Poller.CreateDetailed(
                delegate(Action a) { a(); },
                delegate(long gen, Snapshot s, ServerKind k)
                {
                    lock (received)
                    {
                        received.Add(Tuple.Create(gen, s.Problem, k));
                        if (received.Count >= 4) done.Set();
                    }
                }))
            {
                long g1 = poller.Configure(src);
                Assert(g1 > 0, "Configure must return positive generation");
                poller.Start();
                Assert(done.Wait(2000), "Poller did not deliver 4 ticks");

                // Configure(null) must idle cleanly with strictly higher generation.
                long g2 = poller.Configure(null);
                Assert(g2 > g1, "second Configure must increment generation");
                Thread.Sleep(40);
            }

            Assert(received[0].Item2 == Problem.None && received[0].Item3 == ServerKind.Cli, "tick 0 must be Cli");
            Assert(received[1].Item2 == Problem.None && received[1].Item3 == ServerKind.Cli, "tick 1 smooth must preserve lastGoodKind Cli");
            Assert(received[2].Item2 == Problem.None && received[2].Item3 == ServerKind.Cli, "tick 2 smooth must preserve lastGoodKind Cli");
            Assert(received[3].Item2 == Problem.Unreachable && received[3].Item3 == ServerKind.Unknown, "tick 3 must surface Unreachable");
        }

        class FakeDiscoveryProbe : IInstanceProbe
        {
            readonly string slowId;
            readonly int slowDelayMs;
            public readonly List<string> ProbedIds = new List<string>();
            public readonly List<Tuple<string, int>> Timeouts = new List<Tuple<string, int>>();

            public FakeDiscoveryProbe(string slowId, int slowDelayMs)
            {
                this.slowId = slowId;
                this.slowDelayMs = slowDelayMs;
            }

            public InstanceProbeResult Probe(InstanceDescriptor descriptor, int timeoutMs, CancellationToken ct)
            {
                lock (ProbedIds)
                {
                    ProbedIds.Add(descriptor.Id);
                    Timeouts.Add(Tuple.Create(descriptor.Id, timeoutMs));
                }
                if (descriptor.Id == slowId)
                {
                    ct.WaitHandle.WaitOne(slowDelayMs);
                    ct.ThrowIfCancellationRequested();
                }
                return new InstanceProbeResult(new Snapshot { State = "idle", Model = descriptor.Id }, ServerKind.Cli, false);
            }
        }

        static void TestDiscoveryPollerBehavior()
        {
            var fastLocal = BuiltInInstances.App;
            var selectedSkip = BuiltInInstances.Launch;
            var slowRemote = new InstanceDescriptor("custom:remote", InstanceOrigin.Custom, "Remote", new ConnectionTarget("https://192.0.2.10:8443", ""));
            var fakeProbe = new FakeDiscoveryProbe("custom:remote", 200);

            var fastSeen = new ManualResetEventSlim(false);
            var roundDone = new ManualResetEventSlim(false);
            var results = new List<Tuple<long, string>>();
            long completedGen = -1;

            using (var scanner = new InstanceDiscoveryPoller(
                fakeProbe,
                delegate(Action a) { a(); },
                delegate(long gen, string id, InstanceProbeResult r)
                {
                    lock (results) results.Add(Tuple.Create(gen, id));
                    if (id == fastLocal.Id) fastSeen.Set();
                },
                delegate(long gen)
                {
                    completedGen = gen;
                    roundDone.Set();
                },
                60000, 4, 800, 1500))
            {
                long gen1 = scanner.UpdateTargets(new[] { fastLocal, selectedSkip, slowRemote }, selectedSkip.Id);
                scanner.Start();

                // Fast local result arrives well before slow remote finishes.
                Assert(fastSeen.Wait(1500), "fast local target was blocked");
                Assert(roundDone.Wait(2000), "onScanRoundCompleted never fired");
                Assert(completedGen == gen1, "round completion generation mismatch: " + completedGen + " vs " + gen1);
            }

            lock (fakeProbe.ProbedIds)
            {
                Assert(!fakeProbe.ProbedIds.Contains(selectedSkip.Id), "selectedInstanceId must be excluded from discovery scan");
                Assert(fakeProbe.ProbedIds.Contains(fastLocal.Id) && fakeProbe.ProbedIds.Contains(slowRemote.Id), "both non-selected targets must be probed");
            }
            lock (fakeProbe.Timeouts)
            {
                for (int i = 0; i < fakeProbe.Timeouts.Count; i++)
                {
                    if (fakeProbe.Timeouts[i].Item1 == fastLocal.Id) Assert(fakeProbe.Timeouts[i].Item2 == 800, "local timeout must be 800ms");
                    if (fakeProbe.Timeouts[i].Item1 == slowRemote.Id) Assert(fakeProbe.Timeouts[i].Item2 == 1500, "remote timeout must be 1500ms");
                }
            }
        }
    }
}
