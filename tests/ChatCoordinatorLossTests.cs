using System;
using System.Collections.Generic;
using System.Linq;
using StrataTray.App;
using StrataTray.Domain;
using StrataTray.Domain.Chat;
using StrataTray.UI;
using StrataTray.UI.Chat;

namespace StrataTray.Tests
{
    // Nothing is lost without a word: the user is asked before settings take away a chat with something unsaved,
    // a page holding the only copy is kept, and a chat that cannot send says so. Fakes are in ChatCoordinatorTests.cs.
    static partial class ChatCoordinatorTests
    {
        static EffectiveInstanceSet Left(params string[] ids)
        {
            var list = new List<InstanceDescriptor>();
            foreach (string id in ids) list.Add(World.Make(id, "http://127.0.0.1:" + (100 + list.Count)));
            return EffectiveInstances.Compose(new string[0], list);
        }

        static void TestAskBeforeApplying()
        {
            var w = new World();
            Assert(w.Chat.AskBeforeApplying(Left("b")) == "", "no chat yet, no question");
            w.Started();
            Assert(w.Chat.AskBeforeApplying(Left("b")) == "", "nothing to lose, no question");

            w.Surface.Chat(1);
            Assert(w.Chat.AskBeforeApplying(Left("b")).Contains("name a"), "an answer is coming");
            Assert(w.Chat.AskBeforeApplying(Left("a", "b")) == "", "not when it stays");
            w.Transport.Last.Listener.End();
            Assert(w.Chat.AskBeforeApplying(Left("b")) != "", "not saved yet");
            w.Surface.SaySaved(1);
            Assert(w.Chat.AskBeforeApplying(Left("b")) == "", "saved");
            w.Surface.SayHeld(true, false);
            Assert(w.Chat.AskBeforeApplying(Left("b")) != "", "something not sent yet");
            w.Surface.SayHeld(false, true);
            Assert(w.Chat.AskBeforeApplying(Left("b")) == "", "kept pictures alone are no reason to ask");

            w = new World().Started();
            w.Surface.Chat(1);
            w.Close();
            w.Finish(1);
            Assert(w.Chat.AskBeforeApplying(Left("b")) != "", "an answer not seen yet");
        }

        static void TestAskOverridden()
        {
            // the same address as a built-in server: its chat goes out of reach, so the user is told even when nothing is lost
            var w = new World { Selected = BuiltInInstances.LaunchId };
            w.Instances.Add(BuiltInInstances.Launch);
            w.Started();
            var draft = new SettingsDraft();
            Assert(w.Chat.AskBeforeApplying(SettingsCoordinator.Preview(draft)) == "", "left as it is");
            draft.CustomInstances.Add(new CustomInstanceDraft { Id = "", Name = "mine", BaseUrl = "localhost:8080/v1" });
            string question = w.Chat.AskBeforeApplying(SettingsCoordinator.Preview(draft));
            Assert(question.Contains("Strata Launch") && question.Contains("같은 주소") && !question.Contains("사라집니다"), question);

            draft = new SettingsDraft();
            draft.DisabledBuiltInIds.Add(BuiltInInstances.LaunchId);
            Assert(w.Chat.AskBeforeApplying(SettingsCoordinator.Preview(draft)) == "", "switched off with nothing to lose");
            w.Surface.Chat(1);
            Assert(w.Chat.AskBeforeApplying(SettingsCoordinator.Preview(draft)).Contains("사라집니다"), "switched off while answering");
        }

        static void TestNotSaved()
        {
            var w = new World().Started();
            w.Surface.Chat(1);
            w.Transport.Last.Listener.End();
            w.Close();
            for (int i = 0; i < 300; i++) w.Wait(6);
            Assert(!w.Surface.Disposed, "a page that holds the only copy is kept");
            Assert(w.Log.Count == 1 && w.Log[0] == "a kept-unsaved", "and written down once");
            w.Show();
            Assert(w.Shell.Header.Band == ChatText.NotSaved, "the user is told");
            w.Surface.SaySaved(1);
            Assert(w.Shell.Header.Band == "", "saved after all");
            w.Close().Wait(5.1);
            Assert(w.Surface.Disposed, "then it may go");
        }

        static void TestNotReadySend()
        {
            var w = new World().Fails(ChatFailure.Unreachable).Started();
            w.Surface.Chat(3);
            Assert(w.Transport.Calls.Count == 0 && w.Surface.Posted.Last() == "fail 3\n" + ChatText.NotReady, "nothing leaves a closed chat, and the page is told");
        }

        static void TestRuntimeInstalled()
        {
            var w = new World { Unavailable = "runtime" };
            w.Show();
            Assert(w.Shell.Actions.Contains(ChatAction.Retry), "after installing there must be a way on");
        }
    }
}
