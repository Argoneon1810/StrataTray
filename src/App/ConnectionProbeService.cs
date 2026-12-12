using System;
using System.Threading;
using StrataTray.Domain;
using StrataTray.Infra;
using StrataTray.UI;

namespace StrataTray.App
{
    // 4B async connection-probe use-case service: owns CancellationTokenSource and per-request TLS probe closure.
    class ConnectionProbeService : IDisposable
    {
        readonly object gate = new object();
        readonly Action<Action> dispatch;
        readonly Func<ConnectionTarget, Action<RejectedCertInfo>, StrataClient> clientFactory;

        CancellationTokenSource activeCts;
        long activeSeq;
        bool disposed;

        public ConnectionProbeService(Action<Action> dispatch)
            : this(dispatch, DefaultFactory)
        {
        }

        public ConnectionProbeService(Action<Action> dispatch, Func<ConnectionTarget, Action<RejectedCertInfo>, StrataClient> clientFactory)
        {
            this.dispatch = dispatch ?? delegate(Action a) { a(); };
            this.clientFactory = clientFactory ?? DefaultFactory;
        }

        static StrataClient DefaultFactory(ConnectionTarget target, Action<RejectedCertInfo> onRejected)
        {
            return new StrataClient(target, keepHistory: false, keepAlive: false, onRejected: onRejected);
        }

        public void CancelCurrent()
        {
            CancellationTokenSource prev;
            lock (gate)
            {
                activeSeq++;
                prev = activeCts;
                activeCts = null;
            }
            if (prev != null) try { prev.Cancel(); } catch (ObjectDisposedException) { } catch { }
        }

        public void TestAsync(string rawUrl, string apiKey, TlsPin trialPin, Action<ConnectionTestResult> onDone)
        {
            CancelCurrent();

            var url = ConnectionTarget.NormalizeBase(rawUrl);
            if (url.Length == 0)
            {
                if (onDone != null)
                {
                    onDone(new ConnectionTestResult
                    {
                        InvalidUrl = true,
                        ValidationError = "주소 형식이 올바르지 않다."
                    });
                }
                return;
            }

            var myCts = new CancellationTokenSource();
            long mySeq;
            lock (gate)
            {
                if (disposed)
                {
                    myCts.Dispose();
                    return;
                }
                activeSeq++;
                mySeq = activeSeq;
                activeCts = myCts;
            }

            var target = new ConnectionTarget(url, (apiKey ?? "").Trim(), trialPin ?? TlsPin.None);
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    RejectedCertInfo rejected = null;
                    using (var client = clientFactory(target, delegate(RejectedCertInfo info) { rejected = info; }))
                    {
                        var poll = client.Fetch(4000, myCts.Token);
                        if (myCts.IsCancellationRequested || IsStale(mySeq)) return;

                        var result = new ConnectionTestResult
                        {
                            Kind = client.DetectedKind,
                            Snapshot = poll.Snapshot,
                            RejectedCert = rejected
                        };
                        dispatch(delegate
                        {
                            if (!IsStale(mySeq) && onDone != null) onDone(result);
                        });
                    }
                }
                catch (OperationCanceledException)
                {
                    // Canceled by newer probe or closing dialog: drop quietly.
                }
                catch (Exception e)
                {
                    if (myCts.IsCancellationRequested || IsStale(mySeq)) return;
                    var failed = new ConnectionTestResult
                    {
                        Kind = ServerKind.Unknown,
                        Snapshot = Snapshot.Fail(Problem.Unreachable, "Server not reachable", e.Message)
                    };
                    dispatch(delegate
                    {
                        if (!IsStale(mySeq) && onDone != null) onDone(failed);
                    });
                }
                finally
                {
                    lock (gate)
                    {
                        if (activeCts == myCts) activeCts = null;
                    }
                    try { myCts.Dispose(); } catch { }
                }
            });
        }

        bool IsStale(long seq)
        {
            lock (gate) return disposed || activeSeq != seq;
        }

        public void Dispose()
        {
            CancellationTokenSource prev;
            lock (gate)
            {
                if (disposed) return;
                disposed = true;
                activeSeq++;
                prev = activeCts;
                activeCts = null;
            }
            if (prev != null) try { prev.Cancel(); } catch (ObjectDisposedException) { } catch { }
        }
    }
}
