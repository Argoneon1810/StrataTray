using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using CloseReason = System.Windows.Forms.ToolStripDropDownCloseReason;
using StrataTray.App;
using StrataTray.Domain;
using StrataTray.Infra;
using StrataTray.UI;

namespace StrataTray.Tests
{
    static class MultiInstanceCoordinatorTests
    {
        public static void RunAll(Action<string, Action> run)
        {
            run("SettingsV2_Migration_CaseA_CaseB_JavaScriptSerializerDefaultCtorTrap", TestV1MigrationCases);
            run("SettingsV2_IncompleteEmptyUrl_SurvivesV2Reload_And_DanglingPinNormalized", TestIncompleteMigratedAndDanglingPin);
            run("InstanceManager_InitialScanBoundary_ZeroTargets_And_StaleDropping", TestInstanceManagerLifecycleAndStaleDrops);
            run("InstanceManager_PinnedInvariant_Mismatch_CacheInvalidation_And_HistoryPreservation", TestInstanceManagerPinnedAndSettingsApply);
            run("SettingsCoordinator_DuplicateLoopbackRejection_And_PinnedInvalidationFallback", TestCoordinatorMultiInstanceRules);
            run("InstanceFormatter_DedupLocation_And_TwoLineViewFields", TestInstanceFormatterDedupAndTwoLineFields);
            run("InstanceFormatter_TooltipNamesTheSelectedServer", TestTooltip);
            run("DarkMenuFactory_DeckWidthLock_And_ThemePaletteSwitch", TestDeckMenuGeometryAndThemeSwitch);
            run("MiniForm_PostPopupFocusPolicy_AllCloseReasons", TestMiniFormPostPopupFocusPolicy);
        }

        static void Assert(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }

        static string MakeTempDir()
        {
            string dir = Path.Combine(Path.GetTempPath(), "StrataTray.coordtest." + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        static void CleanupDir(string dir)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        }

        static void TestV1MigrationCases()
        {
            string dir = MakeTempDir();
            try
            {
                // Case A: v1 JSON with localhost:8080 (no SchemaVersion key, no key/pin) -> Auto, 0 custom entries.
                string pA = Path.Combine(dir, "v1-a.json");
                File.WriteAllText(pA, "{\"BaseUrl\":\"http://localhost:8080\",\"MiniCount\":2}", Encoding.UTF8);
                var sA = Settings.LoadStrict(pA);
                Assert(sA.SchemaVersion == 2 && sA.GetSelectionMode() == SelectionMode.Auto && sA.SelectedInstanceId == "",
                    "v1 built-in localhost:8080 without key/pin must promote to Auto");
                Assert(sA.CustomInstances.Count == 0 && !sA.HasIncompleteMigratedEntry, "Case A must not create duplicate custom entry");
                Assert(sA.BaseUrl == "", "v1 promotion must clear legacy top-level BaseUrl");

                // Case B: v1 JSON with custom remote URL + TLS pin (no SchemaVersion key!) -> custom:migrated + Pinned.
                string pB = Path.Combine(dir, "v1-b.json");
                File.WriteAllText(pB, "{\"BaseUrl\":\"https://workstation:8443\",\"PinnedAuthority\":\"workstation:8443\",\"PinnedSha256\":\"11:22\"}", Encoding.UTF8);
                var sB = Settings.LoadStrict(pB);
                Assert(sB.SchemaVersion == 2 && sB.GetSelectionMode() == SelectionMode.Pinned && sB.SelectedInstanceId == "custom:migrated",
                    "v1 custom URL must promote to custom:migrated Pinned (verifies JavaScriptSerializer SchemaVersion=0 ctor)");
                Assert(sB.CustomInstances.Count == 1 && sB.CustomInstances[0].BaseUrl == "https://workstation:8443"
                    && sB.CustomInstances[0].PinnedSha256 == "11:22",
                    "migrated entry must preserve URL and TLS pin");

                // Save v2 -> top-level legacy fields stay empty and SchemaVersion == 2.
                sB.Save(pB);
                string rawSaved = File.ReadAllText(pB, Encoding.UTF8);
                Assert(rawSaved.Contains("\"SchemaVersion\":2"), "saved JSON must have SchemaVersion 2");
                var reloaded = Settings.LoadStrict(pB);
                Assert(reloaded.BaseUrl == "" && reloaded.ApiKeyProtected == "" && reloaded.PinnedSha256 == "",
                    "v2 save must leave top-level legacy fields empty");
            }
            finally { CleanupDir(dir); }
        }

        static void TestIncompleteMigratedAndDanglingPin()
        {
            string dir = MakeTempDir();
            try
            {
                // Empty/invalid v1 URL + leftover pin -> custom:migrated with BaseUrl="", Auto, HasIncompleteMigratedEntry=true.
                string p1 = Path.Combine(dir, "v1-empty-url.json");
                File.WriteAllText(p1, "{\"BaseUrl\":\"not a valid :// url\",\"PinnedSha256\":\"AA:BB\"}", Encoding.UTF8);
                var s1 = Settings.LoadStrict(p1);
                Assert(s1.CustomInstances.Count == 1 && s1.CustomInstances[0].BaseUrl == "", "malformed v1 BaseUrl must be discarded to empty");
                Assert(s1.CustomInstances[0].Name == "(이전된 키 — 주소 입력 필요)", "placeholder name mismatch");
                Assert(s1.GetSelectionMode() == SelectionMode.Auto && s1.HasIncompleteMigratedEntry, "empty URL entry must set Auto + HasIncompleteMigratedEntry");

                // Simulate user clicking Cancel in SettingsForm, then layout save writes v2 file to disk -> next v2 reload must STILL flag HasIncompleteMigratedEntry!
                s1.Pinned = true;
                s1.Save(p1);
                var v2Reload = Settings.LoadStrict(p1);
                Assert(v2Reload.SchemaVersion == 2 && v2Reload.HasIncompleteMigratedEntry,
                    "v2 reload with empty-URL custom entry must still flag HasIncompleteMigratedEntry");

                // Dangling Pin on v2 load -> normalized to Auto.
                string p2 = Path.Combine(dir, "v2-dangling.json");
                File.WriteAllText(p2, "{\"SchemaVersion\":2,\"SelectionMode\":\"Pinned\",\"SelectedInstanceId\":\"custom:ghost\",\"DisabledBuiltInIds\":[],\"CustomInstances\":[]}", Encoding.UTF8);
                var s2 = Settings.LoadStrict(p2);
                Assert(s2.GetSelectionMode() == SelectionMode.Auto && s2.SelectedInstanceId == "",
                    "Dangling Pin must normalize to Auto on load");
            }
            finally { CleanupDir(dir); }
        }

        class DummySource : ISnapshotSource
        {
            public readonly string Id;
            public DummySource(string id) { Id = id; }
            public PollResult Fetch(int timeoutMs, CancellationToken ct)
            {
                ct.WaitHandle.WaitOne(5000);
                throw new OperationCanceledException(ct);
            }
            public void Dispose() { }
        }

        class DummyProbe : IInstanceProbe
        {
            public InstanceProbeResult Probe(InstanceDescriptor descriptor, int timeoutMs, CancellationToken ct)
            {
                ct.WaitHandle.WaitOne(5000);
                throw new OperationCanceledException(ct);
            }
        }

        static void TestInstanceManagerLifecycleAndStaleDrops()
        {
            Action<Action> syncDispatch = delegate(Action a) { a(); };

            // 1. Zero active targets (all 3 built-ins disabled, 0 custom) -> immediately exits IsInitialScanPending.
            var emptySettings = Settings.CreateDefault();
            emptySettings.DisabledBuiltInIds.Add(BuiltInInstances.AppId);
            emptySettings.DisabledBuiltInIds.Add(BuiltInInstances.LaunchId);
            emptySettings.DisabledBuiltInIds.Add(BuiltInInstances.ServeId);

            using (var poller = Poller.CreateDetailed(syncDispatch, null))
            using (var disc = new InstanceDiscoveryPoller(new DummyProbe(), syncDispatch, null, null, 60000))
            {
                int created = 0;
                var mgr = new InstanceManager(emptySettings, poller, disc, delegate(InstanceDescriptor d) { created++; return new DummySource(d.Id); });
                mgr.Start();
                Assert(!mgr.CurrentView.IsInitialScanPending, "zero active targets must exit IsInitialScanPending immediately");
                Assert(created == 0 && mgr.CurrentView.SelectedInstanceId == "", "zero active targets must not configure a detailed source");
            }

            // 2. Initial Auto scan waits for OnScanRoundCompleted, then selects highest tier and drops stale generations.
            var def = Settings.CreateDefault();
            var configuredIds = new List<string>();
            using (var poller = Poller.CreateDetailed(syncDispatch, null))
            using (var disc = new InstanceDiscoveryPoller(new DummyProbe(), syncDispatch, null, null, 60000))
            {
                var mgr = new InstanceManager(def, poller, disc, delegate(InstanceDescriptor d)
                {
                    configuredIds.Add(d.Id);
                    return new DummySource(d.Id);
                });
                mgr.Start();
                Assert(mgr.CurrentView.IsInitialScanPending, "initial Auto start must be pending before round completion");
                Assert(configuredIds.Count == 0, "Poller must wait until first discovery round completes");

                // Discovery gen is 1 (first UpdateTargets call inside Start()).
                mgr.OnDiscoveryProbe(1, BuiltInInstances.AppId, new InstanceProbeResult(new Snapshot { State = "unloaded" }, ServerKind.App, false));
                Assert(mgr.CurrentView.IsInitialScanPending && configuredIds.Count == 0, "must not exit pending on first individual probe");

                mgr.OnDiscoveryProbe(1, BuiltInInstances.LaunchId, new InstanceProbeResult(new Snapshot { State = "generating", Model = "qwen" }, ServerKind.Cli, false));
                mgr.OnScanRoundCompleted(999); // Wrong generation -> ignored!
                Assert(mgr.CurrentView.IsInitialScanPending, "stale OnScanRoundCompleted generation must be dropped");

                mgr.OnScanRoundCompleted(1); // Matching generation -> completes initial scan!
                Assert(!mgr.CurrentView.IsInitialScanPending, "matching OnScanRoundCompleted must end pending");
                Assert(mgr.CurrentView.SelectedInstanceId == BuiltInInstances.LaunchId, "must pick Loaded+Busy Launch over Unloaded App");
                Assert(configuredIds.Count == 1 && configuredIds[0] == BuiltInInstances.LaunchId, "must configure Poller once for Launch");

                // Stale Poller generation (999) must be dropped.
                mgr.OnDetailedPoll(999, new Snapshot { State = "idle", Model = "wrong-stale" }, ServerKind.Cli);
                Assert(mgr.CurrentSnapshot.Model == "qwen", "stale Poller generation must be dropped");

                // Delayed discovery probe for currently selected Launch (even with matching gen 2) must be dropped!
                mgr.OnDiscoveryProbe(2, BuiltInInstances.LaunchId, new InstanceProbeResult(new Snapshot { State = "unloaded", Model = "delayed-overwrite" }, ServerKind.Cli, false));
                Assert(mgr.CurrentSnapshot.Model == "qwen" && mgr.CurrentSnapshot.State == "generating",
                    "delayed discovery result for selected target must be dropped");
            }
        }

        static void TestInstanceManagerPinnedAndSettingsApply()
        {
            Action<Action> syncDispatch = delegate(Action a) { a(); };
            var settings = Settings.CreateDefault();
            settings.CustomInstances.Add(new CustomInstanceEntry { Id = "custom:r1", Name = "Workstation", BaseUrl = "https://workstation:8443" });
            settings.SelectionMode = "Pinned";
            settings.SelectedInstanceId = BuiltInInstances.AppId;

            int configureCalls = 0;
            using (var poller = Poller.CreateDetailed(syncDispatch, null))
            using (var disc = new InstanceDiscoveryPoller(new DummyProbe(), syncDispatch, null, null, 60000))
            {
                var mgr = new InstanceManager(settings, poller, disc, delegate(InstanceDescriptor d)
                {
                    configureCalls++;
                    return new DummySource(d.Id);
                });
                mgr.Start();
                Assert(configureCalls == 1 && mgr.CurrentView.SelectedInstanceId == BuiltInInstances.AppId, "Pinned start must configure immediately");

                // App is unloaded (Poller gen 1), Workstation is generating (Discovery gen 1).
                mgr.OnDetailedPoll(1, new Snapshot { State = "unloaded" }, ServerKind.App);
                mgr.OnDiscoveryProbe(1, "custom:r1", new InstanceProbeResult(new Snapshot { State = "generating", Model = "qwen" }, ServerKind.Cli, false));

                Assert(mgr.CurrentView.SelectedInstanceId == BuiltInInstances.AppId, "Pinned must not switch to busy Workstation");
                Assert(mgr.CurrentView.MismatchNotice.Contains("Workstation") && mgr.CurrentView.MismatchNotice.Contains("생성 중"),
                    "MismatchNotice must report busy Workstation: " + mgr.CurrentView.MismatchNotice);
                Assert(mgr.CurrentView.TooltipText.Length <= 63 && mgr.CurrentView.TooltipText.Contains("\n다른 서버 활성"),
                    "Tooltip must name the mismatch within 63 chars: " + mgr.CurrentView.TooltipText);

                // Re-apply settings where App target is UNCHANGED but Workstation URL changed:
                // Poller must NOT be reconfigured (preserves CLI 32-sample history), and Workstation cache must be invalidated!
                var updated = settings.Clone();
                updated.CustomInstances[0].BaseUrl = "https://workstation-new:8443";
                mgr.ApplySettings(updated);
                Assert(configureCalls == 1, "unchanged active ConnectionTarget must NOT reconfigure Poller");
                Assert(mgr.CurrentView.MismatchNotice == "", "changed custom URL must invalidate old cached generating state");
            }
        }

        static void TestCoordinatorMultiInstanceRules()
        {
            string dir = MakeTempDir();
            try
            {
                string path = Path.Combine(dir, "settings.json");
                var current = Settings.CreateDefault();
                current.SelectionMode = "Pinned";
                current.SelectedInstanceId = BuiltInInstances.LaunchId;
                var coord = new SettingsCoordinator(null);

                // 1. Loopback-equivalent duplicates (localhost:8080 vs [::1]:8080) must be rejected.
                var dupDraft = coord.CreateDraft(current);
                dupDraft.CustomInstances.Add(new CustomInstanceDraft { Name = "A", BaseUrl = "http://localhost:8080" });
                dupDraft.CustomInstances.Add(new CustomInstanceDraft { Name = "B", BaseUrl = "http://[::1]:8080" });
                var dupRes = coord.SaveSettings(current, dupDraft, path);
                Assert(!dupRes.UiResult.Succeeded, "loopback-equivalent duplicate URLs must be rejected");

                // 2. Adding a custom entry with localhost:8080 overrides builtin:launch -> Pinned builtin:launch falls back to Auto.
                var overrideDraft = coord.CreateDraft(current);
                overrideDraft.CustomInstances.Add(new CustomInstanceDraft { Name = "Auth Launch", BaseUrl = "http://localhost:8080" });
                var overrideRes = coord.SaveSettings(current, overrideDraft, path);
                Assert(overrideRes.UiResult.Succeeded, "override save must succeed");
                Assert(overrideRes.Committed.GetSelectionMode() == SelectionMode.Auto && overrideRes.Committed.SelectedInstanceId == "",
                    "overriding Pinned built-in must fall back cleanly to Auto");

                // 3. CreateDraft reflects OverriddenBuiltInIds on BuiltInDiagnostics.
                var nextDraft = coord.CreateDraft(overrideRes.Committed);
                BuiltInDiagnosticItem launchDiag = null;
                for (int i = 0; i < nextDraft.BuiltInDiagnostics.Count; i++)
                    if (nextDraft.BuiltInDiagnostics[i].Id == BuiltInInstances.LaunchId) launchDiag = nextDraft.BuiltInDiagnostics[i];
                Assert(launchDiag != null && launchDiag.OverriddenByCustom && launchDiag.StatusText == "사용자 항목으로 대체됨",
                    "built-in diagnostic must show override state");
            }
            finally { CleanupDir(dir); }
        }

        static string Tip(string name, Snapshot snap, string other, SelectionMode mode = SelectionMode.Pinned)
        {
            var list = new List<InstanceStateSummary>
            {
                InstanceStateClassifier.Classify(new InstanceDescriptor("a", InstanceOrigin.Custom, name, new ConnectionTarget("http://192.0.2.1:1", "")), ServerKind.Cli, snap)
            };
            if (other != null)
                list.Add(InstanceStateClassifier.Classify(new InstanceDescriptor("b", InstanceOrigin.Custom, other, new ConnectionTarget("http://192.0.2.2:1", "")),
                    ServerKind.Cli, new Snapshot { State = "idle", Model = "m" }));
            string tip = InstanceFormatter.FormatTooltip(InstanceSelector.Resolve(mode, "a", "a", list), snap);
            Assert(tip.Length <= 63 && tip.Length == tip.TrimEnd().Length, "63 characters at most: " + tip);
            return tip;
        }

        static void TestTooltip()
        {
            var idle = new Snapshot { State = "idle", Model = "m" };
            var writing = new Snapshot { State = "generating", Model = "m", DecodeNow = 42.13 };
            Assert(Tip("집 서버", idle, null) == "집 서버\nIdle", "who, then what");
            Assert(Tip("집 서버", writing, null) == "집 서버\nGenerating · 42.1 t/s", "speed");
            Assert(Tip("집 서버", idle, "Strata 앱") == "집 서버\nIdle\n다른 서버 활성: Strata 앱", "who else");
            Assert(Tip("집 서버", idle, "Strata 앱", SelectionMode.Auto) == "집 서버\nIdle", "following by itself: nothing to point at");
            Assert(Tip("집 서버", Snapshot.Fail(Problem.Unreachable, "Server not reachable"), null) == "집 서버\nServer not reachable", "off");
            Assert(InstanceFormatter.FormatTooltip(null, null) == "Strata\n실행 중인 서버 없음", "none");
            Assert(InstanceFormatter.FormatTooltip(new InstanceRoster(SelectionMode.Auto, "", null, null, null, null, true), idle) == "Strata\n서버 탐색 중…", "searching");

            // what it does stays whole, whatever the names are
            string longName = new string('가', 100);
            foreach (string own in new[] { "가", "192.0.2.10:44445", longName })
                foreach (string other in new[] { null, "나", "Strata 앱", longName })
                    foreach (var snap in new[] { idle, writing, Snapshot.Fail(Problem.Untrusted, "Untrusted certificate (see Settings)"), Snapshot.Fail(Problem.Unreachable, "Server not reachable") })
                    {
                        string[] lines = Tip(own, snap, other).Split('\n');
                        string want = snap == writing ? "Generating · 42.1 t/s" : snap.Headline;
                        Assert(lines[1] == want, "status must stay whole: " + string.Join("|", lines));
                        Assert(lines[0].Length >= Math.Min(own.Length, 4), "some of the name must stay: " + string.Join("|", lines));
                        Assert((lines.Length == 3) == (other != null), "the hint at another server must stay: " + string.Join("|", lines));
                    }
            Tip("집 서버", Snapshot.Fail(Problem.Unreachable, new string('x', 300)), "나");
            Tip("a" + string.Concat(System.Linq.Enumerable.Repeat("😀", 50)), idle, "나");
        }

        static void TestInstanceFormatterDedupAndTwoLineFields()
        {
            var sameNameDesc = new InstanceDescriptor(
                "custom:migrated", InstanceOrigin.Custom, "192.0.2.10:44445",
                new ConnectionTarget("https://192.0.2.10:44445", ""));
            var sameNameSummary = InstanceStateClassifier.Classify(
                sameNameDesc,
                ServerKind.Cli,
                new Snapshot { State = "idle", Model = "qwen3.8-flash-next-iq3_xxs" });

            string single = InstanceFormatter.FormatMenuItem(sameNameSummary);
            Assert(single == "192.0.2.10:44445 — qwen3.8-flash-next-iq3_xxs · 대기",
                "duplicate host:port parenthetical must be omitted: " + single);
            Assert(InstanceFormatter.FormatSubtitle(sameNameSummary) == "qwen3.8-flash-next-iq3_xxs",
                "two-line subtitle must omit duplicate location");
            Assert(InstanceFormatter.FormatStatusBadge(sameNameSummary) == "대기", "ready badge mismatch");
            Assert(InstanceFormatter.FormatStateKey(sameNameSummary) == "idle", "idle state key mismatch");

            var aliasSummary = InstanceStateClassifier.Classify(
                BuiltInInstances.App,
                ServerKind.App,
                new Snapshot { State = "generating", Model = "gemma-3-12b" });

            string aliasSingle = InstanceFormatter.FormatMenuItem(aliasSummary);
            Assert(aliasSingle == "Strata 앱 (로컬:47831) — gemma-3-12b · 생성 중",
                "distinct alias must keep host:port: " + aliasSingle);
            Assert(InstanceFormatter.FormatSubtitle(aliasSummary) == "로컬:47831 · gemma-3-12b",
                "distinct alias subtitle must combine location and model");
            Assert(InstanceFormatter.FormatStatusBadge(aliasSummary) == "생성 중", "busy badge mismatch");
            Assert(InstanceFormatter.FormatStateKey(aliasSummary) == "generating", "generating state key mismatch");

            var offlineSummary = InstanceStateClassifier.Classify(
                sameNameDesc, ServerKind.Unknown, Snapshot.Fail(Problem.Unreachable, "offline"));
            Assert(InstanceFormatter.FormatSubtitle(offlineSummary) == "연결되지 않음", "offline subtitle mismatch");
            Assert(InstanceFormatter.FormatStatusBadge(offlineSummary) == "오프라인", "offline badge mismatch");
            Assert(InstanceFormatter.FormatStateKey(offlineSummary) == "error", "offline state key mismatch");
        }

        static void TestDeckMenuGeometryAndThemeSwitch()
        {
            Palette.SetThemeForTest(true, true);
            Assert(Palette.IsDark && Palette.Bg == ThemePalette.Dark.Bg && CardDefs.Find("speed").Tone == ThemePalette.Dark.Accent,
                "dark palette must be active");

            var ui = Ui.At(96);
            using (var popup = DarkMenuFactory.CreateDeckMenu(ui))
            {
                int menuW = 324;
                int itemW = menuW - 2;
                popup.Items.Add(DarkMenuFactory.CreateFixedSingleItem("자동 추적", itemW, false, null, ui));
                popup.Items.Add(DarkMenuFactory.CreateFixedSeparator(itemW, ui));
                popup.Items.Add(DarkMenuFactory.CreateTwoLineItem(new InstanceMenuItemView
                {
                    Id = "custom:migrated",
                    Title = "192.0.2.10:44445",
                    Subtitle = "qwen3.8-flash-next-iq3_xxs",
                    StatusBadge = "대기",
                    StateKey = "idle",
                    IsSelected = true,
                    IsAlive = true
                }, itemW, null, ui));
                DarkMenuFactory.FinalizeDeckMenu(popup, menuW, ui);
                popup.PerformLayout();

                Assert(!popup.AutoSize && popup.Width == menuW,
                    "deck popup width must remain locked at " + menuW + " (was " + popup.Width + ")");
                Assert(popup.Items[2].Width == itemW && popup.Height >= 80,
                    "two-line menu item width must not shrink below " + itemW + " (was " + popup.Items[2].Width + ")");
            }

            Palette.SetThemeForTest(false, false);
            Assert(!Palette.IsDark && Palette.Bg == ThemePalette.Light.Bg && CardDefs.Find("speed").Tone == ThemePalette.Light.Accent,
                "light palette must dynamically update CardDefs tone");
            Palette.RefreshFromSystem();
        }

        static void TestMiniFormPostPopupFocusPolicy()
        {
            // 1. Clicking another app/window while dropdown is open -> Hide unpinned MiniForm immediately.
            Assert(MiniPopupHost.DecidePostPopupAction(false, true, CloseReason.AppFocusChange, false, true, false, false)
                == PostPopupAction.Hide, "AppFocusChange must hide unpinned MiniForm");

            // 2. External process foreground even if CloseReason was CloseCalled/AppClicked -> Hide without stealing focus.
            Assert(MiniPopupHost.DecidePostPopupAction(false, true, CloseReason.AppClicked, false, true, false, true)
                == PostPopupAction.Hide, "external foreground process must hide MiniForm and never steal focus");

            // 3. Another StrataTray form (SettingsForm) became active -> Hide unpinned MiniForm.
            Assert(MiniPopupHost.DecidePostPopupAction(false, true, CloseReason.AppClicked, false, false, true, false)
                == PostPopupAction.Hide, "active SettingsForm must hide unpinned MiniForm");

            // 4. ItemClicked / Esc when MiniForm lost focus to popup -> Reactivate MiniForm so future outside clicks fire OnDeactivate.
            Assert(MiniPopupHost.DecidePostPopupAction(false, true, CloseReason.ItemClicked, false, false, false, true)
                == PostPopupAction.Reactivate, "ItemClicked must reactivate MiniForm when focus not yet restored");
            Assert(MiniPopupHost.DecidePostPopupAction(false, true, CloseReason.Keyboard, false, false, false, false)
                == PostPopupAction.Reactivate, "Keyboard Esc must reactivate MiniForm when focus stays in process");

            // 5. AppClicked inside MiniForm body -> Reactivate; AppClicked outside MiniForm -> Hide.
            Assert(MiniPopupHost.DecidePostPopupAction(false, true, CloseReason.AppClicked, false, false, false, true)
                == PostPopupAction.Reactivate, "clicking inside MiniForm to dismiss dropdown must keep and reactivate it");
            Assert(MiniPopupHost.DecidePostPopupAction(false, true, CloseReason.AppClicked, false, false, false, false)
                == PostPopupAction.Hide, "clicking outside MiniForm must hide it");

            // 6. Pinned MiniForm or already-hidden MiniForm -> KeepOpen (no-op).
            Assert(MiniPopupHost.DecidePostPopupAction(true, true, CloseReason.AppFocusChange, false, true, false, false)
                == PostPopupAction.KeepOpen, "pinned MiniForm must never auto-hide");
            Assert(MiniPopupHost.DecidePostPopupAction(false, false, CloseReason.ItemClicked, false, false, false, false)
                == PostPopupAction.KeepOpen, "already hidden MiniForm must not be reactivated");

            // 7. Generation guard blocks stale BeginInvoke callbacks when a newer popup opened.
            Assert(MiniPopupHost.ShouldReconcile(2, 2, false), "matching generation with no active popup must reconcile");
            Assert(!MiniPopupHost.ShouldReconcile(1, 2, false), "stale generation must be ignored");
            Assert(!MiniPopupHost.ShouldReconcile(2, 2, true), "active popup must block reconciliation");
        }
    }
}
