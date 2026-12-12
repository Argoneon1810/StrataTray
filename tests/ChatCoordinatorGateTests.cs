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
    // The chat stays closed to writing until everything is there. Fakes are in ChatCoordinatorTests.cs.
    static partial class ChatCoordinatorTests
    {
        const string Open = "gate 0\nopen", ReadOnly = "gate 0\nread", Refresh = "refresh 0\n";

        static string LastGate(Surface s) { return s.Posted.LastOrDefault(m => m.StartsWith("gate")); }

        static void TestGate()
        {
            // nothing to write in before everything is there
            var w = new World();
            w.Show();
            Assert(w.Shell.Showing == "opening" && w.Shell.OpeningText == ChatText.Opening, "opening");
            var wait = new List<Action>();
            w.Hold = wait;
            w.Surface.Info();
            Assert(w.Shell.Showing == "opening" && w.Shell.OpeningText == ChatText.Asking && LastGate(w.Surface) == null, "asking the server: still only the shape");
            wait[0]();
            Assert(w.Shell.Showing == "opening", "until the page says it has read everything");
            w.Surface.SayReady();
            Assert(w.Shell.Page == w.Surface && LastGate(w.Surface) == Open && w.Shell.Header.Band == "", "then it opens, to be written in");
            w.Hold = null;

            // shown again: at once, without closing
            w.Close().Show();
            Assert(w.Shell.Page == w.Surface && LastGate(w.Surface) == Open, "known already: no waiting");

            // once usable, never taken back
            foreach (var f in new[] { ChatFailure.Unreachable, ChatFailure.NoModel, ChatFailure.KeyRejected })
            {
                w.Fails(f).Surface.Info();
                Assert(LastGate(w.Surface) == Open && w.Shell.Page == w.Surface, f + " while open must not close it");
            }

            // could not work when opened: to be read only, and says why
            foreach (var f in new[] { ChatFailure.Unreachable, ChatFailure.GatewayDown, ChatFailure.NoModel, ChatFailure.KeyRejected, ChatFailure.Certificate })
            {
                w = new World().Fails(f).Started();
                Assert(w.Shell.Page == w.Surface && LastGate(w.Surface) == ReadOnly, f + ": the past can be read");
                Assert(w.Shell.Header.Band == ChatText.LockBand(f) && w.Shell.Header.BandAction == ChatText.LockAction(f), f + ": why, and what to do");
            }
            w = new World { State = new ChatServerState(ServerKind.App, "", "", null, true) }.Started();
            Assert(LastGate(w.Surface) == ReadOnly && w.Shell.Header.Band == ChatText.LockBand(ChatFailure.NoModel), "no model is loaded");

            // a server that just does not tell is tried
            w = new World().Fails(ChatFailure.None).Started();
            Assert(LastGate(w.Surface) == Open, "not told is not a no");

            // opens by itself
            w = new World().Fails(ChatFailure.Unreachable).Started();
            w.Surface.Posted.Clear();
            w.Chat.Tick();
            Assert(w.Surface.Posted.Contains(Refresh), "asks again while it is on screen");
            w.Surface.Info();
            Assert(LastGate(w.Surface) == ReadOnly, "still not");
            w.Works().Surface.Info();
            Assert(LastGate(w.Surface) == Open && w.Shell.Header.Band == "", "there it is");
            w.Surface.Posted.Clear();
            w.Chat.Tick();
            Assert(w.Surface.Posted.Count == 0, "then it stops asking");
            w = new World().Fails(ChatFailure.Unreachable).Started();
            w.Close();
            w.Surface.Posted.Clear();
            w.Chat.Tick();
            Assert(w.Surface.Posted.Count == 0, "nor while nobody looks");

            // one question at a time
            w = new World().Fails(ChatFailure.Unreachable).Started();
            w.Hold = wait = new List<Action>();
            w.Surface.Info();
            w.Surface.Posted.Clear();
            w.Chat.Tick();
            Assert(w.Surface.Posted.Count == 0, "not while the last one is not answered");

            // by hand
            w = new World().Fails(ChatFailure.NoModel).Started();
            w.Surface.Posted.Clear();
            w.Chat.Reopen();
            Assert(w.Surface.Posted.Contains(Refresh) && w.Shell.Header.Band == ChatText.Asking, "trying again");

            // other address or key: shown again that it works
            w = new World().Started();
            w.Instances[0] = World.Make("a", "http://127.0.0.1:2");
            w.Chat.OnSettingsApplied();
            Assert(LastGate(w.Surface) == ReadOnly, "a changed server is asked first");
            w.Surface.Info();
            Assert(LastGate(w.Surface) == Open, "then open");

            // a new page starts closed, and a late answer for the old one does not open it
            w = new World().Started();
            w.Hold = wait = new List<Action>();
            w.Surface.Info();
            w.Surface.SayDied("x");
            w.Chat.Reopen();
            var fresh = w.Surface;
            wait[0]();
            fresh.SayReady();
            Assert(LastGate(fresh) == ReadOnly, "what was said to the dead page does not count");
        }
    }
}
