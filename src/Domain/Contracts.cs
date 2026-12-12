using System;
using System.Threading;

namespace StrataTray.Domain
{
    class PollResult
    {
        public readonly Snapshot Snapshot;
        public readonly int NextIntervalMs;
        public readonly ServerKind Kind;

        public PollResult(Snapshot snapshot, int nextIntervalMs)
            : this(snapshot, nextIntervalMs, ServerKind.Unknown)
        {
        }

        public PollResult(Snapshot snapshot, int nextIntervalMs, ServerKind kind)
        {
            Snapshot = snapshot;
            NextIntervalMs = nextIntervalMs > 0 ? nextIntervalMs : 1000;
            Kind = kind;
        }
    }

    // Poller-facing abstraction: hides server kind, URL, and HTTP transport details.
    interface ISnapshotSource : IDisposable
    {
        PollResult Fetch(int timeoutMs, CancellationToken ct);
    }

    // Lightweight probe outcome for background discovery: keeps HTTP status codes out of Domain/UI.
    class InstanceProbeResult
    {
        public readonly Snapshot Snapshot;
        public readonly ServerKind Kind;
        public readonly bool AuthRejected;

        public InstanceProbeResult(Snapshot snapshot, ServerKind kind, bool authRejected)
        {
            Snapshot = snapshot;
            Kind = kind;
            AuthRejected = authRejected;
        }
    }

    // Stateless discovery probe abstraction: decouples background scanner from concrete HTTP client.
    interface IInstanceProbe
    {
        InstanceProbeResult Probe(InstanceDescriptor descriptor, int timeoutMs, CancellationToken ct);
    }
}
