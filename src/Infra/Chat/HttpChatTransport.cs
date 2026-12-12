using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using StrataTray.Domain;
using StrataTray.Domain.Chat;

namespace StrataTray.Infra.Chat
{
    // The only chat code that holds the key and the pin. Sends one bound instance's /v1/chat/completions and nothing else:
    // the page decides neither the address nor the headers. Every request has its own connection, apart from the monitor's polling.
    class HttpChatTransport : IChatTransport
    {
        public const long AppLimit = 12L * 1024 * 1024;
        public const long OtherLimit = 32L * 1024 * 1024;

        readonly object gate = new object();
        readonly List<Call> running = new List<Call>();
        readonly string instanceId;
        readonly ConnectionTarget target;
        readonly IChatServerInfo info;
        readonly ChatLog log;
        readonly int connectTimeoutMs;
        bool disposed;

        public HttpChatTransport(string instanceId, ConnectionTarget target, IChatServerInfo info, ChatLog log, int connectTimeoutMs = 15000)
        {
            this.instanceId = instanceId ?? "";
            this.target = target ?? new ConnectionTarget("", "");
            this.info = info;
            this.log = log;
            this.connectTimeoutMs = connectTimeoutMs;
        }

        public IChatCall Send(string body, IChatListener listener)
        {
            var call = new Call(this, body ?? "", listener);
            lock (gate)
            {
                if (disposed) throw new ObjectDisposedException("HttpChatTransport");
                running.Add(call);
            }
            new Thread(call.Run) { IsBackground = true, Name = "StrataTray.Chat" }.Start();
            return call;
        }

        public void Dispose()
        {
            Call[] left;
            lock (gate)
            {
                disposed = true;
                left = running.ToArray();
            }
            foreach (var call in left) call.Abort();
        }

        void Finished(Call call)
        {
            lock (gate) running.Remove(call);
        }

        internal static long LimitFor(ServerKind kind)
        {
            return kind == ServerKind.Cli || kind == ServerKind.Legacy ? OtherLimit : AppLimit;
        }

        internal static ChatFailure FailureFor(int status, string errorCode, string errorParam)
        {
            if (errorCode == "model_not_found" || (status == 400 && errorParam == "model")) return ChatFailure.NoModel;
            switch (status)
            {
                case 401: return ChatFailure.KeyRejected;
                case 403: return ChatFailure.Forbidden;
                case 404: return ChatFailure.NotFound;
                case 409: return ChatFailure.NoModel;
                case 413: return ChatFailure.TooLarge;
                case 502:
                case 503:
                case 504: return ChatFailure.GatewayDown;
                default: return status >= 500 ? ChatFailure.ServerError : ChatFailure.Unexpected;
            }
        }

        class Call : IChatCall
        {
            readonly HttpChatTransport owner;
            readonly IChatListener listener;
            readonly CancellationTokenSource cancel = new CancellationTokenSource();
            readonly Stopwatch clock = Stopwatch.StartNew();
            string body;
            volatile HttpWebRequest request;
            volatile bool aborted;
            volatile bool certRejected;
            ServerKind kind = ServerKind.Unknown;
            int status;
            long sent, received;

            public Call(HttpChatTransport owner, string body, IChatListener listener)
            {
                this.owner = owner;
                this.body = body;
                this.listener = listener;
            }

            public void Abort()
            {
                aborted = true;
                try { cancel.Cancel(); } catch { }
                var r = request;
                if (r != null) try { r.Abort(); } catch { }
            }

            public void Run()
            {
                ChatProblem problem;
                try { problem = Exchange(); }
                catch (OperationCanceledException) { problem = null; aborted = true; }
                catch (Exception) { problem = Problem(status == 0 ? ChatFailure.Unreachable : ChatFailure.Interrupted); }

                owner.Finished(this);
                string outcome = aborted ? "aborted" : problem == null ? "done" : problem.Failure.ToString();
                if (owner.log != null) owner.log.Request(owner.instanceId, kind, status, clock.ElapsedMilliseconds, sent, received, outcome);
                if (aborted) return;
                try { if (problem == null) listener.End(); else listener.Fail(problem); } catch { }
            }

            ChatProblem Problem(ChatFailure failure, string text = "", long size = 0, long limit = 0)
            {
                return new ChatProblem(failure, kind, status, text, size, limit);
            }

            // null when the answer came to its end.
            ChatProblem Exchange()
            {
                if (owner.target.BaseUrl.Length == 0) return Problem(ChatFailure.NoTarget);
                long size = Encoding.UTF8.GetByteCount(body);
                if (size > OtherLimit) return Problem(ChatFailure.TooLarge, "", size, OtherLimit);

                var state = owner.info != null ? owner.info.Read(cancel.Token) : ChatServerState.Unknown(ServerKind.Unknown);
                kind = state.Kind;
                long limit = LimitFor(kind);
                if (size > limit) return Problem(ChatFailure.TooLarge, "", size, limit);
                if (state.ModelMissing) return Problem(ChatFailure.NoModel);

                var prepared = ChatBody.Prepare(body, state.Model);
                body = null;
                if (prepared == null) return Problem(ChatFailure.Unexpected);
                if (prepared.HasImages && !state.AcceptsImages) return Problem(ChatFailure.NoImages);
                if (prepared.Bytes.Length > limit) return Problem(ChatFailure.TooLarge, "", prepared.Bytes.Length, limit);

                string group = "strata-chat-" + Guid.NewGuid().ToString("N");
                var req = Create(group, prepared.Bytes.Length);
                request = req;
                cancel.Token.ThrowIfCancellationRequested();
                try { return Talk(req, prepared.Bytes); }
                finally
                {
                    try { req.ServicePoint.CloseConnectionGroup(group); } catch { }
                }
            }

            HttpWebRequest Create(string group, int length)
            {
                var req = (HttpWebRequest)WebRequest.Create(owner.target.BaseUrl + "/v1/chat/completions");
                req.Method = "POST";
                req.ContentType = "application/json";
                req.Accept = "text/event-stream, application/json";
                req.ContentLength = length;
                req.AllowWriteStreamBuffering = false;
                req.AllowAutoRedirect = false;
                req.KeepAlive = false;
                req.Proxy = null;
                // A slow model may take minutes to its first word, so nothing is timed here; connecting is (see Talk).
                req.Timeout = Timeout.Infinite;
                req.ReadWriteTimeout = Timeout.Infinite;
                req.ConnectionGroupName = group;
                req.ServicePoint.Expect100Continue = false;
                // A connection that died in silence (sleep, network switch) is noticed by TCP instead of a time limit.
                req.ServicePoint.SetTcpKeepAlive(true, 30000, 10000);
                req.ServerCertificateValidationCallback = CertTrust.CreateCallback(owner.target.Pin, delegate { certRejected = true; });
                if (owner.target.ApiKey.Length > 0) req.Headers[HttpRequestHeader.Authorization] = "Bearer " + owner.target.ApiKey;
                return req;
            }

            ChatProblem Talk(HttpWebRequest req, byte[] bytes)
            {
                HttpWebResponse resp;
                try
                {
                    Stream output;
                    // GetRequestStream returns once the connection, TLS included, stands.
                    using (new Timer(delegate { try { req.Abort(); } catch { } }, null, owner.connectTimeoutMs, Timeout.Infinite))
                        output = req.GetRequestStream();
                    WriteAll(output, bytes);
                    resp = (HttpWebResponse)req.GetResponse();
                }
                catch (WebException e)
                {
                    resp = e.Response as HttpWebResponse;
                    if (resp == null)
                        return Problem(certRejected || e.Status == WebExceptionStatus.TrustFailure ? ChatFailure.Certificate : ChatFailure.Unreachable);
                }

                using (resp)
                {
                    status = (int)resp.StatusCode;
                    if (status < 200 || status > 299) return Refused(resp, bytes.Length);
                    return Receive(resp);
                }
            }

            // A server may refuse a big body before reading all of it; its answer is then still worth reading.
            void WriteAll(Stream output, byte[] bytes)
            {
                try
                {
                    using (output)
                        for (int at = 0; at < bytes.Length; at += 65536)
                        {
                            int n = Math.Min(65536, bytes.Length - at);
                            output.Write(bytes, at, n);
                            sent += n;
                        }
                }
                catch (Exception)
                {
                    if (aborted) throw new OperationCanceledException();
                }
            }

            ChatProblem Refused(HttpWebResponse resp, long size)
            {
                string text = "", code = "", param = "";
                try
                {
                    using (var stream = resp.GetResponseStream())
                    {
                        if (stream.CanTimeout) stream.ReadTimeout = 15000;
                        var buffer = new byte[65536];
                        int total = 0, n;
                        while (total < buffer.Length && (n = stream.Read(buffer, total, buffer.Length - total)) > 0) total += n;
                        var error = J.Get(new JavaScriptSerializer().DeserializeObject(Encoding.UTF8.GetString(buffer, 0, total)), "error");
                        text = J.Str(error, "message") ?? J.Str(error) ?? "";
                        code = J.Str(error, "code") ?? "";
                        param = J.Str(error, "param") ?? "";
                    }
                }
                catch { }
                var failure = FailureFor(status, code, param);
                return failure == ChatFailure.TooLarge
                    ? Problem(failure, Scrub(text), size, 0)
                    : Problem(failure, Scrub(text));
            }

            string Scrub(string text)
            {
                foreach (string secret in new[] { owner.target.ApiKey, owner.target.BaseUrl, ConnectionTarget.AuthorityOf(owner.target.BaseUrl), ConnectionTarget.HostOf(owner.target.BaseUrl) })
                    if (secret.Length > 0)
                        for (int at; (at = text.IndexOf(secret, StringComparison.OrdinalIgnoreCase)) >= 0; )
                            text = text.Remove(at, secret.Length);
                text = text.Trim();
                return text.Length > 300 ? text.Substring(0, 300) + "…" : text;
            }

            ChatProblem Receive(HttpWebResponse resp)
            {
                string type = resp.ContentType ?? "";
                bool events = type.StartsWith("text/event-stream", StringComparison.OrdinalIgnoreCase);
                if (!events) return Problem(ChatFailure.Unexpected);      // a proxy's own page: the chat would show an empty answer
                var tail = "";
                try
                {
                    using (var stream = resp.GetResponseStream())
                    {
                        if (!aborted) listener.Head(status, type);
                        var buffer = new byte[16384];
                        int n;
                        while ((n = stream.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            if (aborted) throw new OperationCanceledException();
                            received += n;
                            var piece = new byte[n];
                            Buffer.BlockCopy(buffer, 0, piece, 0, n);
                            listener.Data(piece);
                            tail += Encoding.ASCII.GetString(piece, Math.Max(0, n - 64), Math.Min(64, n));
                            if (tail.Length > 64) tail = tail.Substring(tail.Length - 64);
                        }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception) { return Problem(ChatFailure.Interrupted); }
                // A server that marks the end by closing looks the same as one that died: the stream's own last line tells them apart.
                return tail.IndexOf("[DONE]", StringComparison.Ordinal) < 0 ? Problem(ChatFailure.Interrupted) : null;
            }
        }
    }
}
