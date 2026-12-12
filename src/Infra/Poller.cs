using System;
using System.Threading;
using StrataTray.Domain;

namespace StrataTray.Infra
{
    class Poller : IDisposable
    {
        readonly object gate = new object();
        readonly Action<Action> dispatch;
        readonly Action<long, Snapshot, ServerKind> onResult;
        readonly CancellationTokenSource stopCts = new CancellationTokenSource();

        // Protected by gate.
        ISnapshotSource queuedSource;
        bool hasQueuedSource;
        long generation;
        CancellationTokenSource activeSourceCts;
        bool started;
        bool disposed;
        Thread thread;

        public Poller(Action<Action> dispatch, Action<Snapshot> onResult)
            : this(dispatch, delegate(long gen, Snapshot snap, ServerKind kind) { if (onResult != null) onResult(snap); }, true)
        {
        }

        // Static factory avoids C# CS0121 overload ambiguity for parameterless `delegate { }` callers.
        public static Poller CreateDetailed(Action<Action> dispatch, Action<long, Snapshot, ServerKind> onResult)
        {
            return new Poller(dispatch, onResult, true);
        }

        Poller(Action<Action> dispatch, Action<long, Snapshot, ServerKind> onResult, bool detailed)
        {
            this.dispatch = dispatch;
            this.onResult = onResult;
        }

        // UI-thread safe: queues the new generation and cancels only the previous generation CTS.
        // The active source and its CTS are disposed exclusively by Loop() (or Dispose() if never started).
        public long Configure(ISnapshotSource source)
        {
            CancellationTokenSource ctsToCancel = null;
            ISnapshotSource unusedQueued = null;
            long assignedGen = -1;
            lock (gate)
            {
                if (disposed)
                {
                    unusedQueued = source;
                }
                else
                {
                    if (hasQueuedSource) unusedQueued = queuedSource;
                    queuedSource = source;
                    hasQueuedSource = true;
                    generation++;
                    assignedGen = generation;
                    ctsToCancel = activeSourceCts;
                }
            }
            if (unusedQueued != null) try { unusedQueued.Dispose(); } catch { }
            if (ctsToCancel != null) try { ctsToCancel.Cancel(); } catch (ObjectDisposedException) { } catch { }
            return assignedGen;
        }

        public void Start()
        {
            lock (gate)
            {
                if (disposed || started) return;
                started = true;
                thread = new Thread(Loop) { IsBackground = true, Name = "StrataTray.Poller" };
                thread.Start();
            }
        }

        public void Stop()
        {
            CancellationTokenSource ctsToCancel;
            lock (gate) ctsToCancel = activeSourceCts;
            try { stopCts.Cancel(); } catch (ObjectDisposedException) { } catch { }
            if (ctsToCancel != null) try { ctsToCancel.Cancel(); } catch (ObjectDisposedException) { } catch { }
        }

        public void Dispose()
        {
            Thread t = null;
            ISnapshotSource unstartedSource = null;
            CancellationTokenSource ctsToCancel = null;
            lock (gate)
            {
                if (disposed) return;
                disposed = true;
                t = thread;
                ctsToCancel = activeSourceCts;
                if (!started && hasQueuedSource)
                {
                    unstartedSource = queuedSource;
                    queuedSource = null;
                    hasQueuedSource = false;
                }
            }
            try { stopCts.Cancel(); } catch (ObjectDisposedException) { } catch { }
            if (ctsToCancel != null) try { ctsToCancel.Cancel(); } catch (ObjectDisposedException) { } catch { }
            if (unstartedSource != null) try { unstartedSource.Dispose(); } catch { }
            if (t != null && t.IsAlive && t != Thread.CurrentThread) t.Join(1000);
            if (t == null || !t.IsAlive)
            {
                ISnapshotSource postLoopSource = null;
                lock (gate)
                {
                    if (hasQueuedSource)
                    {
                        postLoopSource = queuedSource;
                        queuedSource = null;
                        hasQueuedSource = false;
                    }
                }
                if (postLoopSource != null) try { postLoopSource.Dispose(); } catch { }
                try { stopCts.Dispose(); } catch { }
            }
        }

        void Loop()
        {
            ISnapshotSource runningSource = null;
            CancellationTokenSource runningSourceCts = null;
            long runningGen = -1;
            int failures = 0;
            Snapshot lastGood = null;
            ServerKind lastGoodKind = ServerKind.Unknown;

            try
            {
                while (!stopCts.IsCancellationRequested)
                {
                    ISnapshotSource oldSource = null;
                    CancellationTokenSource oldCts = null;
                    bool switched = false;

                    lock (gate)
                    {
                        if (hasQueuedSource || runningSourceCts == null)
                        {
                            if (hasQueuedSource)
                            {
                                oldSource = runningSource;
                                runningSource = queuedSource;
                                queuedSource = null;
                                hasQueuedSource = false;
                                runningGen = generation;
                                switched = true;
                            }
                            oldCts = runningSourceCts;
                            runningSourceCts = new CancellationTokenSource();
                            activeSourceCts = runningSourceCts;
                        }
                    }

                    // Dispose previous generation exclusively on the Loop thread after swapping outside gate.
                    if (oldSource != null) try { oldSource.Dispose(); } catch { }
                    if (oldCts != null) try { oldCts.Dispose(); } catch { }
                    if (switched) { failures = 0; lastGood = null; lastGoodKind = ServerKind.Unknown; }

                    using (var linked = CancellationTokenSource.CreateLinkedTokenSource(stopCts.Token, runningSourceCts.Token))
                    {
                        if (runningSource == null)
                        {
                            linked.Token.WaitHandle.WaitOne();
                            continue;
                        }

                        var startedAt = Environment.TickCount;
                        PollResult res;
                        try
                        {
                            res = runningSource.Fetch(3000, linked.Token);
                        }
                        catch (OperationCanceledException)
                        {
                            continue;
                        }

                        bool stale;
                        lock (gate) stale = disposed || stopCts.IsCancellationRequested || hasQueuedSource || runningGen != generation;
                        if (stale) continue;

                        ServerKind smoothedKind;
                        var snap = Smooth(res.Snapshot, res.Kind, ref failures, ref lastGood, ref lastGoodKind, out smoothedKind);
                        long capturedGen = runningGen;
                        var captured = snap;
                        var capturedKind = smoothedKind;
                        try { dispatch(delegate { if (onResult != null) onResult(capturedGen, captured, capturedKind); }); } catch { }

                        int wait = res.NextIntervalMs - (Environment.TickCount - startedAt);
                        if (wait > 0) linked.Token.WaitHandle.WaitOne(wait);
                    }
                }
            }
            finally
            {
                ISnapshotSource leftover = null;
                lock (gate)
                {
                    activeSourceCts = null;
                    if (hasQueuedSource)
                    {
                        leftover = queuedSource;
                        queuedSource = null;
                        hasQueuedSource = false;
                    }
                }
                if (runningSource != null) try { runningSource.Dispose(); } catch { }
                if (runningSourceCts != null) try { runningSourceCts.Dispose(); } catch { }
                if (leftover != null) try { leftover.Dispose(); } catch { }
            }
        }

        // Like the web app: an error only after three misses in a row, preserving both lastGood snapshot and ServerKind until then.
        static Snapshot Smooth(Snapshot s, ServerKind kind, ref int failures, ref Snapshot lastGood, ref ServerKind lastGoodKind, out ServerKind outKind)
        {
            if (s.Problem == Problem.Unreachable)
            {
                failures++;
                if (failures < 3 && lastGood != null)
                {
                    outKind = lastGoodKind;
                    return lastGood;
                }
                outKind = kind;
                return s;
            }
            failures = 0;
            if (s.HasData)
            {
                lastGood = s;
                lastGoodKind = kind;
            }
            outKind = kind;
            return s;
        }
    }
}
