using System;
using System.Collections.Generic;
using System.Threading;
using StrataTray.Domain;
using StrataTray.Domain.Chat;
using StrataTray.UI;
using StrataTray.UI.Chat;

namespace StrataTray.App
{
    // Everything the chat needs from outside, so that its flow can be tested without a window, a server or a clock.
    class ChatDependencies
    {
        public Func<string, InstanceDescriptor> Find;
        public Func<string, ServerKind> KindOf;
        public Func<string> SelectedId;
        public Func<bool> Searching;
        public Func<IChatSurface> CreateSurface;                             // throws ChatUnavailableException
        public Func<InstanceDescriptor, Func<ServerKind>, IChatServerInfo> CreateInfo;
        public Func<InstanceDescriptor, IChatServerInfo, IChatTransport> CreateTransport;
        public Action<Action> Dispatch;                                      // to the UI thread
        public Action<Action> Background;
        public Func<DateTime> Now;
        public Action<string, string> LogSurface;                            // instance, error kind
        public string Language = "en";
    }

    // Which instance the chat is bound to, the pages that are alive, the five-minute clock, and the dot for an unread answer.
    // Nothing is made before the first chat. UI thread only.
    class ChatCoordinator : IDisposable
    {
        static readonly TimeSpan KeepAlive = TimeSpan.FromMinutes(5), KeepOriginals = TimeSpan.FromMinutes(30), KeepLeft = TimeSpan.FromSeconds(3),PostponeBy = TimeSpan.FromMinutes(1);
        const int MaxPostpone = 3;

        readonly ChatDependencies deps;
        readonly Dictionary<string, ChatSession> sessions = new Dictionary<string, ChatSession>(StringComparer.Ordinal);
        IChatShell shell;
        InstanceRosterView roster;
        string boundId = "", unreadId = "";
        bool visible, leftOnDashboard, saidSearching, disposed;
        ChatTheme theme;

        public ChatCoordinator(ChatDependencies deps) { this.deps = deps; }

        public string BoundId { get { return boundId; } }

        public void Bind(IChatShell shell, ChatTheme theme)
        {
            this.shell = shell;
            this.theme = theme;
        }

        // ------------------------------------------------------------ what the window and the tray report
        public bool ReopensAsChat()
        {
            if (unreadId.Length > 0) return true;
            var s = Bound();
            return !leftOnDashboard && s != null && s.Surface != null;
        }

        // windowStaysOpen: the user went to the dashboard tab, rather than closing the window.
        public void SetVisible(bool now, bool windowStaysOpen)
        {
            if (disposed || now == visible) return;
            visible = now;
            if (now)
            {
                leftOnDashboard = false;
                Open(true);
            }
            else
            {
                leftOnDashboard = windowStaysOpen;
                var s = Bound();
                if (s != null) s.HiddenAt = deps.Now();
            }
        }

        // The user picked an instance from the menu; "auto" does not move the chat.
        public void OnInstanceChosen(string id)
        {
            if (disposed || deps.Find(id) == null || id == boundId) return;
            if (boundId.Length == 0 && !visible) return;      // not chatting yet: the first chat binds to what is selected then
            LeaveBound();
            boundId = id;
            if (visible) Open(); else Publish();
            Tick();
        }

        // What applying these instances would take away, as a question to the user; "" when nothing.
        public string AskBeforeApplying(EffectiveInstanceSet next)
        {
            var lost = new List<string>();
            var split = new List<string>();
            foreach (var s in sessions.Values)
            {
                if (next.ContainsId(s.Id)) continue;
                if (s.Calls.Count > 0 || s.Unsent || s.Unread || s.SavePending) lost.Add(s.Descriptor.Name);
                if (next.OverriddenBuiltInIds.Contains(s.Id)) split.Add(s.Descriptor.Name);
            }
            return lost.Count + split.Count > 0 ? ChatText.AskBeforeApplying(lost, split) : "";
        }

        public void OnSettingsApplied()
        {
            if (disposed) return;
            foreach (var s in new List<ChatSession>(sessions.Values))
            {
                var d = deps.Find(s.Id);
                if (d == null)
                {
                    Remove(s);
                    if (unreadId == s.Id) unreadId = OtherUnread();
                    if (boundId == s.Id) boundId = "";
                }
                else if (!d.Target.SameConnectionAs(s.Descriptor.Target)) Reconnect(s, d);
                else s.Descriptor = d;
            }
            if (boundId.Length > 0 && deps.Find(boundId) == null) boundId = "";
            if (visible) Open(); else Publish();
        }

        public void OnRoster(InstanceRosterView view)
        {
            roster = view;
            if (disposed) return;
            foreach (var s in sessions.Values)
            {
                s.Kind = deps.KindOf(s.Id);
                var item = Item(s.Id);
                string key = item != null && item.IsAlive ? "alive " + item.Subtitle : "dead";
                if (key == s.RosterKey) continue;
                bool first = s.RosterKey.Length == 0;
                s.RosterKey = key;
                if (!first && s.Ready && s.Surface != null) s.Surface.Post(ChatBridge.Refresh());
            }
            if (visible && boundId.Length == 0 && (deps.SelectedId() != "" || deps.Searching() != saidSearching)) Open();
            else Publish();
        }

        public void SetTheme(ChatTheme next)
        {
            theme = next;
            foreach (var s in sessions.Values) if (s.Surface != null) s.Surface.SetTheme(next);
        }

        public void Reopen()
        {
            var s = Bound();
            if (s != null)
            {
                s.Notice = "";
                s.NoticeActions = null;
                if (s.Surface != null && s.Ready && !s.Usable) SetBand(s, ChatText.Asking, ChatAction.None);
            }
            if (visible) Open();
        }

        // ------------------------------------------------------------ showing
        ChatSession Bound()
        {
            ChatSession s;
            return boundId.Length > 0 && sessions.TryGetValue(boundId, out s) ? s : null;
        }

        void Open(bool toUnread = false)
        {
            if (shell == null) return;
            if (toUnread && unreadId.Length > 0 && deps.Find(unreadId) != null && unreadId != boundId) { LeaveBound(); boundId = unreadId; }
            if (boundId.Length == 0 || deps.Find(boundId) == null) boundId = deps.SelectedId() ?? "";
            var d = boundId.Length > 0 ? deps.Find(boundId) : null;
            if (d == null)
            {
                boundId = "";
                bool searching = deps.Searching();
                saidSearching = searching;
                shell.ShowNotice(searching ? ChatText.Searching : ChatText.NoServer,
                    searching ? new ChatAction[0] : new[] { ChatAction.OpenSettings });
                Publish();
                return;
            }

            ChatSession s;
            if (!sessions.TryGetValue(boundId, out s))
            {
                s = new ChatSession(boundId) { Kind = deps.KindOf(boundId) };
                Connect(s, d);
                sessions[boundId] = s;
            }
            s.Unread = false;
            if (unreadId == boundId) unreadId = OtherUnread();
            if (s.Notice.Length > 0) shell.ShowNotice(s.Notice, s.NoticeActions);
            else if (s.Surface == null) CreateSurface(s);
            else if (s.Ready)
            {
                shell.ShowPage(s.Surface);
                s.Surface.Post(ChatBridge.Refresh());
            }
            else shell.ShowOpening(s.Asking ? ChatText.Asking : ChatText.Opening);
            Publish();
        }

        string OtherUnread()
        {
            foreach (var s in sessions.Values) if (s.Unread) return s.Id;
            return "";
        }

        void CreateSurface(ChatSession s)
        {
            shell.ShowOpening(ChatText.Opening);
            IChatSurface surface;
            try { surface = deps.CreateSurface(); }
            catch (ChatUnavailableException e) { ShowUnavailable(s, e.Reason); return; }

            s.Surface = surface;
            s.Ready = false;
            s.SavePending = false;
            s.Postponed = 0;
            s.PostponedUntil = DateTime.MinValue;
            surface.Ready += delegate
            {
                if (s.Surface != surface) return;
                s.Ready = true;
                PostGate(s);
                if (visible && boundId == s.Id) shell.ShowPage(surface);
            };
            surface.Broken += delegate(string names)
            {
                if (s.Surface != surface) return;
                Fail(s, ChatText.Broken(names), "broken", ChatAction.OpenFull);
            };
            surface.Died += delegate(string kind)
            {
                if (s.Surface != surface) return;
                Fail(s, ChatText.Died, kind, ChatAction.Reopen);
            };
            surface.OpenFailed += delegate(string reason)
            {
                if (s.Surface != surface) return;
                DropSurface(s);
                ShowUnavailable(s, reason);
            };
            surface.ChatRequested += delegate(int id, string body) { if (s.Surface == surface) Send(s, id, body); };
            surface.AbortRequested += delegate(int id) { if (s.Surface == surface) Abort(s, id); };
            surface.Saved += delegate(int id)
            {
                if (s.Surface != surface || s.Calls.Count > 0) return;
                s.SavePending = false;
                s.Postponed = 0;
                if (s.Band == ChatText.NotSaved) SetBand(s, "", ChatAction.None);
                Tick();
            };
            surface.Held += delegate(bool unsent, bool originals)
            {
                if (s.Surface != surface) return;
                s.Unsent = unsent;
                s.Originals = originals;
            };
            surface.Pressed += delegate { if (s.Surface == surface && visible && boundId == s.Id) shell.CloseMenus(); };
            surface.EscapePressed += delegate { if (visible && boundId == s.Id) shell.HideWindow(); };
            surface.InfoRequested += delegate(Action<ChatServerState> answer) { ReadInfo(s, answer); };
            shell.Attach(surface);
            surface.Open(ChatIdentity.HostFor(s.Id), deps.Language, theme);
        }

        void ShowUnavailable(ChatSession s, string reason)
        {
            Fail(s, ChatText.SurfaceUnavailable(reason), reason, reason == "runtime"
                ? new[] { ChatAction.InstallRuntime, ChatAction.Retry, ChatAction.OpenFull }
                : new[] { ChatAction.Retry, ChatAction.OpenFull });
        }

        void Fail(ChatSession s, string text, string logKind, params ChatAction[] actions)
        {
            if (deps.LogSurface != null) deps.LogSurface(s.Id, logKind);
            AbortAll(s);
            DropSurface(s);
            s.Notice = text;
            s.NoticeActions = actions;
            if (visible && boundId == s.Id) shell.ShowNotice(text, actions);
        }

        void LeaveBound()
        {
            var s = Bound();
            if (s != null && visible) s.HiddenAt = deps.Now();
        }

        // ------------------------------------------------------------ talking
        void Connect(ChatSession s, InstanceDescriptor d)
        {
            s.Descriptor = d;
            s.Info = deps.CreateInfo(d, delegate { return s.Kind; });
            s.Transport = deps.CreateTransport(d, s.Info);
        }

        void Reconnect(ChatSession s, InstanceDescriptor d)
        {
            foreach (int id in new List<int>(s.Calls.Keys))
            {
                s.Calls[id].Abort();
                Ended(s, id, ChatBridge.Fail(id, ChatText.SettingsChanged));
            }
            s.Transport.Dispose();
            s.Model = "";
            s.Band = "";
            s.Notice = "";
            s.Kind = ServerKind.Unknown;
            s.Asking = false;
            s.Usable = false;                                  // another address or key has to show that it can answer
            if (s.Ready) PostGate(s);
            Connect(s, d);
            if (s.Ready && s.Surface != null) s.Surface.Post(ChatBridge.Refresh());
        }

        // The page stays closed to writing until the server once said that it can answer. After that it is never closed again:
        // what goes wrong later is told in the conversation, not by taking the box away from under the user's hands.
        void Judge(ChatSession s, ChatServerState state)
        {
            s.Asking = false;
            if (s.Usable) return;
            s.Why = state.Failure;
            s.Usable = state.Failure == ChatFailure.None;
            if (s.Usable) SetBand(s, "", ChatAction.None);
            else SetBand(s, ChatText.LockBand(s.Why), ChatText.LockAction(s.Why));
            if (s.Ready) PostGate(s);
        }

        void PostGate(ChatSession s)
        {
            if (s.Surface != null) s.Surface.Post(ChatBridge.Gate(s.Usable));
        }

        void ReadInfo(ChatSession s, Action<ChatServerState> answer)
        {
            var info = s.Info;
            var surface = s.Surface;
            s.Asking = true;
            if (!s.Ready && visible && boundId == s.Id) shell.ShowOpening(ChatText.Asking);
            deps.Background(delegate
            {
                ChatServerState state;
                try { state = info.Read(CancellationToken.None); }
                catch { state = ChatServerState.Unknown(s.Kind, ChatFailure.Unreachable); }
                deps.Dispatch(delegate
                {
                    // the answer starts the page, so what it may do must be known before
                    if (!disposed && s.Info == info && s.Surface == surface) Judge(s, state);
                    answer(state);
                    if (disposed || s.Info != info || state.Model.Length == 0) return;
                    if (s.Model.Length > 0 && s.Model != state.Model) SetBand(s, ChatText.ModelChanged(state.Model), ChatAction.None);
                    s.Model = state.Model;
                });
            });
        }

        void Send(ChatSession s, int id, string body)
        {
            if (s.Calls.ContainsKey(id)) return;
            if (!s.Usable) { s.Surface.Post(ChatBridge.Fail(id, ChatText.NotReady)); return; }
            SetBand(s, "", ChatAction.None);
            s.SavePending = true;
            s.Calls[id] = null;
            s.Calls[id] = s.Transport.Send(body, new Relay(this, s, id, s.Surface));
        }

        void Abort(ChatSession s, int id)
        {
            IChatCall call;
            if (!s.Calls.TryGetValue(id, out call)) return;
            if (call != null) call.Abort();
            s.Calls.Remove(id);
            s.LastEnd = deps.Now();
        }

        void AbortAll(ChatSession s)
        {
            foreach (var call in new List<IChatCall>(s.Calls.Values)) if (call != null) call.Abort();
            s.Calls.Clear();
        }

        void Ended(ChatSession s, int id, string message)
        {
            if (!s.Calls.Remove(id)) return;
            s.LastEnd = deps.Now();
            if (s.Surface != null) s.Surface.Post(message);
            if (!(visible && boundId == s.Id))
            {
                s.Unread = true;
                unreadId = s.Id;
                Publish();
            }
        }

        void Failed(ChatSession s, int id, ChatProblem p)
        {
            if (s.Calls.ContainsKey(id)) SetBand(s, ChatText.Band(p.Failure), ChatText.ActionFor(p.Failure));
            Ended(s, id, ChatBridge.Fail(id, ChatText.For(p)));
        }

        // From the transport's thread to the page. The session may have lost this call, or this page, by the time it arrives.
        class Relay : IChatListener
        {
            readonly ChatCoordinator owner;
            readonly ChatSession session;
            readonly int id;
            readonly IChatSurface surface;

            public Relay(ChatCoordinator owner, ChatSession session, int id, IChatSurface surface)
            {
                this.owner = owner;
                this.session = session;
                this.id = id;
                this.surface = surface;
            }

            void Ui(Action action)
            {
                owner.deps.Dispatch(delegate
                {
                    if (!owner.disposed && session.Surface == surface && session.Calls.ContainsKey(id)) action();
                });
            }

            public void Head(int status, string contentType) { Ui(delegate { surface.Post(ChatBridge.Head(id, status, contentType)); }); }
            public void Data(byte[] bytes)
            {
                string message = ChatBridge.Data(id, bytes);
                Ui(delegate { surface.Post(message); });
            }
            public void End() { Ui(delegate { owner.Ended(session, id, ChatBridge.End(id)); }); }
            public void Fail(ChatProblem problem) { Ui(delegate { owner.Failed(session, id, problem); }); }
        }

        // ------------------------------------------------------------ giving memory back
        public void Tick()
        {
            if (disposed) return;
            var now = deps.Now();
            var shown = Bound();
            if (visible && shown != null && shown.Surface != null && shown.Ready && !shown.Usable && !shown.Asking)
                shown.Surface.Post(ChatBridge.Refresh());      // opens by itself once the server can answer
            foreach (var s in new List<ChatSession>(sessions.Values))
            {
                if (s.Surface == null || s.Calls.Count > 0) continue;
                bool bound = s.Id == boundId;
                if (bound && visible) continue;
                // Discarding loses attachments for good, and a slow model's answer may come long after the user left:
                // an answer not seen yet, or attachments not sent yet, stop the clock.
                if (s.Unread || s.Unsent) continue;
                // pictures the next question needs: half an hour; the bound chat: five minutes; one moved away from: just long
                // enough for the page to tell what it holds
                var idleSince = s.HiddenAt > s.LastEnd ? s.HiddenAt : s.LastEnd;
                var keep = s.Originals ? KeepOriginals : bound ? KeepAlive : KeepLeft;
                if (now - idleSince < keep) continue;
                if (s.SavePending)
                {
                    if (now < s.PostponedUntil) continue;
                    if (s.Postponed < MaxPostpone)
                    {
                        s.Postponed++;
                        s.PostponedUntil = now + PostponeBy;
                        continue;
                    }
                    // never said to be saved (no room left, most likely): then this page is the only copy
                    if (s.Band != ChatText.NotSaved)
                    {
                        if (deps.LogSurface != null) deps.LogSurface(s.Id, "kept-unsaved");
                        SetBand(s, ChatText.NotSaved, ChatAction.None);
                    }
                    continue;
                }
                DropSurface(s);
            }
        }

        void DropSurface(ChatSession s)
        {
            var surface = s.Surface;
            s.Surface = null;
            s.Ready = false;
            s.SavePending = false;
            s.Usable = false;
            s.Asking = false;
            s.Band = "";
            s.BandAction = ChatAction.None;
            s.Unsent = false;
            s.Originals = false;
            if (surface != null) try { surface.Dispose(); } catch { }
        }

        void Remove(ChatSession s)
        {
            AbortAll(s);
            DropSurface(s);
            s.Transport.Dispose();
            sessions.Remove(s.Id);
        }

        // ------------------------------------------------------------ the header
        void SetBand(ChatSession s, string text, ChatAction action)
        {
            if (s.Band == text && s.BandAction == action) return;
            s.Band = text;
            s.BandAction = action;
            Publish();
        }

        InstanceMenuItemView Item(string id)
        {
            if (roster != null && roster.Items != null)
                foreach (var item in roster.Items) if (item.Id == id) return item;
            return null;
        }

        void Publish()
        {
            if (shell == null || disposed) return;
            var view = new ChatHeaderView { NewAnswer = unreadId.Length > 0 };
            var d = boundId.Length > 0 ? deps.Find(boundId) : null;
            if (d != null)
            {
                var item = Item(boundId);
                var s = Bound();
                view.InstanceId = boundId;
                view.Title = d.Name;
                view.IsAlive = item != null && item.IsAlive;
                view.StateKey = item != null ? item.StateKey : "error";
                view.Headline = item != null ? (item.Subtitle.Length > 0 ? item.Subtitle : item.StatusBadge) : "오프라인";
                if (s != null) { view.Band = s.Band; view.BandAction = s.BandAction; }
            }
            shell.UpdateChat(view);
        }

        public void Dispose()
        {
            if (disposed) return;
            foreach (var s in new List<ChatSession>(sessions.Values)) Remove(s);
            disposed = true;
        }
    }
}
