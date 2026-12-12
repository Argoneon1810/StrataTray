using System;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using StrataTray.Domain;

namespace StrataTray.Infra
{
    class HttpRequestOptions
    {
        public readonly RemoteCertificateValidationCallback CertCallback;
        public readonly string ConnectionGroupName;
        public readonly bool KeepAlive;

        public HttpRequestOptions(RemoteCertificateValidationCallback certCallback, string connectionGroupName, bool keepAlive)
        {
            CertCallback = certCallback;
            ConnectionGroupName = connectionGroupName;
            KeepAlive = keepAlive;
        }
    }

    class ApiResponse
    {
        public int Status;                       // 0 when no HTTP answer came back
        public WebExceptionStatus Failure = WebExceptionStatus.Success;
        public string Message = "";
        public object Json;                      // null unless the body was JSON
    }

    static class Http
    {
        public static ApiResponse GetJson(string url, string apiKey, int timeoutMs, CancellationToken ct, HttpRequestOptions options = null)
        {
            ct.ThrowIfCancellationRequested();
            var r = new ApiResponse();
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(url);
                req.Accept = "application/json";   // anything else may get Prometheus text or the web app's HTML
                req.Timeout = timeoutMs;
                req.ReadWriteTimeout = timeoutMs;
                req.Proxy = null;
                req.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
                if (options != null)
                {
                    req.KeepAlive = options.KeepAlive;
                    if (!string.IsNullOrEmpty(options.ConnectionGroupName))
                        req.ConnectionGroupName = options.ConnectionGroupName;
                    if (options.CertCallback != null)
                        req.ServerCertificateValidationCallback = options.CertCallback;
                }
                if (!string.IsNullOrEmpty(apiKey)) req.Headers[HttpRequestHeader.Authorization] = "Bearer " + apiKey;
                using (ct.Register(delegate { try { req.Abort(); } catch { } }))
                using (var resp = (HttpWebResponse)req.GetResponse())
                {
                    ct.ThrowIfCancellationRequested();
                    Read(resp, r);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (WebException e)
            {
                if (ct.IsCancellationRequested || e.Status == WebExceptionStatus.RequestCanceled)
                    throw new OperationCanceledException(ct);
                r.Failure = e.Status;
                r.Message = e.Message;
                var resp = e.Response as HttpWebResponse;
                if (resp != null) using (resp) { try { Read(resp, r); } catch { } }
            }
            catch (Exception e)
            {
                if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
                r.Failure = WebExceptionStatus.UnknownError;
                r.Message = e.Message;
            }
            return r;
        }

        static void Read(HttpWebResponse resp, ApiResponse r)
        {
            r.Status = (int)resp.StatusCode;
            string body;
            using (var reader = new StreamReader(resp.GetResponseStream(), Encoding.UTF8)) body = reader.ReadToEnd();
            if ((resp.ContentType ?? "").IndexOf("json", StringComparison.OrdinalIgnoreCase) < 0) return;
            try { r.Json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(body); } catch { }
        }
    }

    // Talks to one address via injected IStrataBackend[] implementations with per-request stateless TLS validation.
    // Not thread-safe: the poller owns one, 4B ConnectionProbeService creates an ephemeral KeepAlive=false instance.
    class StrataClient : ISnapshotSource
    {
        readonly ConnectionTarget target;
        readonly IStrataBackend[] backends;
        readonly string connectionGroupName;
        readonly HttpRequestOptions requestOptions;
        readonly bool isBuiltInDefault;
        IStrataBackend activeBackend;
        bool disposed;

        // Exposed on concrete StrataClient for ConnectionProbeService and StrataInstanceProbe, not on ISnapshotSource.
        public ServerKind DetectedKind { get; private set; }
        public bool LastAuthRejected { get; private set; }
        public string BaseUrl { get { return target.BaseUrl; } }

        public StrataClient(ConnectionTarget target, bool keepHistory = true, bool keepAlive = true, Action<RejectedCertInfo> onRejected = null, bool isBuiltInDefault = false)
            : this(target, new IStrataBackend[] { new AppBackend(), new LegacyBackend(), new CliBackend(keepHistory) }, keepAlive, onRejected, isBuiltInDefault)
        {
        }

        public StrataClient(ConnectionTarget target, IStrataBackend[] backends, bool keepAlive = true, Action<RejectedCertInfo> onRejected = null, bool isBuiltInDefault = false)
        {
            this.target = target ?? new ConnectionTarget("", "");
            this.backends = backends ?? new IStrataBackend[0];
            this.isBuiltInDefault = isBuiltInDefault;
            connectionGroupName = "strata-" + Guid.NewGuid().ToString("N");
            requestOptions = new HttpRequestOptions(
                CertTrust.CreateCallback(this.target.Pin, onRejected),
                connectionGroupName,
                keepAlive);
        }

        public static StrataClient CreateForDescriptor(InstanceDescriptor descriptor, bool keepHistory, bool keepAlive, Action<RejectedCertInfo> onRejected = null)
        {
            bool isBuiltIn = descriptor != null && descriptor.Origin == InstanceOrigin.BuiltIn;
            bool preferCli = descriptor != null && (descriptor.Id == BuiltInInstances.LaunchId || descriptor.Id == BuiltInInstances.ServeId);
            IStrataBackend[] ordered = preferCli
                ? new IStrataBackend[] { new CliBackend(keepHistory), new AppBackend(), new LegacyBackend() }
                : new IStrataBackend[] { new AppBackend(), new LegacyBackend(), new CliBackend(keepHistory) };
            return new StrataClient(descriptor != null ? descriptor.Target : new ConnectionTarget("", ""), ordered, keepAlive, onRejected, isBuiltIn);
        }

        public PollResult Fetch(int timeoutMs, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            LastAuthRejected = false;
            if (target.BaseUrl.Length == 0)
                return new PollResult(Snapshot.Fail(Problem.NoAddress, "No address set"), 1000);

            if (activeBackend != null)
            {
                var attempt = activeBackend.TryFetch(target, timeoutMs, ct, requestOptions);
                if (attempt != null && attempt.Result != null)
                {
                    if (attempt.Result.Snapshot.HasData)
                    {
                        return attempt.Result.Kind == ServerKind.Unknown
                            ? new PollResult(attempt.Result.Snapshot, attempt.Result.NextIntervalMs, activeBackend.Kind)
                            : attempt.Result;
                    }
                    // Built-in port replaced by a non-Strata server returning 401/5xx: drop cached backend and re-detect.
                    if (isBuiltInDefault && (attempt.ErrorKind == BackendErrorKind.Http401 || attempt.ErrorKind == BackendErrorKind.Http5xx))
                    {
                        activeBackend = null;
                        DetectedKind = ServerKind.Unknown;
                    }
                    else
                    {
                        if (attempt.ErrorKind == BackendErrorKind.Http401) LastAuthRejected = true;
                        return attempt.Result;
                    }
                }
                else
                {
                    activeBackend = null;
                    DetectedKind = ServerKind.Unknown;
                }
            }

            return Detect(timeoutMs, ct);
        }

        PollResult Detect(int timeoutMs, CancellationToken ct)
        {
            PollResult deferred401 = null;
            PollResult deferred5xx = null;

            for (int i = 0; i < backends.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                var b = backends[i];
                var attempt = b.TryFetch(target, timeoutMs, ct, requestOptions);
                if (attempt == null || attempt.Result == null) continue;

                if (attempt.Result.Snapshot.HasData)
                {
                    activeBackend = b;
                    DetectedKind = b.Kind;
                    return attempt.Result.Kind == ServerKind.Unknown
                        ? new PollResult(attempt.Result.Snapshot, attempt.Result.NextIntervalMs, b.Kind)
                        : attempt.Result;
                }

                if (attempt.ErrorKind == BackendErrorKind.TransportOrTls)
                    return attempt.Result;

                if (attempt.ErrorKind == BackendErrorKind.Http401)
                {
                    LastAuthRejected = true;
                    if (deferred401 == null) deferred401 = attempt.Result;
                    continue;
                }

                if (attempt.ErrorKind == BackendErrorKind.Http5xx)
                {
                    if (deferred5xx == null) deferred5xx = attempt.Result;
                    continue;
                }

                return attempt.Result;
            }

            // Built-in ports never send API keys and skip /v1/models heuristics to suppress non-Strata false positives.
            if (isBuiltInDefault)
                return new PollResult(Snapshot.Fail(Problem.NotStrata, "Not a Strata address"), 1000);

            // Custom instances & manual probes: 1 deferred 401 -> 2 /v1/models 200 JSON -> 3 deferred 5xx -> 4 /v1/models 401 -> 5 NotStrata.
            if (deferred401 != null) return deferred401;

            var v1 = Http.GetJson(target.BaseUrl + "/v1/models", target.ApiKey, timeoutMs, ct, requestOptions);
            if (v1.Status == 200 && v1.Json != null)
                return new PollResult(Snapshot.Fail(Problem.ApiOnly, "LLM API port: use the app address", "This address only serves /v1 (the LLM API)."), 1000);
            if (deferred5xx != null) return deferred5xx;
            if (v1.Status == 401)
                return new PollResult(Snapshot.Fail(Problem.ApiOnly, "LLM API port: use the app address", "This address only serves /v1 (the LLM API)."), 1000);
            return new PollResult(Snapshot.Fail(Problem.NotStrata, "Not a Strata address"), 1000);
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            if (!string.IsNullOrEmpty(connectionGroupName))
            {
                Uri uri;
                if (Uri.TryCreate(target.BaseUrl, UriKind.Absolute, out uri))
                {
                    try { ServicePointManager.FindServicePoint(uri).CloseConnectionGroup(connectionGroupName); } catch { }
                }
            }
        }
    }

    // Stateless lightweight discovery probe: one ephemeral keepAlive=false client per probe.
    class StrataInstanceProbe : IInstanceProbe
    {
        public InstanceProbeResult Probe(InstanceDescriptor descriptor, int timeoutMs, CancellationToken ct)
        {
            using (var client = StrataClient.CreateForDescriptor(descriptor, false, false))
            {
                var res = client.Fetch(timeoutMs, ct);
                return new InstanceProbeResult(res.Snapshot, client.DetectedKind, client.LastAuthRejected);
            }
        }
    }
}
