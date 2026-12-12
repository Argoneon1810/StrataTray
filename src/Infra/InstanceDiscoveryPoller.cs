using System;
using System.Collections.Generic;
using System.Threading;
using StrataTray.Domain;

namespace StrataTray.Infra
{
    // Tier-2 background discovery scanner: probes non-selected active instances at a fixed 7s cadence
    // with bounded concurrency (max 4), isolated from the Tier-1 selected instance poller.
    class InstanceDiscoveryPoller : IDisposable
    {
        readonly object gate = new object();
        readonly IInstanceProbe probe;
        readonly Action<Action> dispatch;
        readonly Action<long, string, InstanceProbeResult> onProbeResult;
        readonly Action<long> onScanRoundCompleted;
        readonly int intervalMs;
        readonly int maxConcurrency;
        readonly int localTimeoutMs;
        readonly int remoteTimeoutMs;
        readonly CancellationTokenSource stopCts = new CancellationTokenSource();

        // Protected by gate.
        List<InstanceDescriptor> queuedTargets;
        bool hasQueuedTargets;
        long generation;
        CancellationTokenSource activeScanCts;
        bool started;
        bool disposed;
        Thread thread;

        public InstanceDiscoveryPoller(
            IInstanceProbe probe,
            Action<Action> dispatch,
            Action<long, string, InstanceProbeResult> onProbeResult,
            Action<long> onScanRoundCompleted,
            int intervalMs = 7000,
            int maxConcurrency = 4,
            int localTimeoutMs = 800,
            int remoteTimeoutMs = 1500)
        {
            this.probe = probe;
            this.dispatch = dispatch;
            this.onProbeResult = onProbeResult;
            this.onScanRoundCompleted = onScanRoundCompleted;
            this.intervalMs = intervalMs > 0 ? intervalMs : 7000;
            this.maxConcurrency = maxConcurrency > 0 ? maxConcurrency : 4;
            this.localTimeoutMs = localTimeoutMs > 0 ? localTimeoutMs : 800;
            this.remoteTimeoutMs = remoteTimeoutMs > 0 ? remoteTimeoutMs : 1500;
        }

        // UI-thread safe: replaces scan targets (excluding selectedInstanceId), increments discoveryGeneration,
        // and cancels the in-flight scan generation CTS.
        public long UpdateTargets(IEnumerable<InstanceDescriptor> activeDescriptors, string selectedInstanceId)
        {
            var next = new List<InstanceDescriptor>();
            if (activeDescriptors != null)
            {
                foreach (var d in activeDescriptors)
                {
                    if (d == null) continue;
                    if (!string.IsNullOrEmpty(selectedInstanceId) && d.Id == selectedInstanceId) continue;
                    next.Add(d);
                }
            }

            CancellationTokenSource ctsToCancel = null;
            long assignedGen = -1;
            lock (gate)
            {
                if (!disposed)
                {
                    queuedTargets = next;
                    hasQueuedTargets = true;
                    generation++;
                    assignedGen = generation;
                    ctsToCancel = activeScanCts;
                }
            }
            if (ctsToCancel != null) try { ctsToCancel.Cancel(); } catch (ObjectDisposedException) { } catch { }
            return assignedGen;
        }

        public void Start()
        {
            lock (gate)
            {
                if (disposed || started) return;
                started = true;
                thread = new Thread(Loop) { IsBackground = true, Name = "StrataTray.Discovery" };
                thread.Start();
            }
        }

        public void Stop()
        {
            CancellationTokenSource ctsToCancel;
            lock (gate) ctsToCancel = activeScanCts;
            try { stopCts.Cancel(); } catch (ObjectDisposedException) { } catch { }
            if (ctsToCancel != null) try { ctsToCancel.Cancel(); } catch (ObjectDisposedException) { } catch { }
        }

        public void Dispose()
        {
            Thread t = null;
            CancellationTokenSource ctsToCancel = null;
            lock (gate)
            {
                if (disposed) return;
                disposed = true;
                t = thread;
                ctsToCancel = activeScanCts;
            }
            try { stopCts.Cancel(); } catch (ObjectDisposedException) { } catch { }
            if (ctsToCancel != null) try { ctsToCancel.Cancel(); } catch (ObjectDisposedException) { } catch { }
            if (t != null && t.IsAlive && t != Thread.CurrentThread) t.Join(1500);
            if (t == null || !t.IsAlive)
            {
                try { stopCts.Dispose(); } catch { }
            }
        }

        void Loop()
        {
            List<InstanceDescriptor> runningTargets = new List<InstanceDescriptor>();
            CancellationTokenSource runningScanCts = null;
            long runningGen = -1;

            try
            {
                while (!stopCts.IsCancellationRequested)
                {
                    CancellationTokenSource oldCts = null;
                    bool switched = false;

                    lock (gate)
                    {
                        if (hasQueuedTargets || runningScanCts == null)
                        {
                            if (hasQueuedTargets)
                            {
                                runningTargets = queuedTargets ?? new List<InstanceDescriptor>();
                                queuedTargets = null;
                                hasQueuedTargets = false;
                                runningGen = generation;
                                switched = true;
                            }
                            oldCts = runningScanCts;
                            runningScanCts = new CancellationTokenSource();
                            activeScanCts = runningScanCts;
                        }
                    }

                    // Dispose previous scan CTS exclusively on the Loop thread.
                    if (oldCts != null) try { oldCts.Dispose(); } catch { }

                    using (var linked = CancellationTokenSource.CreateLinkedTokenSource(stopCts.Token, runningScanCts.Token))
                    {
                        if (runningTargets.Count == 0)
                        {
                            if (switched && !IsStale(runningGen))
                            {
                                long emptyGen = runningGen;
                                DispatchSafe(delegate { if (onScanRoundCompleted != null) onScanRoundCompleted(emptyGen); });
                            }
                            linked.Token.WaitHandle.WaitOne();
                            continue;
                        }

                        var startedAt = Environment.TickCount;
                        RunScanRound(runningTargets, runningGen, linked.Token);

                        if (!linked.Token.IsCancellationRequested && !IsStale(runningGen))
                        {
                            long doneGen = runningGen;
                            DispatchSafe(delegate { if (onScanRoundCompleted != null) onScanRoundCompleted(doneGen); });
                        }

                        if (linked.Token.IsCancellationRequested || IsStale(runningGen)) continue;

                        int wait = intervalMs - (Environment.TickCount - startedAt);
                        if (wait > 0) linked.Token.WaitHandle.WaitOne(wait);
                    }
                }
            }
            finally
            {
                lock (gate) activeScanCts = null;
                if (runningScanCts != null) try { runningScanCts.Dispose(); } catch { }
            }
        }

        void RunScanRound(List<InstanceDescriptor> targets, long gen, CancellationToken ct)
        {
            using (var sem = new SemaphoreSlim(maxConcurrency, maxConcurrency))
            using (var done = new CountdownEvent(targets.Count))
            {
                for (int i = 0; i < targets.Count; i++)
                {
                    var desc = targets[i];
                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        bool acquired = false;
                        try
                        {
                            sem.Wait(ct);
                            acquired = true;
                            if (ct.IsCancellationRequested || IsStale(gen)) return;

                            int timeout = ConnectionTarget.IsLoopback(desc.BaseUrl) ? localTimeoutMs : remoteTimeoutMs;
                            InstanceProbeResult res;
                            try
                            {
                                res = probe.Probe(desc, timeout, ct);
                            }
                            catch (OperationCanceledException)
                            {
                                return;
                            }
                            catch (Exception e)
                            {
                                res = new InstanceProbeResult(
                                    Snapshot.Fail(Problem.Unreachable, "Server not reachable", e.Message),
                                    ServerKind.Unknown,
                                    false);
                            }

                            if (res == null || ct.IsCancellationRequested || IsStale(gen)) return;
                            var capturedRes = res;
                            DispatchSafe(delegate { if (onProbeResult != null) onProbeResult(gen, desc.Id, capturedRes); });
                        }
                        catch (OperationCanceledException)
                        {
                        }
                        catch (ObjectDisposedException)
                        {
                        }
                        finally
                        {
                            if (acquired) try { sem.Release(); } catch { }
                            try { done.Signal(); } catch { }
                        }
                    });
                }

                // Wait for every queued worker to finish before disposing SemaphoreSlim / CountdownEvent.
                done.Wait();
            }
        }

        bool IsStale(long gen)
        {
            lock (gate) return disposed || stopCts.IsCancellationRequested || hasQueuedTargets || gen != generation;
        }

        void DispatchSafe(Action action)
        {
            try { if (dispatch != null) dispatch(action); } catch { }
        }
    }
}
