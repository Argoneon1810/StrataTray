using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Text;
using StrataTray.Domain;
using StrataTray.Domain.Chat;
using StrataTray.UI;
using StrataTray.UI.Chat;

namespace StrataTray.Tests
{
    // The chat's UI layer without a window: messages, files, sentences, sizes, and the missing-WebView2 path.
    static class ChatUiTests
    {
        public static void RunAll(Action<string, Action> run)
        {
            run("ChatBridge_RejectsForeign", TestBridge);
            run("ChatAssets_OnlyOwnFiles", TestAssets);
            run("ChatAssets_HealthJson", TestHealth);
            run("ChatText_EveryFailureHasWords", TestText);
            run("ChatRuntime_Missing", TestRuntimeMissing);
            run("ChatRuntime_LoaderIsCheckedEveryTime", TestLoader);
            run("MiniForm_ClosePolicy", TestClosePolicy);
            run("MiniTabs_Sizes", TestSizes);
            run("MiniTabs_PlaceAndSavedPlace", TestPlace);
            run("LicenseDialog_ListsEveryPart", TestLicenses);
            run("Settings_ChatSize", TestChatSize);
        }

        static void TestChatSize()
        {
            string dir = TempDir();
            try
            {
                string path = Path.Combine(dir, "settings.json");
                File.WriteAllText(path, "{\"SchemaVersion\":2,\"MiniCount\":2}");
                var s = StrataTray.Infra.Settings.LoadStrict(path);
                Assert(s.ChatWidth == 480 && s.ChatHeight == 720, "a file from before has the default size");
                s.ChatWidth = 600;
                s.ChatHeight = 800;
                s.Clone().Save(path);
                var o = StrataTray.App.SettingsCoordinator.BuildViewOptions(StrataTray.Infra.Settings.LoadStrict(path));
                Assert(o.ChatWidth == 600 && o.ChatHeight == 800, "the size must survive copying, saving and loading");
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        static void Assert(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }

        static void TestBridge()
        {
            const string host = "i-00000000000000aa.stratatray.invalid", own = "https://" + host + "/?lang=ko";
            var m = ChatBridge.Read(own, host, "chat 7\n{\"a\":\"line\\n\"}\nsecond");
            Assert(m != null && m.Kind == ChatMessageKind.Chat && m.Id == 7 && m.Value == "{\"a\":\"line\\n\"}\nsecond", "the body must be passed on letter by letter");
            foreach (string kind in new[] { "abort", "saved", "ready", "broken", "escape", "press", "held" })
                Assert(ChatBridge.Read(own, host, kind + " 0\n") != null, kind);

            foreach (string source in new[] { "", null, "about:blank", "http://" + host + "/", "https://" + host + ":444/", "https://x" + host + "/",
                "https://i-00000000000000bb.stratatray.invalid/", "https://" + host + ".evil.example/", "https://evil.example/" + host })
                Assert(ChatBridge.Read(source, host, "abort 1\n") == null, "must be refused from " + source);
            Assert(ChatBridge.Read(own, "", "abort 1\n") == null, "no host yet");

            foreach (string text in new[] { null, "", "abort 1", "abort\n", " 1\n", "abort -1\n", "abort 1x\n", "abort  1\n", "abort 99999999999\n", "head 1\n200 x",
                "CHAT 1\n{}", "{\"t\":\"chat\"}", "\n", new string('a', 50) + " 1\n" })
                Assert(ChatBridge.Read(own, host, text) == null, "must be refused: " + text);
            Assert(ChatBridge.Read(own, host, "chat 1\n" + new string('a', ChatBridge.MaxLength)) == null, "too long");

            Assert(ChatBridge.Head(3, 200, "text/event-stream") == "head 3\n200 text/event-stream", "head");
            Assert(ChatBridge.Data(3, Encoding.UTF8.GetBytes("한")) == "data 3\n7ZWc", "data");
            Assert(ChatBridge.Fail(3, "a\nb") == "fail 3\na\nb" && ChatBridge.End(3) == "end 3\n" && ChatBridge.Refresh() == "refresh 0\n", "fail, end, refresh");
        }

        static byte[] Load(string name) { return Encoding.UTF8.GetBytes(name); }

        static void TestAssets()
        {
            var a = new ChatAssets(Load);
            var cases = new Dictionary<string, string>
            {
                { "/", "strata/web/index.html" }, { "/web/app.js", "strata/web/app.js" }, { "/web/locales/ko.json", "strata/web/locales/ko.json" },
                { "/fonts/outfit-latin-wght.woff2", "strata/web/fonts/outfit-latin-wght.woff2" }
            };
            foreach (var c in cases)
            {
                var r = a.Get(c.Key);
                Assert(r.Status == 200 && Encoding.UTF8.GetString(r.Body) == c.Value, c.Key + " gave " + r.Status);
                Assert(r.Headers.Contains("Content-Security-Policy: frame-src 'none'; connect-src 'self'"), c.Key + " must carry the policy");
                Assert(r.Headers.Contains("X-Content-Type-Options: nosniff"), c.Key + " nosniff");
            }
            Assert(a.Get("/web/app.js").ContentType.StartsWith("text/javascript") && a.Get("/").ContentType.StartsWith("text/html"), "types");
            foreach (string path in new[] { null, "", "/LICENSE", "/LOCK.json", "/web", "/webview2/WebView2Loader.dll", "/chat/adapter.js", "/mcp", "/config", "/settings",
                "/api/expert-heat", "/web/../LICENSE", "/web/..%2f..%2fLICENSE", "/web/%61pp.js", "/web/a\\b", "/fonts/../app.js", "//web/app.js", "/v1/chat/completions" })
                Assert(a.Get(path).Status == 404, path + " must be 404");
            Assert(new ChatAssets(delegate { return null; }).Get("/web/app.js").Status == 404, "a file that is not embedded");
        }

        static void TestHealth()
        {
            string json = Encoding.UTF8.GetString(ChatAssets.Health(new ChatServerState(ServerKind.Cli, "a\"\\\n</한é", "hy4", false, false)).Body);
            var d = (Dictionary<string, object>)new System.Web.Script.Serialization.JavaScriptSerializer().DeserializeObject(json);
            Assert((string)d["model"] == "a\"\\\n</한é" && (string)d["family"] == "hy4" && false.Equals(d["images"]) && false.Equals(d["image_generation"]), json);
            json = Encoding.UTF8.GetString(ChatAssets.Health(ChatServerState.Unknown(ServerKind.App)).Body);
            Assert(json.Contains("\"family\":null") && json.Contains("\"images\":true"), "unknown server: pictures allowed: " + json);
        }

        static void TestText()
        {
            foreach (ChatFailure f in Enum.GetValues(typeof(ChatFailure)))
            {
                if (f == ChatFailure.None) continue;
                string text = ChatText.For(new ChatProblem(f, ServerKind.Cli, 418, "server words", 20 * 1048576, 12 * 1048576));
                Assert(text.Length > 10, f + " has no sentence");
                var action = ChatText.ActionFor(f);
                Assert((action == ChatAction.None) == (ChatText.Band(f).Length == 0), f + ": a band and its action go together");
                Assert(ChatText.LockBand(f).Length > 0 && ChatText.Label(ChatText.LockAction(f)).Length > 0, f + ": a reason while it can only be read");
                if (action != ChatAction.None) Assert(ChatText.Label(action).Length > 0, f + ": action without a name");
            }
            Assert(ChatText.For(new ChatProblem(ChatFailure.ServerError, ServerKind.Cli, 500, "why")).Contains("500: why"), "server's words");
            Assert(ChatText.For(new ChatProblem(ChatFailure.TooLarge, ServerKind.App, 0, "", 13 * 1048576, 12 * 1048576)).Contains("13.0MB, 한도 12.0MB"), "sizes");
            Assert(ChatText.For(new ChatProblem(ChatFailure.NotFound, ServerKind.Legacy, 404)) != ChatText.For(new ChatProblem(ChatFailure.NotFound, ServerKind.Cli, 404)), "an old server gets its own hint");
        }

        static string Reason(ChatRuntime r)
        {
            try { r.Create(); return "created"; }
            catch (ChatUnavailableException e) { return e.Reason; }
        }

        static string TempDir()
        {
            string dir = Path.Combine(Path.GetTempPath(), "StrataTray.chattest." + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        static void TestRuntimeMissing()
        {
            string dir = TempDir();
            try
            {
                Assert(Reason(new ChatRuntime(dir, delegate { return null; })) == "runtime", "nothing embedded must become a reason");
                string file = Path.Combine(dir, "file");
                File.WriteAllText(file, "");
                Assert(Reason(new ChatRuntime(file, Load)) == "loader", "a place that cannot be written must become a reason");
                foreach (string reason in new[] { "runtime", "platform", "loader", "IOException" })
                    Assert(ChatText.SurfaceUnavailable(reason).Length > 10, reason + " has no sentence");
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        static void TestLoader()
        {
            string dir = TempDir();
            try
            {
                var r = new ChatRuntime(dir, Load);
                string path = Path.Combine(r.ExtractLoader(), "WebView2Loader.dll");
                byte[] want = Load("webview2/WebView2Loader.dll");
                Assert(Convert.ToBase64String(File.ReadAllBytes(path)) == Convert.ToBase64String(want), "extracted");
                File.WriteAllText(path, "tampered");
                r.ExtractLoader();
                Assert(Convert.ToBase64String(File.ReadAllBytes(path)) == Convert.ToBase64String(want), "a changed loader must be replaced");
                Assert(Directory.GetFiles(Path.GetDirectoryName(path)).Length == 1, "no leftovers");
                File.WriteAllText(path, "tampered");
                using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    string reason = "used";
                    try { r.ExtractLoader(); } catch (ChatUnavailableException e) { reason = e.Reason; }
                    Assert(reason == "loader", "a changed loader that cannot be replaced must not be used");
                }
                Assert(Directory.GetFiles(Path.GetDirectoryName(path)).Length == 1, "no leftovers after a failure");
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        static void TestClosePolicy()
        {
            Assert(MiniTabs.ShouldHide(false, false, false), "another window: hide");
            Assert(!MiniTabs.ShouldHide(false, false, true), "its own dialog: stay");
            Assert(!MiniTabs.ShouldHide(false, true, false), "its own menu: stay");
            foreach (bool menu in new[] { false, true })
                foreach (bool dialog in new[] { false, true })
                    Assert(!MiniTabs.ShouldHide(true, menu, dialog), "pinned: stay");
        }

        static void WithScale(float scale, Action<UiScale> test)
        {
            test(Ui.At((int)Math.Round(96 * scale)));
        }

        static void TestSizes()
        {
            foreach (float scale in new[] { 1f, 1.25f, 1.5f, 2f })
                WithScale(scale, delegate(UiScale ui)
                {
                    var wa = new Rectangle(0, 0, 3840, 2080);
                    Assert(MiniTabs.Dashboard(2, false, ui).Height == MiniTabs.HeaderHeight(ui) + ui.S(92) + ui.S(8) + MiniTabs.RowHeight(ui), "two cards at " + scale);
                    Assert(MiniTabs.Dashboard(4, true, ui).Height - MiniTabs.Dashboard(4, false, ui).Height == MiniTabs.BannerHeight(ui), "banner at " + scale);
                    var client = MiniTabs.Chat(480, 720, wa, ui);
                    Assert(client == new Size(ui.S(480), ui.S(720)), "chat at " + scale);
                    Assert(MiniTabs.Chat(0, -5, wa, ui) == MiniTabs.ChatMinimum(ui) && MiniTabs.Chat(int.MaxValue, int.MaxValue, wa, ui) == wa.Size, "nonsense sizes at " + scale);
                    var dash = MiniTabs.Dashboard(4, false, ui);
                    Assert(client.Width - MiniTabs.Row(client, ui).Left == dash.Width - MiniTabs.Row(dash, ui).Left, "the tabs keep their distance from the right edge at " + scale);
                    int w = client.Width, h = client.Height;
                    Assert(MiniTabs.ResizeHit(client, new Point(w / 2, h / 2), ui) == 0 && MiniTabs.ResizeHit(client, new Point(0, h / 2), ui) == 10
                        && MiniTabs.ResizeHit(client, new Point(w - 1, h / 2), ui) == 11 && MiniTabs.ResizeHit(client, new Point(w / 2, 0), ui) == 12
                        && MiniTabs.ResizeHit(client, new Point(0, 0), ui) == 13 && MiniTabs.ResizeHit(client, new Point(w - 1, 0), ui) == 14
                        && MiniTabs.ResizeHit(client, new Point(w / 2, h - 1), ui) == 15 && MiniTabs.ResizeHit(client, new Point(0, h - 1), ui) == 16
                        && MiniTabs.ResizeHit(client, new Point(w - 1, h - 1), ui) == 17, "resize edges at " + scale);
                    var row = MiniTabs.Row(client, ui);
                    Assert(row.Bottom < client.Height && row.Right < client.Width, "row inside the border at " + scale);
                    Assert(MiniTabs.Hit(row, new Point(row.Left + 2, row.Top + 2)) == 0 && MiniTabs.Hit(row, new Point(row.Right - 2, row.Top + 2)) == 1
                        && MiniTabs.Hit(row, new Point(row.Left + 2, row.Top - 1)) == -1, "hits at " + scale);
                });
            Assert(MiniTabs.Chat(480, 720, new Rectangle(0, 0, 300, 400), Ui.At(96)) == new Size(300, 400), "a working area smaller than the chat");
        }

        static void TestPlace()
        {
            WithScale(1f, delegate(UiScale ui)
            {
                var wa = new Rectangle(0, 0, 1920, 1040);
                var dash = MiniTabs.Dashboard(4, false, ui);
                var chat = MiniTabs.Chat(480, 720, wa, ui);

                // bottom right, the usual place: the tabs do not move
                var anchor = new Point(1908, 1028);
                var a = MiniTabs.Place(anchor, dash, wa);
                var b = MiniTabs.Place(anchor, chat, wa);
                Assert(a.Bottom == 1028 && b.Bottom == 1028 && a.Right == 1908 && b.Right == 1908, "the bottom right corner must stay");
                Assert(MiniTabs.Place(anchor, MiniTabs.Dashboard(4, true, ui), wa).Bottom == 1028, "a banner must grow upwards");

                // near the top: staying on the screen wins, and coming back returns to the same place
                anchor = new Point(440, 320);
                b = MiniTabs.Place(anchor, chat, wa);
                Assert(b.Location == Point.Empty && b.Size == chat, "must be pushed right and down: " + b);
                a = MiniTabs.Place(anchor, dash, wa);
                Assert(a.Bottom == 320 && a.Right == 440, "back to where it was");

                // off every edge, and on a second screen left of the first
                var left = new Rectangle(-1920, 0, 1920, 1040);
                foreach (var area in new[] { wa, left })
                    foreach (var p in new[] { new Point(-9000, -9000), new Point(9000, 9000), new Point(area.Right - 10, area.Bottom + 5) })
                        foreach (var size in new[] { dash, chat })
                            Assert(area.Contains(MiniTabs.Place(p, size, area)), "must stay inside " + area + " from " + p);

                // what is saved does not depend on the look, the banner, or how often it goes back and forth
                anchor = new Point(700, 800);
                for (int i = 0; i < 5; i++)
                    foreach (int cards in new[] { 2, 4 })
                        Assert(MiniTabs.FromSaved(MiniTabs.ToSaved(anchor, cards, ui), cards, ui) == anchor, "the saved place must come back unchanged");
                Assert(MiniTabs.ToSaved(anchor, 4, ui) == MiniTabs.Place(anchor, dash, wa).Location, "what is saved is the dashboard's corner");
            });
        }

        static void TestLicenses()
        {
            string all = LicenseDialog.AllText(Load);
            foreach (string part in new[] { "strata/LICENSE", "strata/web/fonts/OFL.txt", "strata/web/vendor/katex/LICENSE", "webview2/LICENSE.txt", "webview2/NOTICE.txt" })
                Assert(all.Contains(part), part + " must be shown");
        }
    }
}
