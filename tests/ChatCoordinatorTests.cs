using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using StrataTray.App;
using StrataTray.Domain;
using StrataTray.Domain.Chat;
using StrataTray.UI;
using StrataTray.UI.Chat;

namespace StrataTray.Tests
{
    // The chat's flow with fakes for the window, the page, the server and the clock.
    static partial class ChatCoordinatorTests
    {
        public static void RunAll(Action<string, Action> run)
        {
            run("ChatCoordinator_NothingBeforeFirstChat", TestLazy);
            run("ChatCoordinator_Binding", TestBinding);
            run("ChatCoordinator_NoTarget", TestNoTarget);
            run("ChatCoordinator_RelaysAnswer", TestRelay);
            run("ChatCoordinator_FailureTextAndBand", TestFailure);
            run("ChatCoordinator_Discard", TestDiscard);
            run("ChatCoordinator_KeepsWhatWouldBeLost", TestHeld);
            run("ChatCoordinator_DiscardWaitsForSaved", TestDiscardSaved);
            run("ChatCoordinator_MovedAwayKeepsAnswering", TestMovedAway);
            run("ChatCoordinator_ReopenView", TestReopen);
            run("ChatCoordinator_SettingsChange", TestSettings);
            run("ChatCoordinator_SurfaceFailures", TestSurfaceFailures);
            run("ChatCoordinator_RefreshAndModelChange", TestRefresh);
            run("ChatCoordinator_ClosedUntilUsable", TestGate);
            run("ChatCoordinator_AsksBeforeApplyingSettings", TestAskBeforeApplying);
            run("ChatCoordinator_AsksWhenBuiltInIsOverridden", TestAskOverridden);
            run("ChatCoordinator_KeepsWhatIsNotSaved", TestNotSaved);
            run("ChatCoordinator_SendsNothingWhileClosed", TestNotReadySend);
            run("ChatCoordinator_RetryAfterInstall", TestRuntimeInstalled);
            run("ChatCoordinator_Dispose", TestDispose);
            run("AppBuilder_PageLanguage", delegate { Assert(AppBuilder.PageLanguage("ko") == "ko" && AppBuilder.PageLanguage("sv") == "en", "language"); });
        }

        static void Assert(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }

        class Surface : IChatSurface
        {
            public string Host;
            public bool Disposed;
            public ChatTheme Theme;
            public readonly List<string> Posted = new List<string>();
            public event Action Ready;
            public event Action<string> Broken;
            public event Action<int, string> ChatRequested;
            public event Action<int> AbortRequested;
            public event Action<int> Saved;
            public event Action<bool, bool> Held;
            public void SayHeld(bool unsent, bool originals) { Held(unsent, originals); }
            public event Action Pressed;
            public void Press() { Pressed(); }
            public event Action EscapePressed;
            public event Action<Action<ChatServerState>> InfoRequested;
            public event Action<string> Died;
            public event Action<string> OpenFailed;

            public void Open(string host, string language, ChatTheme theme) { Host = host; Theme = theme; }
            public void ShowPage() { }
            public void HidePage() { }
            public void FocusInput() { }
            public void SetTheme(ChatTheme theme) { Theme = theme; }
            public void Post(string message) { Posted.Add(message); }
            public void Dispose() { Disposed = true; }

            public void SayReady() { Info(); Ready(); }      // the page asks, then says that it is ready
            public void SayBroken(string s) { Broken(s); }
            public void SayDied(string s) { Died(s); }
            public void SayOpenFailed(string s) { OpenFailed(s); }
            public void Chat(int id, string body = "{}") { ChatRequested(id, body); }
            public void Abort(int id) { AbortRequested(id); }
            public void SaySaved(int id) { Saved(id); }
            public void Escape() { EscapePressed(); }
            public ChatServerState Info() { ChatServerState got = null; InfoRequested(delegate(ChatServerState s) { got = s; }); return got; }
        }

        class Call : IChatCall
        {
            public string Body;
            public IChatListener Listener;
            public bool Aborted;
            public void Abort() { Aborted = true; }
        }

        class Transport : IChatTransport
        {
            public readonly List<Call> Calls = new List<Call>();
            public InstanceDescriptor Target;
            public bool Disposed;
            public IChatCall Send(string body, IChatListener l)
            {
                var c = new Call { Body = body, Listener = l };
                Calls.Add(c);
                return c;
            }
            public void Dispose() { Disposed = true; }
            public Call Last { get { return Calls[Calls.Count - 1]; } }
        }

        class Info : IChatServerInfo
        {
            public Func<ChatServerState> Answer;
            public ChatServerState Read(CancellationToken ct) { return Answer(); }
        }

        class Shell : IChatShell
        {
            public string Showing = "";
            public IChatSurface Page;
            public ChatAction[] Actions;
            public ChatHeaderView Header = new ChatHeaderView();
            public int Hidden;
            public void Attach(IChatSurface s) { }
            public string OpeningText = "";
            public void ShowOpening(string text) { Showing = "opening"; OpeningText = text; Page = null; }
            public void ShowPage(IChatSurface s) { Showing = "page"; Page = s; }
            public void ShowNotice(string text, ChatAction[] actions) { Showing = text; Actions = actions; Page = null; }
            public void UpdateChat(ChatHeaderView v) { Header = v; }
            public void HideWindow() { Hidden++; }
            public int MenusClosed;
            public void CloseMenus() { MenusClosed++; }
        }

        class World
        {
            public readonly List<InstanceDescriptor> Instances = new List<InstanceDescriptor>();
            public readonly List<Surface> Surfaces = new List<Surface>();
            public readonly List<Transport> Transports = new List<Transport>();
            public readonly List<string> Log = new List<string>();
            public readonly Shell Shell = new Shell();
            public readonly ChatCoordinator Chat;
            public DateTime Now = new DateTime(2026, 1, 1);
            public string Selected = "a";
            public bool Searching;
            public string Unavailable;
            public List<Action> Hold;             // while set, server questions wait here for their answer
            public ChatServerState State = new ChatServerState(ServerKind.Cli, "m1", "", true, false);

            public World()
            {
                foreach (string id in new[] { "a", "b", "c" }) Instances.Add(Make(id, "http://127.0.0.1:1"));
                Chat = new ChatCoordinator(new ChatDependencies
                {
                    Find = delegate(string id) { return Instances.FirstOrDefault(i => i.Id == id); },
                    KindOf = delegate { return ServerKind.Cli; },
                    SelectedId = delegate { return Selected; },
                    Searching = delegate { return Searching; },
                    CreateSurface = delegate
                    {
                        if (Unavailable != null) throw new ChatUnavailableException(Unavailable);
                        Surfaces.Add(new Surface());
                        return Surface;
                    },
                    CreateInfo = delegate { return new Info { Answer = delegate { return State; } }; },
                    CreateTransport = delegate(InstanceDescriptor d, IChatServerInfo i) { Transports.Add(new Transport { Target = d }); return Transport; },
                    Dispatch = delegate(Action a) { a(); },
                    Background = delegate(Action a) { if (Hold != null) Hold.Add(a); else a(); },
                    Now = delegate { return Now; },
                    LogSurface = delegate(string id, string kind) { Log.Add(id + " " + kind); }
                });
                Chat.Bind(Shell, ChatTheme.Dark);
            }

            public static InstanceDescriptor Make(string id, string url) { return new InstanceDescriptor(id, InstanceOrigin.Custom, "name " + id, new ConnectionTarget(url, "")); }
            public Surface Surface { get { return Surfaces[Surfaces.Count - 1]; } }
            public Transport Transport { get { return Transports[Transports.Count - 1]; } }
            public Surface Of(string id) { return Surfaces.LastOrDefault(s => s.Host == ChatIdentity.HostFor(id)); }

            public World Show() { Chat.SetVisible(true, true); return this; }
            public World Close() { Chat.SetVisible(false, false); return this; }
            public World ToDashboard() { Chat.SetVisible(false, true); return this; }
            public World Started() { Show(); Surface.Info(); Surface.SayReady(); return this; }
            public World Fails(ChatFailure f) { State = ChatServerState.Unknown(ServerKind.Cli, f); return this; }
            public World Works() { State = new ChatServerState(ServerKind.Cli, "m1", "", true, false); return this; }
            public World Wait(double minutes) { Now = Now.AddMinutes(minutes); Chat.Tick(); return this; }
            public void Finish(int id) { Transport.Last.Listener.End(); Surface.SaySaved(id); }

            public InstanceRosterView Roster(string id, string model, bool alive)
            {
                var v = new InstanceRosterView { SelectedInstanceId = Selected };
                v.Items.Add(new InstanceMenuItemView { Id = id, Title = "t", Subtitle = model, StatusBadge = "대기", StateKey = "idle", IsAlive = alive });
                return v;
            }
        }

        static void TestLazy()
        {
            var w = new World();
            w.Chat.OnRoster(w.Roster("a", "m", true));
            w.Chat.OnInstanceChosen("b");
            w.Chat.OnSettingsApplied();
            w.Chat.Tick();
            w.Chat.SetTheme(ChatTheme.Light);
            Assert(w.Surfaces.Count == 0 && w.Transports.Count == 0, "nothing may be made before the first chat");
            Assert(!w.Chat.ReopensAsChat(), "opens as the dashboard");
            w.Selected = "b";
            w.Show();
            Assert(w.Chat.BoundId == "b" && w.Shell.Showing == "opening" && w.Surface.Host == ChatIdentity.HostFor("b"), "binds to what is selected then");
            w.Surface.SayReady();
            Assert(w.Shell.Page == w.Surface && w.Shell.Header.Title == "name b", "page and header");
        }

        static void TestBinding()
        {
            var w = new World().Started();
            w.Selected = "b";                                              // auto-tracking moved
            w.Chat.OnRoster(w.Roster("b", "m", true));
            Assert(w.Chat.BoundId == "a", "auto-tracking must not move the chat");
            w.Close().Show();
            Assert(w.Chat.BoundId == "a" && w.Surfaces.Count == 1 && w.Shell.Page == w.Surface, "closing must not move the chat");
            w.ToDashboard().Show();
            Assert(w.Chat.BoundId == "a", "the dashboard tab must not move the chat");
            w.Chat.OnInstanceChosen("auto");
            Assert(w.Chat.BoundId == "a", "choosing auto must not move the chat");
            w.Close().Wait(6);
            Assert(w.Of("a").Disposed, "discarded");
            w.Show();
            Assert(w.Chat.BoundId == "a" && w.Surfaces.Count == 2, "discarding must not move the chat");
            w.Surface.SayReady();

            w.Chat.OnInstanceChosen("b");
            Assert(w.Chat.BoundId == "b" && w.Of("b") != null && w.Shell.Showing == "opening", "choosing an instance moves the chat");
            w.Of("b").SayReady();
            w.Close();
            w.Chat.OnInstanceChosen("c");
            Assert(w.Chat.BoundId == "c" && w.Of("c") == null, "also while closed, without opening a page");
            w.Show();
            Assert(w.Of("c") != null, "then it opens");
            w.Chat.OnInstanceChosen("nobody");
            Assert(w.Chat.BoundId == "c", "an unknown instance is ignored");

            w.Instances.RemoveAll(i => i.Id == "c");
            w.Close();
            w.Chat.OnSettingsApplied();
            Assert(w.Chat.BoundId == "", "a deleted instance is let go");
            w.Show();
            Assert(w.Chat.BoundId == "b", "the next chat starts with what is selected");
        }

        static void TestNoTarget()
        {
            var w = new World { Selected = "", Searching = true };
            w.Show();
            Assert(w.Shell.Showing == ChatText.Searching && w.Surfaces.Count == 0 && w.Chat.BoundId == "", "searching");
            w.Searching = false;
            w.Chat.OnRoster(new InstanceRosterView());
            Assert(w.Shell.Showing == ChatText.NoServer && w.Shell.Actions.Contains(ChatAction.OpenSettings), "none");
            w.Selected = "b";
            w.Chat.OnRoster(w.Roster("b", "m", true));
            Assert(w.Chat.BoundId == "b" && w.Surfaces.Count == 1, "a server that comes up is opened");
        }

        static void TestRelay()
        {
            var w = new World().Started();
            w.Surface.Chat(7, "{\"한\":1}");
            Assert(w.Transport.Last.Body == "{\"한\":1}", "the body goes on unread");
            var l = w.Transport.Last.Listener;
            w.Surface.Posted.Clear();
            l.Head(200, "text/event-stream");
            l.Data(new byte[] { 104, 105 });
            l.End();
            Assert(string.Join("|", w.Surface.Posted) == "head 7\n200 text/event-stream|data 7\naGk=|end 7\n", string.Join("|", w.Surface.Posted));
            l.Data(new byte[] { 1 });
            l.End();
            Assert(w.Surface.Posted.Count == 3, "nothing after the end");

            w.Surface.Chat(8);
            var call = w.Transport.Last;
            w.Surface.Abort(8);
            Assert(call.Aborted, "stop must reach the server");
            call.Listener.Data(new byte[] { 1 });
            Assert(w.Surface.Posted.Count == 3, "nothing after a stop");
            w.Surface.Abort(99);
            w.Surface.Escape();
            Assert(w.Shell.Hidden == 1, "Esc hides the window");
            w.Surface.Press();
            Assert(w.Shell.MenusClosed == 1, "a press on the page closes open menus");
            var old = w.Surface;
            w.Chat.OnInstanceChosen("b");
            old.Press();
            Assert(w.Shell.MenusClosed == 1, "a page that is not shown has no say");
        }

        static void TestFailure()
        {
            var w = new World().Started();
            w.Surface.Chat(1);
            w.Transport.Last.Listener.Fail(new ChatProblem(ChatFailure.KeyRejected, ServerKind.Cli, 401));
            Assert(w.Surface.Posted.Last() == "fail 1\n" + ChatText.For(new ChatProblem(ChatFailure.KeyRejected, ServerKind.Cli, 401)), "words in the conversation");
            Assert(w.Shell.Header.Band.Length > 0 && w.Shell.Header.BandAction == ChatAction.OpenSettings, "and what to do above it");
            w.Surface.Chat(2);
            Assert(w.Shell.Header.Band == "", "a new question clears it");
            w.Transport.Last.Listener.Fail(new ChatProblem(ChatFailure.Interrupted, ServerKind.Cli, 200));
            Assert(w.Shell.Header.Band == "", "no band where there is nothing to press");
        }

        static void TestDiscard()
        {
            var w = new World().Started();
            w.Wait(60);
            Assert(!w.Surface.Disposed, "never while it is on screen");
            w.Close().Wait(4.9);
            Assert(!w.Surface.Disposed, "not before five minutes");
            w.Wait(0.2);
            Assert(w.Surface.Disposed, "after five minutes");
            w.Wait(10);

            w = new World().Started();
            w.ToDashboard().Wait(5.1);
            Assert(w.Surface.Disposed, "the dashboard tab of a pinned window counts as out of sight");

            w = new World().Started();
            w.Surface.Chat(1);
            w.Close();
            for (int i = 0; i < 10; i++) w.Wait(6);
            Assert(!w.Surface.Disposed, "not while an answer is coming, however long it takes");
            w.Finish(1);
            w.Wait(600);
            Assert(!w.Surface.Disposed, "an answer nobody has seen stops the clock");
            w.Show().Close().Wait(4.9);
            Assert(!w.Surface.Disposed, "the clock starts when it was seen and closed");
            w.Wait(0.2);
            Assert(w.Surface.Disposed, "then five minutes");

            w = new World().Started();
            w.Close().Wait(4);
            w.Show().Close().Wait(4);
            Assert(!w.Surface.Disposed, "opening starts the clock again");
        }

        static void TestHeld()
        {
            var w = new World().Started();
            w.Surface.SayHeld(true, false);
            w.Close().Wait(600);
            Assert(!w.Surface.Disposed, "attachments not sent yet stop the clock");
            w.Show();
            w.Surface.SayHeld(false, false);
            w.Close().Wait(5.1);
            Assert(w.Surface.Disposed, "sent or removed: five minutes");

            w = new World().Started();
            w.Surface.SayHeld(false, true);
            w.Close().Wait(29);
            Assert(!w.Surface.Disposed, "pictures in the conversation: half an hour");
            w.Wait(1.1);
            Assert(w.Surface.Disposed, "then discarded");
            w.Show();
            w.Surface.SayReady();
            w.Close().Wait(5.1);
            Assert(w.Surface.Disposed, "a new page starts without anything to lose");

            foreach (bool unsent in new[] { true, false })
            {
                w = new World().Started();
                w.Surface.SayHeld(unsent, !unsent);
                w.Chat.OnInstanceChosen("b");
                w.Wait(10);
                Assert(!w.Of("a").Disposed, "moving to another instance must not lose them either");
                w.Chat.OnInstanceChosen("a");
                Assert(w.Surfaces.Count == 2 && w.Shell.Page == w.Of("a"), "and the same page comes back");
            }

            // two unread answers: seeing one leaves the mark for the other
            w = new World().Started();
            w.Surface.Chat(1);
            w.Chat.OnInstanceChosen("b");
            w.Of("b").SayReady();
            w.Of("b").Chat(1);
            w.Close();
            w.Transports[0].Last.Listener.End();
            w.Transports[1].Last.Listener.End();
            w.Show();
            Assert(w.Chat.BoundId == "b" && w.Shell.Header.NewAnswer, "the later one first, the mark stays");
            w.Close().Show();
            Assert(w.Chat.BoundId == "a" && !w.Shell.Header.NewAnswer, "then the other");
        }

        static void TestDiscardSaved()
        {
            var w = new World().Started();
            w.Surface.Chat(1);
            w.Transport.Last.Listener.End();
            w.Close().Wait(5.1);
            Assert(!w.Surface.Disposed, "not before the page says it is saved");
            w.Surface.SaySaved(1);
            Assert(w.Surface.Disposed && w.Log.Count == 0, "then at once, since the time is up");

            w = new World().Started();
            w.Surface.Chat(1);
            w.Transport.Last.Listener.End();
            w.Close();
            w.Wait(5.1).Wait(1.1).Wait(1.1);
            Assert(!w.Surface.Disposed, "put off three times");
            w.Wait(1.1);
            Assert(!w.Surface.Disposed && w.Log.Contains("a kept-unsaved"), "then kept, and written down");

            w = new World().Started();
            w.Surface.Chat(1);
            w.Transport.Last.Listener.End();
            w.Surface.Chat(2);
            w.Surface.SaySaved(1);
            w.Transport.Last.Listener.End();
            w.Close().Wait(5.1);
            Assert(!w.Surface.Disposed, "an earlier answer's 'saved' does not speak for a later one");
        }

        static void TestMovedAway()
        {
            var w = new World().Started();
            w.Chat.OnInstanceChosen("b");
            Assert(!w.Of("a").Disposed, "the page gets a moment to tell what it holds");
            w.Wait(0.1);
            Assert(w.Of("a").Disposed, "an idle page with nothing to lose is given back");
            w.Of("b").SayReady();

            w.Surface.Chat(1);
            var b = w.Of("b");
            var call = w.Transport.Last;
            w.Chat.OnInstanceChosen("c");
            w.Of("c").SayReady();
            w.Wait(1);
            Assert(!b.Disposed && !call.Aborted, "an answer goes on behind");
            call.Listener.Data(new byte[] { 1 });
            Assert(b.Posted.Last().StartsWith("data 1"), "to its own page");
            call.Listener.End();
            Assert(w.Shell.Header.NewAnswer, "its end is marked");
            b.SaySaved(1);
            w.Wait(60);
            Assert(!b.Disposed, "kept until it was seen");
            Assert(w.Chat.BoundId == "c", "the chat on screen does not move by itself");
            w.Chat.OnInstanceChosen("b");
            Assert(w.Shell.Page == b && !w.Shell.Header.NewAnswer, "there it is");
            w.Chat.OnInstanceChosen("c");
            w.Wait(0.1);
            Assert(b.Disposed, "seen and left: given back");
        }

        static void TestReopen()
        {
            var w = new World().Started();
            w.Close();
            Assert(w.Chat.ReopensAsChat(), "within five minutes: chat");
            w.Show().ToDashboard();
            Assert(!w.Chat.ReopensAsChat(), "left on the dashboard: dashboard");
            w.Show().Close().Wait(5.1);
            Assert(!w.Chat.ReopensAsChat(), "after five minutes: dashboard");

            w = new World().Started();
            w.Surface.Chat(1);
            w.Close();
            Assert(!w.Shell.Header.NewAnswer, "no mark while it is still coming");
            w.Wait(30);
            Assert(w.Chat.ReopensAsChat(), "an answer is coming: chat");
            w.Finish(1);
            Assert(w.Shell.Header.NewAnswer, "marked when it ended unseen");
            w.Wait(600);
            Assert(!w.Surface.Disposed && w.Shell.Header.NewAnswer && w.Chat.ReopensAsChat(), "the mark stays, and opens the chat");
            w.Surface.SayDied("x");
            Assert(w.Shell.Header.NewAnswer && w.Chat.ReopensAsChat(), "even when the page is gone");
            w.Show();
            Assert(!w.Shell.Header.NewAnswer, "seeing it clears the mark");

            w = new World().Started();
            w.Surface.Chat(1);
            w.ToDashboard();
            w.Finish(1);
            Assert(w.Shell.Header.NewAnswer && w.Chat.ReopensAsChat(), "an unread answer wins over the dashboard tab");

            w = new World().Started();
            w.Surface.Chat(1);
            w.Finish(1);
            Assert(!w.Shell.Header.NewAnswer, "no mark for what was seen");

            // the mark belongs to the instance that answered
            w = new World().Started();
            w.Surface.Chat(1);
            w.Chat.OnInstanceChosen("b");
            w.Close();
            w.Transports[0].Last.Listener.End();
            w.Show();
            Assert(w.Chat.BoundId == "a" && !w.Shell.Header.NewAnswer, "opening goes to the instance that answered");

            // choosing an instance by hand beats an unread answer elsewhere
            w = new World().Started();
            w.Surface.Chat(1);
            w.Chat.OnInstanceChosen("b");
            w.Transports[0].Last.Listener.End();
            w.Chat.OnInstanceChosen("c");
            Assert(w.Chat.BoundId == "c" && w.Shell.Header.NewAnswer, "a choice is a choice");
        }

        static void TestSettings()
        {
            var w = new World().Started();
            w.Surface.Chat(1);
            var old = w.Transport;
            w.Instances[0] = World.Make("a", "http://127.0.0.1:2");
            w.Chat.OnSettingsApplied();
            Assert(old.Last.Aborted && old.Disposed, "the old connection ends");
            Assert(w.Surface.Posted.Contains("fail 1\n" + ChatText.SettingsChanged), "and the page is told");
            w.Surface.Info();
            w.Surface.Chat(2);
            Assert(w.Transport != old && w.Transport.Target.BaseUrl == "http://127.0.0.1:2" && w.Transport.Calls.Count == 1, "the next one goes to the new address");
            Assert(w.Surfaces.Count == 1 && !w.Surface.Disposed, "same ID, same page");

            w.Instances[1] = new InstanceDescriptor("b", InstanceOrigin.Custom, "renamed", w.Instances[1].Target);
            w.Chat.OnSettingsApplied();
            Assert(!w.Transport.Disposed, "another instance's change does not touch this one");

            var call = w.Transport.Last;
            w.Instances.RemoveAt(0);
            w.Selected = "b";
            w.Chat.OnSettingsApplied();
            Assert(call.Aborted && w.Of("a").Disposed && w.Chat.BoundId == "b", "a deleted instance is closed, and the open chat goes on with the selected one");
        }

        static void TestSurfaceFailures()
        {
            var w = new World { Unavailable = "runtime" };
            w.Show();
            Assert(w.Shell.Showing == ChatText.SurfaceUnavailable("runtime") && w.Shell.Actions.Contains(ChatAction.InstallRuntime) && w.Shell.Actions.Contains(ChatAction.OpenFull), "no runtime");
            w.Close().Show();
            Assert(w.Shell.Showing == ChatText.SurfaceUnavailable("runtime"), "still says so");
            w.Unavailable = null;
            w.Chat.Reopen();
            Assert(w.Surfaces.Count == 1 && w.Shell.Showing == "opening", "trying again works");

            w.Surface.SayOpenFailed("UnauthorizedAccessException");
            Assert(w.Surface.Disposed && w.Shell.Actions.Contains(ChatAction.Retry), "could not open");
            w.Chat.Reopen();
            w.Surface.SayBroken("chat fetch");
            Assert(w.Surface.Disposed && w.Shell.Showing.Contains("chat fetch"), "page does not match");
            w.Chat.Reopen();
            w.Surface.SayReady();
            w.Surface.Chat(1);
            var call = w.Transport.Last;
            w.Surface.SayDied("RenderProcessExited");
            Assert(w.Surface.Disposed && call.Aborted && w.Shell.Showing == ChatText.Died && w.Shell.Actions.Contains(ChatAction.Reopen), "died");
            Assert(w.Log.Contains("a RenderProcessExited"), "written down");
            var dead = w.Surface;
            dead.SayReady();
            dead.Chat(2);
            Assert(w.Transport.Calls.Count == 1, "a dead page is not listened to");

            // the new page counts from 1 again: a late word of the dead page's first call is not its answer
            w.Chat.Reopen();
            w.Surface.SayReady();
            w.Surface.Chat(1);
            call.Listener.Data(new byte[] { 1 });
            call.Listener.End();
            w.Surface.Posted.Clear();
            w.Transport.Last.Listener.End();
            Assert(w.Surface.Posted.Count == 1 && w.Surface.Posted[0] == "end 1\n", "the new call must still be open");

            w = new World().Started();
            w.Close();
            w.Surface.SayDied("x");
            Assert(w.Shell.Showing == "page", "nothing pops up while closed");
        }

        static void TestRefresh()
        {
            var w = new World().Started();
            Assert(w.Surface.Info().Model == "m1", "the page gets what the server says");
            w.Chat.OnRoster(w.Roster("a", "m1", true));
            w.Surface.Posted.Clear();
            w.Chat.OnRoster(w.Roster("a", "m1", true));
            Assert(w.Surface.Posted.Count == 0, "no news, no refresh");
            w.Chat.OnRoster(w.Roster("a", "m2", true));
            Assert(w.Surface.Posted.Count == 1 && w.Surface.Posted[0] == "refresh 0\n", "another model: refresh");
            w.State = new ChatServerState(ServerKind.Cli, "m2", "", false, false);
            Assert(w.Surface.Info().Images == false && w.Shell.Header.Band == ChatText.ModelChanged("m2"), "and the user is told");
            w.Chat.OnRoster(new InstanceRosterView());
            w.Chat.OnRoster(w.Roster("a", "m2", true));
            Assert(w.Surface.Posted.Count == 3, "gone and back: refresh");
            w.Close();
            w.Surface.Posted.Clear();
            w.Show();
            Assert(w.Surface.Posted.Contains("refresh 0\n"), "shown again: refresh");
            Assert(w.Shell.Header.IsAlive && w.Shell.Header.Headline == "m2", "header");
            w.Chat.SetTheme(ChatTheme.Light);
            Assert(w.Surface.Theme == ChatTheme.Light, "theme");
        }

        static void TestDispose()
        {
            var w = new World().Started();
            w.Surface.Chat(1);
            var l = w.Transport.Last.Listener;
            w.Chat.Dispose();
            w.Chat.Dispose();
            Assert(w.Surface.Disposed && w.Transport.Disposed && w.Transport.Last.Aborted, "everything is closed");
            l.End();
            w.Chat.Tick();
            w.Chat.SetVisible(false, false);
            w.Chat.SetVisible(true, true);
            w.Chat.OnRoster(new InstanceRosterView());
            Assert(w.Surfaces.Count == 1, "and stays closed");
        }
    }
}
