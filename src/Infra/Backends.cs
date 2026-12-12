using System;
using System.Net;
using System.Threading;
using StrataTray.Domain;

namespace StrataTray.Infra
{
    enum BackendErrorKind { None, TransportOrTls, Http401, Http5xx }

    class BackendAttempt
    {
        public readonly PollResult Result;
        public readonly BackendErrorKind ErrorKind;

        public BackendAttempt(PollResult result, BackendErrorKind errorKind)
        {
            Result = result;
            ErrorKind = errorKind;
        }

        public static BackendAttempt Success(PollResult result)
        {
            return new BackendAttempt(result, BackendErrorKind.None);
        }

        public static BackendAttempt Failure(PollResult result, BackendErrorKind errorKind)
        {
            return new BackendAttempt(result, errorKind);
        }
    }

    interface IStrataBackend
    {
        ServerKind Kind { get; }
        BackendAttempt TryFetch(ConnectionTarget target, int timeoutMs, CancellationToken ct, HttpRequestOptions options);
    }

    static class TransportErrors
    {
        // Separates transport/TLS failures (immediate short-circuit) from HTTP 401/5xx (deferred across backends).
        public static BackendAttempt Classify(ApiResponse r)
        {
            if (r.Failure == WebExceptionStatus.TrustFailure)
                return BackendAttempt.Failure(
                    new PollResult(Snapshot.Fail(Problem.Untrusted, "Untrusted certificate (see Settings)", r.Message), 1000),
                    BackendErrorKind.TransportOrTls);
            if (r.Status == 401)
                return BackendAttempt.Failure(
                    new PollResult(Snapshot.Fail(Problem.Unauthorized, "API key needed"), 1000),
                    BackendErrorKind.Http401);
            if (r.Status == 0)
                return BackendAttempt.Failure(
                    new PollResult(Snapshot.Fail(Problem.Unreachable, "Server not reachable", r.Message), 1000),
                    BackendErrorKind.TransportOrTls);
            if (r.Status >= 500)
                return BackendAttempt.Failure(
                    new PollResult(Snapshot.Fail(Problem.Unreachable, "Server not reachable", r.Message), 1000),
                    BackendErrorKind.Http5xx);
            return null;
        }
    }

    class AppBackend : IStrataBackend
    {
        public ServerKind Kind { get { return ServerKind.App; } }

        // null: something answered, but not a Strata app.
        public BackendAttempt TryFetch(ConnectionTarget target, int timeoutMs, CancellationToken ct, HttpRequestOptions options)
        {
            var native = Http.GetJson(target.BaseUrl + "/api/native", target.ApiKey, timeoutMs, ct, options);
            var failed = TransportErrors.Classify(native);
            if (failed != null) return failed;
            if (native.Json == null || J.Get(native.Json, "instances") == null) return null;

            var inst = PickInstance(native.Json);
            var metrics = J.Get(inst, "metrics");
            Snapshot s;
            if (metrics != null)
            {
                s = SnapshotParser.FromEngineMetrics(metrics);
                s.Model = Label(inst) ?? s.Model;
            }
            else
            {
                // no running model to ask: the host's own sensors still fill the hardware cards
                var monitor = Http.GetJson(target.BaseUrl + "/api/monitor", target.ApiKey, timeoutMs, ct, options);
                failed = TransportErrors.Classify(monitor);
                if (failed != null) return failed;
                s = monitor.Json != null ? SnapshotParser.FromAppMonitor(monitor.Json) : new Snapshot();
                bool builtInRunning = (J.Get(J.Get(monitor.Json, "engine"), "running") as bool?) == true;
                if (inst != null || !builtInRunning)
                {
                    s.State = "unloaded";
                    s.Model = Label(inst);
                    s.HostBusy = inst != null || HasRunningJob(native.Json);
                }
            }

            // what the engine's metrics may leave out, the app knows about the host
            var host = J.Get(native.Json, "hardware");
            if (s.GpuName == null) s.GpuName = J.Str(J.First(J.Get(host, "gpus")), "name");
            if (s.Cores == null) s.Cores = J.Num(J.Get(host, "cpu"), "cores");
            if (s.Threads == null) s.Threads = J.Num(J.Get(host, "cpu"), "threads");

            int interval = (!s.Busy && s.Queued == 0) ? 2000 : 1000;
            return BackendAttempt.Success(new PollResult(s, interval, Kind));
        }

        // The model whose numbers the tray shows: one that is working right now, else the default, else any.
        static object PickInstance(object native)
        {
            object ready = null, busy = null, preferred = null;
            string defaultId = J.Str(native, "defaultId");
            foreach (var inst in J.List(J.Get(native, "instances")))
            {
                var status = J.Str(inst, "status");
                if (status != null && status != "ready") continue;
                if (ready == null) ready = inst;
                if (defaultId != null && J.Str(inst, "id") == defaultId) preferred = inst;
                var state = J.Str(J.Path(inst, "metrics", "live"), "state") ?? J.Str(inst, "phase");
                if (busy == null && (state == "reading" || state == "generating" || state == "thinking")) busy = inst;
            }
            return busy ?? preferred ?? ready ?? J.First(J.Get(native, "instances"));
        }

        static string Label(object inst)
        {
            if (inst == null) return null;
            string label = J.Str(inst, "label"), model = J.Str(inst, "model");
            if (string.IsNullOrEmpty(label)) return model;
            return string.IsNullOrEmpty(model) || label.EndsWith(model, StringComparison.OrdinalIgnoreCase) ? label : label + " · " + model;
        }

        static bool HasRunningJob(object native)
        {
            foreach (var job in J.List(J.Get(native, "jobs"))) if (J.Str(job, "state") == "running") return true;
            return false;
        }
    }

    class LegacyBackend : IStrataBackend
    {
        public ServerKind Kind { get { return ServerKind.Legacy; } }

        public BackendAttempt TryFetch(ConnectionTarget target, int timeoutMs, CancellationToken ct, HttpRequestOptions options)
        {
            var r = Http.GetJson(target.BaseUrl + "/metrics", target.ApiKey, timeoutMs, ct, options);
            var failed = TransportErrors.Classify(r);
            if (failed != null) return failed;
            if (r.Json == null || J.Get(r.Json, "live") == null) return null;
            return BackendAttempt.Success(new PollResult(SnapshotParser.FromEngineMetrics(r.Json), 1000, Kind));
        }
    }

    class CliBackend : IStrataBackend
    {
        readonly TelemetryHistory history;

        public ServerKind Kind { get { return ServerKind.Cli; } }

        public CliBackend(bool keepHistory = true)
        {
            history = keepHistory ? new TelemetryHistory() : null;
        }

        // null: something answered, but not a CLI server.
        public BackendAttempt TryFetch(ConnectionTarget target, int timeoutMs, CancellationToken ct, HttpRequestOptions options)
        {
            var r = Http.GetJson(target.BaseUrl + "/v1/telemetry", target.ApiKey, timeoutMs, ct, options);
            var failed = TransportErrors.Classify(r);
            if (failed != null) return failed;
            // A schema v1 answer always carries model and work objects; anything else is not the CLI server.
            if (r.Json == null || J.Get(r.Json, "model") == null || J.Get(r.Json, "work") == null) return null;
            var s = TelemetryParser.FromTelemetry(r.Json);
            if (history != null) history.Append(s);
            return BackendAttempt.Success(new PollResult(s, 1000, Kind));
        }
    }
}
