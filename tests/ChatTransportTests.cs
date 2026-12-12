using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using StrataTray.Domain;
using StrataTray.Domain.Chat;
using StrataTray.Infra;
using StrataTray.Infra.Chat;

namespace StrataTray.Tests
{
    static class ChatTransportTests
    {
        const string Key = "sk-test-SECRET";
        const string Hello = "{\"model\":\"old\",\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}],\"stream\":true}";
        const string Picture = "{\"model\":\"old\",\"messages\":[{\"role\":\"user\",\"content\":[{\"type\":\"text\",\"text\":\"hi\"},{\"type\":\"image_url\",\"image_url\":{\"url\":\"data:image/png;base64,AAAA\"}}]}]}";

        public static void RunAll(Action<string, Action> run)
        {
            run("ChatIdentity_Stable", TestIdentity);
            run("ChatTransport_StreamsChunks", TestStreams);
            run("ChatTransport_AbortReachesServer", TestAbort);
            run("ChatTransport_DisposeAbortsRunning", TestDispose);
            run("ChatTransport_FailureKinds", TestFailureKinds);
            run("ChatTransport_BrokenOffAnswers", TestBrokenOff);
            run("ChatTransport_AnswerThatIsNotAStream", TestNotAStream);
            run("ChatTransport_SlowServerIsNotCut", TestSlow);
            run("ChatTransport_ConnectTimeout", TestConnectTimeout);
            run("ChatTransport_NoLeak", TestNoLeak);
            run("ChatTransport_CertRejected", TestCertificate);
            run("ChatTransport_OwnConnections", TestOwnConnections);
            run("ChatTransport_SizeLimits", TestSizeLimits);
            run("ChatTransport_RewritesBody", TestRewrite);
            run("ChatTransport_RewritesBigPicture", TestBigPicture);
            run("ChatTransport_ChecksModelAndImages", TestModelAndImages);
            run("ChatInfo_ByKind", TestInfoByKind);
            run("ChatInfo_AppModelHold", TestAppHold);
            run("ChatLog_Rotation", TestLog);
        }

        static void Assert(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }

        class Listener : IChatListener
        {
            public readonly StringBuilder Text = new StringBuilder();
            public readonly List<string> Order = new List<string>();
            public readonly List<long> Times = new List<long>();
            public readonly ManualResetEvent Done = new ManualResetEvent(false), First = new ManualResetEvent(false);
            public ChatProblem Problem;
            readonly Stopwatch clock = Stopwatch.StartNew();

            public void Head(int status, string contentType) { Order.Add("head " + status + " " + contentType); }
            public void Data(byte[] bytes)
            {
                Order.Add("data");
                Times.Add(clock.ElapsedMilliseconds);
                Text.Append(Encoding.UTF8.GetString(bytes));
                First.Set();
            }
            public void End() { Order.Add("end"); Done.Set(); }
            public void Fail(ChatProblem problem) { Order.Add("fail"); Problem = problem; Done.Set(); }
        }

        class FixedInfo : IChatServerInfo
        {
            readonly ChatServerState state;
            public FixedInfo(ServerKind kind, string model = "new-model", bool? images = null, bool missing = false)
            {
                state = new ChatServerState(kind, model, "", images, missing);
            }
            public ChatServerState Read(CancellationToken ct) { return state; }
        }

        static HttpChatTransport Transport(string baseUrl, IChatServerInfo info = null, string key = "", TlsPin pin = null, ChatLog log = null, int connectMs = 15000)
        {
            return new HttpChatTransport("custom:t", new ConnectionTarget(baseUrl, key, pin), info ?? new FixedInfo(ServerKind.Cli), log, connectMs);
        }

        static Listener Exchange(HttpChatTransport transport, string body = Hello, int waitMs = 10000)
        {
            var l = new Listener();
            using (transport)
            {
                transport.Send(body, l);
                Assert(l.Done.WaitOne(waitMs), "the call did not finish");
            }
            return l;
        }

        static void Answer(ChatTestRequest r, Stream s, Socket k)
        {
            ChatTestServer.StartEvents(s);
            ChatTestServer.Event(s, "{\"choices\":[]}");
            ChatTestServer.EndEvents(s);
        }

        static void TestIdentity()
        {
            string a = ChatIdentity.HostFor("custom:1");
            Assert(a == ChatIdentity.HostFor("custom:1"), "same ID must give the same name");
            Assert(a != ChatIdentity.HostFor("custom:2"), "another ID must give another name");
            Assert(System.Text.RegularExpressions.Regex.IsMatch(a, @"^i-[0-9a-f]{16}\.stratatray\.invalid$"), "name must be what adapter.js accepts: " + a);
            Assert(ChatIdentity.HostFor("abc") == "i-ba7816bf8f01cfea.stratatray.invalid", "the name must not change between versions");
        }

        static void TestStreams()
        {
            using (var server = new ChatTestServer(delegate(ChatTestRequest r, Stream s, Socket k)
            {
                ChatTestServer.StartEvents(s);
                for (int i = 0; i < 5; i++) { ChatTestServer.Event(s, "w" + i); Thread.Sleep(150); }
                ChatTestServer.EndEvents(s);
            }))
            {
                var l = Exchange(Transport(server.BaseUrl));
                Assert(l.Problem == null && l.Order[0] == "head 200 text/event-stream" && l.Order[l.Order.Count - 1] == "end", "order: " + string.Join(",", l.Order));
                Assert(l.Text.ToString() == "data: w0\n\ndata: w1\n\ndata: w2\n\ndata: w3\n\ndata: w4\n\ndata: [DONE]\n\n", "bytes must arrive as sent: " + l.Text);
                Assert(l.Times.Count >= 5 && l.Times[l.Times.Count - 1] - l.Times[0] >= 450, "pieces must come as they are made, not at the end");
                var sent = server.Copy()[0];
                Assert(sent.Method == "POST" && sent.Path == "/v1/chat/completions", "wrong request: " + sent.Method + " " + sent.Path);
            }
        }

        static Action<ChatTestRequest, Stream, Socket> Endless(ManualResetEvent gone)
        {
            return delegate(ChatTestRequest r, Stream s, Socket k)
            {
                ChatTestServer.StartEvents(s);
                try { for (int i = 0; i < 400; i++) { ChatTestServer.Event(s, "w"); Thread.Sleep(25); } }
                catch { gone.Set(); }
            };
        }

        static void TestAbort()
        {
            var gone = new ManualResetEvent(false);
            using (var server = new ChatTestServer(Endless(gone)))
            using (var t = Transport(server.BaseUrl))
            {
                var l = new Listener();
                var call = t.Send(Hello, l);
                Assert(l.First.WaitOne(5000), "no answer");
                call.Abort();
                Assert(gone.WaitOne(5000), "the server must see the connection close");
                Assert(!l.Done.WaitOne(300), "an aborted call reports neither an end nor a failure");
            }
        }

        static void TestDispose()
        {
            var gone = new ManualResetEvent(false);
            using (var server = new ChatTestServer(Endless(gone)))
            {
                var t = Transport(server.BaseUrl);
                var l = new Listener();
                t.Send(Hello, l);
                Assert(l.First.WaitOne(5000), "no answer");
                t.Dispose();
                Assert(gone.WaitOne(5000), "dispose must close the connection");
                bool refused = false;
                try { t.Send(Hello, l); } catch (ObjectDisposedException) { refused = true; }
                Assert(refused, "a disposed transport must refuse to send");
            }
        }

        static void TestFailureKinds()
        {
            var cases = new Dictionary<int, ChatFailure>
            {
                { 302, ChatFailure.Unexpected }, { 400, ChatFailure.Unexpected }, { 401, ChatFailure.KeyRejected }, { 403, ChatFailure.Forbidden },
                { 404, ChatFailure.NotFound }, { 409, ChatFailure.NoModel }, { 413, ChatFailure.TooLarge }, { 429, ChatFailure.Unexpected },
                { 500, ChatFailure.ServerError }, { 502, ChatFailure.GatewayDown }, { 503, ChatFailure.GatewayDown }, { 504, ChatFailure.GatewayDown }
            };
            foreach (var c in cases)
            {
                int status = c.Key;
                using (var server = new ChatTestServer(delegate(ChatTestRequest r, Stream s, Socket k)
                {
                    ChatTestServer.Reply(s, status, "{\"error\":{\"message\":\"because\"}}", "Location: /elsewhere\r\nWWW-Authenticate: Bearer\r\n");
                }))
                {
                    var l = Exchange(Transport(server.BaseUrl));
                    Assert(l.Problem != null && l.Problem.Failure == c.Value, status + " gave " + (l.Problem == null ? "no failure" : l.Problem.Failure.ToString()));
                    Assert(l.Problem.Status == status && l.Problem.ServerText == "because" && l.Problem.Kind == ServerKind.Cli, "details lost for " + status);
                    Assert(l.Order.Count == 1, "a refusal must not start an answer");
                    Assert(server.Copy().Length == 1, "a refused request must not be sent again");
                }
            }
            Assert(HttpChatTransport.FailureFor(404, "model_not_found", "model") == ChatFailure.NoModel, "App: a model that is not loaded");
            Assert(HttpChatTransport.FailureFor(400, "", "model") == ChatFailure.NoModel, "App: no loaded model has that name");

            var closed = new TcpListener(IPAddress.Loopback, 0);
            closed.Start();
            int port = ((IPEndPoint)closed.LocalEndpoint).Port;
            closed.Stop();
            Assert(Exchange(Transport("http://127.0.0.1:" + port)).Problem.Failure == ChatFailure.Unreachable, "nobody listens");
            Assert(Exchange(Transport("")).Problem.Failure == ChatFailure.NoTarget, "no address");
        }

        static void TestBrokenOff()
        {
            // cut inside chunked framing, reset by the peer, and a close-marked answer that never said [DONE]
            var endings = new Action<Stream, Socket>[]
            {
                delegate(Stream s, Socket k) { },
                delegate(Stream s, Socket k) { Thread.Sleep(200); ChatTestServer.Reset(k); }
            };
            foreach (var ending in endings)
            {
                var end = ending;
                using (var server = new ChatTestServer(delegate(ChatTestRequest r, Stream s, Socket k)
                {
                    ChatTestServer.StartEvents(s);
                    ChatTestServer.Event(s, "w0");
                    end(s, k);
                }))
                {
                    var l = Exchange(Transport(server.BaseUrl));
                    Assert(l.Problem != null && l.Problem.Failure == ChatFailure.Interrupted, "must be Interrupted");
                    Assert(l.Text.ToString().Contains("w0"), "what came before must have been delivered");
                }
            }
            foreach (bool done in new[] { false, true })
            {
                bool finish = done;
                using (var server = new ChatTestServer(delegate(ChatTestRequest r, Stream s, Socket k)
                {
                    ChatTestServer.Write(s, "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nConnection: close\r\n\r\ndata: w0\n\n");
                    if (finish) ChatTestServer.Write(s, "data: [DONE]\n\n");
                }))
                {
                    var l = Exchange(Transport(server.BaseUrl));
                    Assert((l.Problem == null) == finish, "close-marked answer, [DONE]=" + finish);
                }
            }
        }

        static void TestNotAStream()
        {
            foreach (string type in new[] { "text/html", "application/json" })
                using (var server = new ChatTestServer(delegate(ChatTestRequest r, Stream s, Socket k)
                {
                    ChatTestServer.Write(s, "HTTP/1.1 200 OK\r\nContent-Type: " + type + "\r\nContent-Length: 5\r\nConnection: close\r\n\r\nlogin");
                }))
                {
                    var l = Exchange(Transport(server.BaseUrl));
                    Assert(l.Problem != null && l.Problem.Failure == ChatFailure.Unexpected && l.Order.Count == 1, type + " must not become an empty answer");
                }
        }

        static void TestSlow()
        {
            using (var server = new ChatTestServer(delegate(ChatTestRequest r, Stream s, Socket k) { Thread.Sleep(1500); Answer(r, s, k); }))
                Assert(Exchange(Transport(server.BaseUrl, null, "", null, null, 400)).Problem == null, "the connect limit must not cut a slow answer");
        }

        static void TestConnectTimeout()
        {
            // accepts the TCP connection but never speaks TLS
            var mute = new TcpListener(IPAddress.Loopback, 0);
            mute.Start();
            try
            {
                var clock = Stopwatch.StartNew();
                var l = Exchange(Transport("https://127.0.0.1:" + ((IPEndPoint)mute.LocalEndpoint).Port, null, "", null, null, 500));
                Assert(l.Problem.Failure == ChatFailure.Unreachable && clock.ElapsedMilliseconds < 5000, "connecting must be limited");
            }
            finally { mute.Stop(); }
        }

        static void TestNoLeak()
        {
            string dir = Path.Combine(Path.GetTempPath(), "StrataTray.chattest." + Guid.NewGuid().ToString("N"));
            string path = Path.Combine(dir, "chat.log");
            try
            {
                using (var server = new ChatTestServer(delegate(ChatTestRequest r, Stream s, Socket k)
                {
                    string host = r.Head.Substring(r.Head.IndexOf("Host: ") + 6).Split('\r')[0];
                    ChatTestServer.Reply(s, 500, "{\"error\":{\"message\":\"key " + Key + " at http://" + host + "/v1 (" + host + ")\"}}", "Set-Cookie: a=b\r\n");
                }))
                {
                    var t = Transport(server.BaseUrl, null, Key, null, new ChatLog(path));
                    var l = new Listener();
                    for (int i = 0; i < 2; i++) { l = new Listener(); t.Send(Hello, l); Assert(l.Done.WaitOne(5000), "no end"); }
                    t.Dispose();
                    foreach (var r in server.Copy())
                    {
                        Assert(r.Head.Contains("\r\nAuthorization: Bearer " + Key + "\r\n"), "the key goes in Authorization");
                        foreach (string name in new[] { "Origin", "Referer", "Cookie", "X-Api-Key", "User-Agent" })
                            Assert(!r.HasHeader(name), name + " must not be sent");
                        Assert(!r.Text.Contains(Key) && !r.Path.Contains(Key), "the key must be nowhere else");
                    }
                    string port = server.BaseUrl.Substring(server.BaseUrl.LastIndexOf(':') + 1);
                    Assert(!l.Problem.ServerText.Contains(Key) && !l.Problem.ServerText.Contains("127.0.0.1") && !l.Problem.ServerText.Contains(port),
                        "server text must be scrubbed: " + l.Problem.ServerText);
                    string log = File.ReadAllText(path);
                    Assert(log.Contains("custom:t Cli status=500") && log.Contains("ServerError"), "log line missing: " + log);
                    Assert(!log.Contains(Key) && !log.Contains("127.0.0.1") && !log.Contains(port) && !log.Contains("hi"), "log must hold no secret: " + log);
                }
                using (var plain = new ChatTestServer(Answer))
                {
                    Exchange(Transport(plain.BaseUrl));
                    Assert(!plain.Copy()[0].HasHeader("Authorization"), "no key, no Authorization");
                }
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        static void TestCertificate()
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            using (var cert = ChatTestServer.SelfSigned())
            using (var server = new ChatTestServer(Answer, cert))
            {
                string authority = ConnectionTarget.AuthorityOf(server.BaseUrl), right = CertTrust.Fingerprint(cert);
                string wrong = right.Substring(0, right.Length - 2) + (right.EndsWith("00") ? "01" : "00");
                foreach (var pin in new[] { TlsPin.None, new TlsPin(authority, wrong), new TlsPin("127.0.0.1:1", right) })
                {
                    var l = Exchange(Transport(server.BaseUrl, null, Key, pin));
                    Assert(l.Problem != null && l.Problem.Failure == ChatFailure.Certificate, "must be refused, was " + (l.Problem == null ? "accepted" : l.Problem.Failure.ToString()));
                }
                Assert(server.Copy().Length == 0, "nothing may reach a server whose certificate is refused");
                Assert(Exchange(Transport(server.BaseUrl, null, Key, new TlsPin(authority, right))).Problem == null, "the right pin must pass");
                Assert(server.Copy().Length == 1, "one request");
                // A connection that a right pin opened must not be reused under a wrong one.
                Assert(Exchange(Transport(server.BaseUrl, null, Key, new TlsPin(authority, wrong))).Problem.Failure == ChatFailure.Certificate, "wrong pin after a right one");
                Assert(server.Copy().Length == 1, "still one request");
            }
        }

        // Keeps its connection open after an answer, so a client that reuses connections would skip the certificate check.
        static void TestOwnConnections()
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            using (var cert = ChatTestServer.SelfSigned())
            using (var server = new ChatTestServer(delegate(ChatTestRequest r, Stream s, Socket k)
            {
                string body = "data: [DONE]\n\n";
                ChatTestServer.Write(s, "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nContent-Length: " + body.Length + "\r\nConnection: keep-alive\r\n\r\n" + body);
                Thread.Sleep(3000);
            }, cert))
            {
                string authority = ConnectionTarget.AuthorityOf(server.BaseUrl), right = CertTrust.Fingerprint(cert);
                Assert(Exchange(Transport(server.BaseUrl, null, "", new TlsPin(authority, right))).Problem == null, "right pin");
                var l = Exchange(Transport(server.BaseUrl, null, "", TlsPin.None), Hello, 2000);
                Assert(l.Problem != null && l.Problem.Failure == ChatFailure.Certificate, "each request must check the certificate on its own connection");
            }
        }

        static string BodyOf(long bytes)
        {
            string head = "{\"model\":\"m\",\"messages\":[{\"role\":\"user\",\"content\":\"", tail = "\"}]}";
            return head + new string('a', (int)bytes - head.Length - tail.Length) + tail;
        }

        static void TestSizeLimits()
        {
            using (var server = new ChatTestServer(Answer))
            {
                foreach (var kind in new[] { ServerKind.App, ServerKind.Unknown, ServerKind.Cli, ServerKind.Legacy })
                {
                    long limit = kind == ServerKind.App || kind == ServerKind.Unknown ? HttpChatTransport.AppLimit : HttpChatTransport.OtherLimit;
                    int before = server.Copy().Length;
                    Assert(Exchange(Transport(server.BaseUrl, new FixedInfo(kind, "m")), BodyOf(limit), 60000).Problem == null, kind + ": at the limit must pass");
                    Assert(server.Copy().Length == before + 1 && server.Copy()[before].Body.Length == limit, kind + ": whole body must arrive");
                    var over = Exchange(Transport(server.BaseUrl, new FixedInfo(kind, "m")), BodyOf(limit + 1), 60000).Problem;
                    Assert(over != null && over.Failure == ChatFailure.TooLarge && over.Size == limit + 1 && over.Limit == limit, kind + ": over the limit must be refused");
                    Assert(server.Copy().Length == before + 1, kind + ": a refused body must not be sent");
                }
            }
        }

        static void TestRewrite()
        {
            string body = "{\"model\":\"old\",\"stream\":true,\"temperature\":0.7,\"top_k\":40,\"seed\":9007199254740991,\"strata_mcp\":true,"
                + "\"messages\":[{\"role\":\"user\",\"content\":\"한글 <b>&'\\\" \\\\ 😀\\n줄\"},{\"role\":\"assistant\",\"content\":null,\"x\":[[1,{\"y\":false}]]}]}";
            Func<string, object> parse = delegate(string s) { return new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(s); };
            using (var server = new ChatTestServer(Answer))
            {
                Exchange(Transport(server.BaseUrl, new FixedInfo(ServerKind.Cli, "new-model")), body);
                Exchange(Transport(server.BaseUrl, new FixedInfo(ServerKind.Cli, "")), body);
                var sent = server.Copy();
                for (int i = 0; i < 2; i++)
                {
                    var want = (Dictionary<string, object>)parse(body);
                    want.Remove("strata_mcp");
                    if (i == 0) want["model"] = "new-model";
                    var js = new JavaScriptSerializer();
                    Assert(js.Serialize(parse(sent[i].Text)) == js.Serialize(want), "body " + i + ": " + sent[i].Text);
                    Assert(!sent[i].Text.Contains("strata_mcp"), "strata_mcp must go");
                    Assert(sent[i].Text.Contains("\"seed\":9007199254740991") && sent[i].Text.Contains("\"temperature\":0.7") && sent[i].Text.Contains("한글"), "values must keep their form: " + sent[i].Text);
                }
                Assert(Exchange(Transport(server.BaseUrl), "not json").Problem.Failure == ChatFailure.Unexpected, "a body that is not JSON");
                Assert(Exchange(Transport(server.BaseUrl), "[1]").Problem.Failure == ChatFailure.Unexpected, "a body that is not an object");
                Assert(server.Copy().Length == 2, "bad bodies must not be sent");
            }
        }

        static void TestBigPicture()
        {
            var noise = new byte[8800000];
            new Random(1).NextBytes(noise);
            string body = Picture.Replace("AAAA", Convert.ToBase64String(noise));
            using (var server = new ChatTestServer(Answer))
            {
                var t = Transport(server.BaseUrl, new FixedInfo(ServerKind.App, "m", true));
                var clock = Stopwatch.StartNew();
                var l = new Listener();
                t.Send(body, l);
                long blocked = clock.ElapsedMilliseconds;
                Assert(l.Done.WaitOne(60000) && l.Problem == null, "a big picture must get through");
                t.Dispose();
                Assert(blocked < 100, "Send must not hold the calling thread (" + blocked + " ms)");
                Assert(server.Copy()[0].Text.Contains(Convert.ToBase64String(noise)), "the picture must arrive unchanged");
                Console.WriteLine("    " + body.Length / 1048576 + " MiB picture: Send " + blocked + " ms, whole call " + clock.ElapsedMilliseconds + " ms");
            }
        }

        static void TestModelAndImages()
        {
            using (var server = new ChatTestServer(Answer))
            {
                Assert(Exchange(Transport(server.BaseUrl, new FixedInfo(ServerKind.App, "", null, true))).Problem.Failure == ChatFailure.NoModel, "no model");
                Assert(Exchange(Transport(server.BaseUrl, new FixedInfo(ServerKind.App, "m", false)), Picture).Problem.Failure == ChatFailure.NoImages, "no pictures");
                Assert(server.Copy().Length == 0, "neither may be sent");
                Assert(Exchange(Transport(server.BaseUrl, new FixedInfo(ServerKind.App, "m", false))).Problem == null, "text goes to a text model");
                Assert(Exchange(Transport(server.BaseUrl, new FixedInfo(ServerKind.App, "m", null)), Picture).Problem == null, "unknown means try");
                Assert(Exchange(Transport(server.BaseUrl, new FixedInfo(ServerKind.App, "m", true)), Picture).Problem == null, "pictures");
            }
        }

        static ChatServerState Read(ServerKind kind, Dictionary<string, string> pages)
        {
            using (var server = new ChatTestServer(delegate(ChatTestRequest r, Stream s, Socket k)
            {
                string page;
                ChatTestServer.Reply(s, pages.TryGetValue(r.Path, out page) ? 200 : 403, page ?? "{}");
            }))
            {
                var state = new StrataChatInfo(new ConnectionTarget(server.BaseUrl, ""), delegate { return kind; }).Read(CancellationToken.None);
                foreach (var r in server.Copy()) Assert(r.Method == "GET", "information is only read");
                return state;
            }
        }

        static Dictionary<string, string> Page(string path, string json) { return new Dictionary<string, string> { { path, json } }; }

        static void TestInfoByKind()
        {
            foreach (var kind in new[] { ServerKind.Cli, ServerKind.Legacy })
            {
                var s = Read(kind, Page("/health", "{\"model\":\"m\",\"family\":\"hy4\",\"images\":true}"));
                Assert(s.Kind == kind && s.Model == "m" && s.Family == "hy4" && s.Images == true && !s.ModelMissing, kind + " health");
                s = Read(kind, Page("/health", "{\"model\":\"m\",\"images\":false}"));
                Assert(!s.AcceptsImages, kind + " says no pictures");
                s = Read(kind, Page("/health", "{\"model\":\"m\"}"));
                Assert(s.Images == null && s.AcceptsImages, kind + " without the field must be taken as able");
                Assert(Read(kind, Page("/health", "{\"status\":\"ok\"}")).ModelMissing, kind + " without a model");
                s = Read(kind, new Dictionary<string, string>());
                Assert(s.Kind == kind && s.Model == "" && !s.ModelMissing && s.AcceptsImages, kind + " that does not tell");
            }

            var app = Read(ServerKind.App, Page("/api/native", "{\"defaultId\":\"a\",\"instances\":[{\"id\":\"a\",\"model\":\"m\",\"apiModelId\":\"m--2\",\"status\":\"ready\",\"vision\":false}]}"));
            Assert(app.Kind == ServerKind.App && app.Model == "m--2" && app.Images == false, "App: the API name and the running model's vision");
            app = Read(ServerKind.App, Page("/api/native", "{\"instances\":[{\"id\":\"a\",\"model\":\"m\",\"status\":\"ready\"}],\"installed\":{\"models\":[{\"model\":\"m\",\"images\":true,\"visionEnabled\":false}]}}"));
            Assert(app.Model == "m" && app.Images == false, "App: older answer, the installed entry decides");
            app = Read(ServerKind.App, Page("/api/native", "{\"instances\":[{\"id\":\"a\",\"model\":\"m\",\"status\":\"ready\"}],\"installed\":{\"models\":[{\"model\":\"m\",\"images\":true}]}}"));
            Assert(app.Images == null, "App: not told");
            Assert(Read(ServerKind.App, Page("/api/native", "{\"instances\":[]}")).ModelMissing, "App: nothing loaded");
            Assert(Read(ServerKind.App, Page("/api/native", "{\"instances\":[{\"id\":\"a\",\"model\":\"m\",\"status\":\"loading\"}]}")).ModelMissing, "App: loading is not ready");

            foreach (var kind in new[] { ServerKind.App, ServerKind.Cli, ServerKind.Unknown })
            {
                foreach (var c in new Dictionary<int, ChatFailure> { { 401, ChatFailure.KeyRejected }, { 403, ChatFailure.None }, { 404, ChatFailure.None },
                    { 500, ChatFailure.None }, { 502, ChatFailure.GatewayDown }, { 503, ChatFailure.GatewayDown } })
                    using (var server = new ChatTestServer(delegate(ChatTestRequest r, Stream s, Socket k) { ChatTestServer.Reply(s, c.Key, "{}"); }))
                    {
                        var f = new StrataChatInfo(new ConnectionTarget(server.BaseUrl, ""), delegate { return kind; }).Read(CancellationToken.None).Failure;
                        Assert(f == c.Value, kind + " " + c.Key + " gave " + f);
                    }
                var off = new TcpListener(IPAddress.Loopback, 0);
                off.Start();
                int port = ((IPEndPoint)off.LocalEndpoint).Port;
                off.Stop();
                Assert(new StrataChatInfo(new ConnectionTarget("http://127.0.0.1:" + port, ""), delegate { return kind; }, 1000).Read(CancellationToken.None).Failure
                    == ChatFailure.Unreachable, kind + " that is off");
            }
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            using (var cert = ChatTestServer.SelfSigned())
            using (var server = new ChatTestServer(Answer, cert))
                Assert(new StrataChatInfo(new ConnectionTarget(server.BaseUrl, Key), delegate { return ServerKind.Cli; }).Read(CancellationToken.None).Failure
                    == ChatFailure.Certificate && server.Copy().Length == 0, "an untrusted certificate, and no request");
            Assert(Read(ServerKind.App, Page("/api/native", "{\"instances\":[]}")).Failure == ChatFailure.NoModel, "no model is a reason too");

            var proxied = Read(ServerKind.App, Page("/v1/models", "{\"data\":[{\"id\":\"v\"}]}"));
            Assert(proxied.Kind == ServerKind.Unknown && proxied.Model == "v" && proxied.Images == null, "App behind a proxy that only passes /v1");
            Assert(Read(ServerKind.Unknown, Page("/v1/models", "{\"data\":[{\"id\":\"first\"},{\"id\":\"second\"}]}")).Model == "first", "unknown kind");
            Assert(Read(ServerKind.Unknown, Page("/v1/models", "{\"data\":[]}")).ModelMissing, "unknown kind, no model");
        }

        static void TestAppHold()
        {
            string a = "{\"id\":\"a\",\"apiModelId\":\"A\",\"status\":\"ready\"}", b = "{\"id\":\"b\",\"apiModelId\":\"B\",\"status\":\"ready\",\"phase\":\"generating\"}";
            string c = "{\"id\":\"c\",\"apiModelId\":\"C\",\"status\":\"ready\"}", loading = "{\"id\":\"l\",\"apiModelId\":\"L\",\"status\":\"loading\"}";
            string json = "";
            using (var server = new ChatTestServer(delegate(ChatTestRequest r, Stream s, Socket k) { ChatTestServer.Reply(s, 200, json); }))
            {
                var info = new StrataChatInfo(new ConnectionTarget(server.BaseUrl, ""), delegate { return ServerKind.App; });
                Func<string, string, string> next = delegate(string defaultId, string list)
                {
                    json = "{\"defaultId\":\"" + defaultId + "\",\"instances\":[" + list + "]}";
                    return info.Read(CancellationToken.None).Model;
                };
                Assert(next("a", b + "," + a) == "A", "starts with the default, not the busy one");
                Assert(next("b", b + "," + a) == "A", "keeps the held one when another is busy and became the default");
                Assert(next("c", b + "," + loading + "," + c) == "C", "held one gone: the default");
                Assert(next("l", loading + "," + b) == "B", "default not ready: one that is");
                Assert(next("l", loading) == "", "nothing ready: none");
            }
        }

        static void TestLog()
        {
            string dir = Path.Combine(Path.GetTempPath(), "StrataTray.chattest." + Guid.NewGuid().ToString("N"));
            try
            {
                string path = Path.Combine(dir, "sub", "chat.log");
                var log = new ChatLog(path, 2000);
                for (int i = 0; i < 100; i++) log.Request("custom:" + i, ServerKind.App, 200, i, i, i, "done");
                Assert(new FileInfo(path).Length <= 2000 && new FileInfo(path + ".1").Length <= 2000, "both files must stay within the limit");
                Assert(Directory.GetFiles(Path.GetDirectoryName(path)).Length == 2, "only one earlier file is kept");
                Assert(File.ReadAllText(path).Contains("custom:99 "), "the newest line must be there");
                log.Surface("custom:x\r\nforged line", "E");
                Assert(!File.ReadAllText(path).Contains("\nforged"), "a value must not start a new line");
                new ChatLog(Path.Combine(dir, "sub", "chat.log", "impossible")).Surface("x", "y");   // must not throw
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }
    }
}
