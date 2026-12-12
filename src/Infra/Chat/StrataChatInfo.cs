using System;
using System.Collections;
using System.Net;
using System.Threading;
using StrataTray.Domain;
using StrataTray.Domain.Chat;

namespace StrataTray.Infra.Chat
{
    // The only place that knows how each kind of Strata names its model and tells whether it reads pictures. Reads only.
    // One per bound instance: it remembers which of the App's running models this conversation is with.
    class StrataChatInfo : IChatServerInfo
    {
        readonly object gate = new object();
        readonly ConnectionTarget target;
        readonly Func<ServerKind> kindOf;
        readonly int timeoutMs;
        readonly HttpRequestOptions options;
        string heldId = "";

        public StrataChatInfo(ConnectionTarget target, Func<ServerKind> kindOf, int timeoutMs = 5000)
        {
            this.target = target ?? new ConnectionTarget("", "");
            this.kindOf = kindOf;
            this.timeoutMs = timeoutMs;
            options = new HttpRequestOptions(CertTrust.CreateCallback(this.target.Pin, null), "strata-chat-info-" + Guid.NewGuid().ToString("N"), false);
        }

        public ChatServerState Read(CancellationToken ct)
        {
            ServerKind kind = kindOf != null ? kindOf() : ServerKind.Unknown;
            switch (kind)
            {
                case ServerKind.App: return ReadApp(ct) ?? ReadModels(ct);
                case ServerKind.Cli:
                case ServerKind.Legacy: return ReadHealth(kind, ct);
                default: return ReadModels(ct);
            }
        }

        ApiResponse Get(string path, CancellationToken ct)
        {
            return Http.GetJson(target.BaseUrl + path, target.ApiKey, timeoutMs, ct, options);
        }

        // Only what certainly stops a conversation too. A proxy that hides this page may still pass /v1.
        static ChatFailure FailureOf(ApiResponse r)
        {
            if (r.Failure == WebExceptionStatus.TrustFailure) return ChatFailure.Certificate;
            switch (r.Status)
            {
                case 0: return ChatFailure.Unreachable;
                case 401: return ChatFailure.KeyRejected;
                case 502:
                case 503:
                case 504: return ChatFailure.GatewayDown;
                default: return ChatFailure.None;
            }
        }

        ChatServerState ReadHealth(ServerKind kind, CancellationToken ct)
        {
            var r = Get("/health", ct);
            if (r.Status != 200 || r.Json == null) return ChatServerState.Unknown(kind, FailureOf(r));
            string model = J.Str(r.Json, "model");
            return new ChatServerState(kind, model, J.Str(r.Json, "family"), J.Get(r.Json, "images") as bool?, string.IsNullOrEmpty(model));
        }

        // null when a proxy passes /v1 but not /api: the server is then treated as an unknown kind.
        ChatServerState ReadApp(CancellationToken ct)
        {
            var r = Get("/api/native", ct);
            if (r.Status == 0) return ChatServerState.Unknown(ServerKind.App, FailureOf(r));
            if (r.Status != 200 || J.Get(r.Json, "instances") == null) return null;

            object chosen;
            lock (gate)
            {
                chosen = Choose(r.Json, heldId);
                heldId = J.Str(chosen, "id") ?? "";
            }
            if (chosen == null) return new ChatServerState(ServerKind.App, "", "", null, true);
            return new ChatServerState(ServerKind.App, J.Str(chosen, "apiModelId") ?? J.Str(chosen, "model"), "", Images(r.Json, chosen), false);
        }

        // Keeps the held model while it is there, even when another one is busy; then the default, then any ready one.
        static object Choose(object native, string held)
        {
            object preferred = null, first = null;
            string defaultId = J.Str(native, "defaultId");
            foreach (var inst in J.List(J.Get(native, "instances")))
            {
                if (J.Str(inst, "status") != "ready") continue;
                string id = J.Str(inst, "id");
                if (!string.IsNullOrEmpty(held) && id == held) return inst;
                if (defaultId != null && id == defaultId) preferred = inst;
                if (first == null) first = inst;
            }
            return preferred ?? first;
        }

        static bool? Images(object native, object inst)
        {
            var running = J.Get(inst, "vision") as bool?;
            if (running != null) return running;
            string model = J.Str(inst, "model");
            foreach (var m in J.List(J.Path(native, "installed", "models")))
            {
                if (model == null || J.Str(m, "model") != model) continue;
                var reads = J.Get(m, "images") as bool?;
                return reads == false ? false : J.Get(m, "visionEnabled") as bool?;
            }
            return null;
        }

        ChatServerState ReadModels(CancellationToken ct)
        {
            var r = Get("/v1/models", ct);
            if (r.Status != 200) return ChatServerState.Unknown(ServerKind.Unknown, FailureOf(r));
            var list = J.Get(r.Json, "data") as IList;
            string model = J.Str(J.First(list), "id");
            return new ChatServerState(ServerKind.Unknown, model, "", null, list != null && list.Count == 0);
        }
    }
}
