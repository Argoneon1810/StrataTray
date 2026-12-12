using System;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using Microsoft.Win32;
using StrataTray.Domain;
using StrataTray.Domain.Chat;
using StrataTray.Infra;
using StrataTray.UI;
using StrataTray.UI.Chat;

namespace StrataTray.App
{
    class TrayContext : ApplicationContext
    {
        readonly NotifyIcon tray;
        readonly ContextMenuStrip menu;
        readonly Control marshal;
        readonly StartupRegistry startupRegistry;
        readonly SettingsCoordinator coordinator;
        readonly ConnectionProbeService probeService;
        readonly Poller poller;
        readonly InstanceDiscoveryPoller discoveryPoller;
        readonly InstanceManager instanceManager;
        readonly MiniForm mini;
        readonly bool openSettingsOnStart;
        readonly bool showMiniOnStart;
        readonly string settingsFilePath;
        readonly ChatCoordinator chat;
        Timer chatClock;
        LicenseDialog licenses;

        Settings settings;
        Snapshot current;
        InstanceRosterView currentView;
        TrayIconSpec? icon;
        SettingsForm settingsForm;
        bool started;
        bool disposed;
        bool themeSubscribed;

        // Constructed in hidden state by AppBuilder.Build(): tray stays hidden and pollers stay stopped until Start().
        public TrayContext(
            Settings settings,
            Control marshal,
            StartupRegistry startupRegistry,
            SettingsCoordinator coordinator,
            ConnectionProbeService probeService,
            Poller poller,
            InstanceDiscoveryPoller discoveryPoller,
            InstanceManager instanceManager,
            bool openSettingsOnStart,
            bool showMiniOnStart = false,
            string settingsFilePath = null,
            ChatCoordinator chat = null)
        {
            this.chat = chat;
            this.settings = settings ?? Settings.CreateDefault();
            this.marshal = marshal;
            this.startupRegistry = startupRegistry;
            this.coordinator = coordinator;
            this.probeService = probeService;
            this.poller = poller;
            this.discoveryPoller = discoveryPoller;
            this.instanceManager = instanceManager;
            this.openSettingsOnStart = openSettingsOnStart;
            this.showMiniOnStart = showMiniOnStart;
            this.settingsFilePath = string.IsNullOrEmpty(settingsFilePath) ? Settings.DefaultFilePath : settingsFilePath;

            try
            {
                mini = new MiniForm(SettingsCoordinator.BuildViewOptions(this.settings));
                mini.OpenFullRequested += delegate { OpenFull(); };
                mini.SettingsRequested += delegate { OpenSettings(); };
                mini.LayoutChanged += OnLayoutChanged;
                mini.InstanceSelected += delegate(string idOrAuto) { SelectAndPersist(idOrAuto); };
                if (chat != null) WireChat();

                menu = new ContextMenuStrip();
                DarkMenuFactory.ApplyTrayStyle(menu);
                menu.Opening += delegate { RebuildTrayMenu(); };
                RebuildTrayMenu();

                tray = new NotifyIcon { ContextMenuStrip = menu, Visible = false, Text = "Strata" };
                tray.MouseClick += delegate(object s, MouseEventArgs e) { if (e.Button == MouseButtons.Left) ToggleMini(); };
                SetIcon(new TrayIconSpec("idle", 0, 0));

                if (this.instanceManager != null)
                {
                    this.instanceManager.StateUpdated += OnRosterUpdated;
                    currentView = this.instanceManager.CurrentView;
                    mini.ApplyRoster(currentView);
                }

                SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
                themeSubscribed = true;
            }
            catch
            {
                Dispose(true);
                throw;
            }
        }

        void WireChat()
        {
            chat.Bind(mini, Palette.IsDark ? ChatTheme.Dark : ChatTheme.Light);
            mini.ReopensAsChat = chat.ReopensAsChat;
            mini.ChatActionRequested += OnChatAction;
            mini.ChatResized += OnChatResized;
            mini.PagePressed += delegate { if (menu != null && menu.Visible) menu.Close(ToolStripDropDownCloseReason.AppClicked); };
            chatClock = new Timer { Interval = 5000 };
            chatClock.Tick += delegate { chat.Tick(); };
            mini.ChatVisibleChanged += delegate(bool shown)
            {
                chat.SetVisible(shown, mini.Visible);
                chatClock.Start();
            };
        }

        void OnChatResized(int width, int height, Point place)
        {
            var candidate = settings.Clone();
            candidate.ChatWidth = width;
            candidate.ChatHeight = height;
            if (candidate.Pinned)
            {
                candidate.MiniX = place.X;
                candidate.MiniY = place.Y;
            }
            try { candidate.Save(settingsFilePath); } catch { }
            settings = candidate;
            mini.ApplyOptions(SettingsCoordinator.BuildViewOptions(settings));
        }

        void OnChatAction(ChatAction action)
        {
            switch (action)
            {
                case ChatAction.OpenSettings: OpenSettings(); break;
                case ChatAction.OpenFull: OpenFull(); break;
                case ChatAction.Retry:
                case ChatAction.Reopen: chat.Reopen(); break;
                case ChatAction.InstallRuntime:
                    try { Process.Start(new ProcessStartInfo("https://developer.microsoft.com/microsoft-edge/webview2/") { UseShellExecute = true }); } catch { }
                    break;
            }
        }

        public void Start()
        {
            if (disposed || started) return;
            started = true;
            tray.Visible = true;
            if (poller != null) poller.Start();
            if (discoveryPoller != null) discoveryPoller.Start();
            if (instanceManager != null) instanceManager.Start();

            if (showMiniOnStart)
            {
                // Persist default v2 settings once outside the read-only loader so subsequent launches stay quiet in tray.
                try { settings.Save(settingsFilePath); } catch { }
                mini.ShowNearTray();
            }

            if (openSettingsOnStart) OpenSettings();
        }

        void OnRosterUpdated(InstanceRosterView view, Snapshot snap)
        {
            if (disposed) return;
            currentView = view;
            current = snap;

            string nextIcon;
            if (view != null && view.IsInitialScanPending) nextIcon = "unloaded";
            else if (snap != null) nextIcon = snap.IconState;
            else nextIcon = "error";

            SetIcon(TrayIconSpec.From(nextIcon, view));
            tray.Text = view != null ? view.TooltipText : "Strata";

            Snapshot displaySnap = snap;
            if (displaySnap == null)
            {
                string msg = (view != null && view.IsInitialScanPending)
                    ? "서버 탐색 중…"
                    : "실행 중인 기본 Strata 서버 없음";
                displaySnap = Snapshot.Fail(Problem.Unreachable, msg);
            }
            mini.ApplyRoster(view);
            if (chat != null) chat.OnRoster(view);
            mini.UpdateSnapshot(displaySnap, view != null ? view.SelectedBaseUrl : "");
        }

        void RebuildTrayMenu()
        {
            if (disposed || menu == null) return;
            DarkMenuFactory.ApplyTrayStyle(menu);
            menu.Items.Clear();

            var view = currentView ?? (instanceManager != null ? instanceManager.CurrentView : null);

            string autoLabel = "자동 추적";
            if (view != null && view.Mode == Domain.SelectionMode.Auto && !string.IsNullOrEmpty(view.SelectedTitle))
                autoLabel += " (" + view.SelectedTitle + ")";
            var autoItem = new ToolStripMenuItem(autoLabel, null, delegate { SelectAndPersist("auto"); });
            autoItem.Checked = view == null || view.Mode == Domain.SelectionMode.Auto;
            menu.Items.Add(autoItem);
            menu.Items.Add(new ToolStripSeparator());

            if (view != null && view.IsInitialScanPending)
            {
                var scanning = new ToolStripMenuItem("서버 탐색 중…") { Enabled = false };
                menu.Items.Add(scanning);
            }
            else if (view == null || view.Items == null || view.Items.Count == 0)
            {
                var empty = new ToolStripMenuItem("실행 중인 Strata 서버 없음") { Enabled = false };
                menu.Items.Add(empty);
                menu.Items.Add("설정에서 인스턴스 추가…", null, delegate { OpenSettings(); });
            }
            else
            {
                for (int i = 0; i < view.Items.Count; i++)
                {
                    var entry = view.Items[i];
                    string id = entry.Id;
                    var item = new ToolStripMenuItem(entry.DisplayText, null, delegate { SelectAndPersist(id); });
                    item.Checked = entry.IsSelected;
                    menu.Items.Add(item);
                }
            }

            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("미니 보기", null, delegate { ToggleMini(); });

            var fullItem = new ToolStripMenuItem("전체 모니터 열기", null, delegate { OpenFull(); });
            if (view != null && view.SelectedIsPinnedOffline)
                fullItem.Enabled = false;
            menu.Items.Add(fullItem);

            menu.Items.Add("설정…", null, delegate { OpenSettings(); });
            menu.Items.Add("라이선스…", null, delegate { OpenLicenses(); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("종료", null, delegate { ExitThread(); });
        }

        void SelectAndPersist(string idOrAuto)
        {
            if (disposed || instanceManager == null) return;
            instanceManager.SelectInstance(idOrAuto);

            var candidate = settings.Clone();
            candidate.SelectionMode = instanceManager.Mode == Domain.SelectionMode.Pinned ? "Pinned" : "Auto";
            candidate.SelectedInstanceId = instanceManager.Mode == Domain.SelectionMode.Pinned ? instanceManager.PinnedInstanceId : "";
            try { candidate.Save(settingsFilePath); } catch { }
            settings = candidate;
            if (chat != null) chat.OnInstanceChosen(idOrAuto);
        }

        void OnLayoutChanged(bool pinned, int x, int y)
        {
            var candidate = settings.Clone();
            candidate.Pinned = pinned;
            candidate.MiniX = x;
            candidate.MiniY = y;
            try { candidate.Save(settingsFilePath); } catch { }   // Non-blocking on layout save failure (prevents UI-thread crash)
            settings = candidate;
            mini.ApplyOptions(SettingsCoordinator.BuildViewOptions(settings));
        }

        void SetIcon(TrayIconSpec spec)
        {
            if (icon.HasValue && icon.Value.Equals(spec)) return;
            icon = spec;
            using (var bmp = TrayIconPainter.Draw(spec, Palette.TrayCurrent.ForState(spec.State), SystemInformation.SmallIconSize.Width))
            {
                var old = tray.Icon;
                tray.Icon = TrayIconPainter.ToIcon(bmp);
                if (old != null) old.Dispose();
            }
        }

        void ToggleMini()
        {
            if (mini.Visible) { mini.Hide(); return; }
            if (mini.JustAutoHidden) return;   // this click is what took focus away from it
            mini.ShowNearTray();
            if (current != null) mini.UpdateSnapshot(current, currentView != null ? currentView.SelectedBaseUrl : "");
        }

        // Opens the selected active instance's #monitor page; never bypasses to another server when Pinned+Offline.
        void OpenFull()
        {
            var view = currentView ?? (instanceManager != null ? instanceManager.CurrentView : null);
            // in the chat, the instance the chat is with
            var bound = chat != null && mini.ChatShown && instanceManager != null ? instanceManager.FindDescriptor(chat.BoundId) : null;
            if (bound == null && view != null && view.SelectedIsPinnedOffline)
                return;

            string baseUrl = bound != null ? bound.BaseUrl : view != null ? view.SelectedBaseUrl : "";
            if (string.IsNullOrEmpty(baseUrl))
            {
                OpenSettings();
                return;
            }

            var url = baseUrl + "/#monitor";
            var args = "--app=\"" + url + "\" --window-size=" + settings.FullWidth + "," + settings.FullHeight;
            try { Process.Start(new ProcessStartInfo("msedge", args) { UseShellExecute = true }); }
            catch
            {
                try { Process.Start(url); } catch { }
            }
        }

        void OpenLicenses()
        {
            if (disposed) return;
            if (licenses != null && !licenses.IsDisposed) { licenses.Activate(); return; }
            licenses = new LicenseDialog();
            licenses.FormClosed += delegate { licenses = null; };
            licenses.Show();
            licenses.Activate();
        }

        void OpenSettings()
        {
            if (disposed) return;
            if (settingsForm != null && !settingsForm.IsDisposed) { settingsForm.Activate(); return; }
            var roster = instanceManager != null ? instanceManager.CurrentRoster : null;
            var draft = coordinator.CreateDraft(settings, roster);
            settingsForm = new SettingsForm(draft, HandleSaveSettings, probeService.TestAsync, probeService.CancelCurrent);
            settingsForm.FormClosed += delegate
            {
                probeService.CancelCurrent();
                settingsForm = null;
            };
            settingsForm.Show();
            settingsForm.Activate();
        }

        SaveResult HandleSaveSettings(SettingsDraft draft)
        {
            string question = chat != null && draft != null ? chat.AskBeforeApplying(SettingsCoordinator.Preview(draft)) : "";
            if (question.Length > 0 && MessageBox.Show(settingsForm, question, "StrataTray", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return SaveResult.Fail(ChatText.SaveCancelled);

            var outcome = coordinator.SaveSettings(settings, draft, settingsFilePath);
            if (!outcome.UiResult.Succeeded) return outcome.UiResult;

            settings = outcome.Committed;
            if (instanceManager != null) instanceManager.ApplySettings(settings);
            mini.ApplyOptions(outcome.ViewOptions);
            if (chat != null) chat.OnSettingsApplied();
            return outcome.UiResult;
        }

        void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
        {
            if (disposed) return;
            if (e.Category != UserPreferenceCategory.General && e.Category != UserPreferenceCategory.Color) return;
            Action apply = delegate
            {
                if (disposed) return;
                if (!Palette.RefreshFromSystem()) return;
                if (mini != null && !mini.IsDisposed) mini.ApplyTheme();
                if (chat != null) chat.SetTheme(Palette.IsDark ? ChatTheme.Dark : ChatTheme.Light);
                if (menu != null && !menu.IsDisposed) DarkMenuFactory.ApplyTrayStyle(menu);
                if (settingsForm != null && !settingsForm.IsDisposed) settingsForm.ApplyTheme();
                if (icon.HasValue)
                {
                    var spec = icon.Value;
                    icon = null;
                    SetIcon(spec);
                }
            };
            if (marshal != null && !marshal.IsDisposed && marshal.IsHandleCreated)
            {
                try { marshal.BeginInvoke(apply); return; } catch { }
            }
            try { apply(); } catch { }
        }

        protected override void ExitThreadCore()
        {
            Dispose(true);
            base.ExitThreadCore();
        }

        // Idempotent resource cleanup: safe across Start() exceptions, ExitThreadCore(), and Program's using(ctx).
        protected override void Dispose(bool disposing)
        {
            if (disposed) return;
            disposed = true;

            if (disposing)
            {
                if (themeSubscribed)
                {
                    try { SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged; } catch { }
                    themeSubscribed = false;
                }

                if (settingsForm != null && !settingsForm.IsDisposed)
                {
                    try { settingsForm.Close(); } catch { }
                    try { settingsForm.Dispose(); } catch { }
                }
                settingsForm = null;

                if (chatClock != null) try { chatClock.Dispose(); } catch { }
                if (chat != null) try { chat.Dispose(); } catch { }
                if (licenses != null && !licenses.IsDisposed) try { licenses.Dispose(); } catch { }
                if (probeService != null) try { probeService.Dispose(); } catch { }
                if (discoveryPoller != null) try { discoveryPoller.Dispose(); } catch { }
                if (poller != null) try { poller.Dispose(); } catch { }
                if (tray != null)
                {
                    try { tray.Visible = false; } catch { }
                    var last = tray.Icon;
                    try { tray.Dispose(); } catch { }
                    if (last != null) last.Dispose();
                }
                if (menu != null) try { menu.Dispose(); } catch { }
                if (mini != null && !mini.IsDisposed)
                {
                    try { mini.Close(); } catch { }
                    try { mini.Dispose(); } catch { }
                }
                if (marshal != null && !marshal.IsDisposed) try { marshal.Dispose(); } catch { }
            }

            base.Dispose(disposing);
        }
    }
}
