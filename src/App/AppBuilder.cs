using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Threading;
using System.Windows.Forms;
using StrataTray.Domain;
using StrataTray.Domain.Chat;
using StrataTray.Infra;
using StrataTray.Infra.Chat;
using StrataTray.UI;
using StrataTray.UI.Chat;

namespace StrataTray.App
{
    class SettingsLoadOutcome
    {
        public readonly Settings Settings;
        public readonly bool OpenSettingsOnStart;
        public readonly bool ShowMiniOnStart;
        public readonly bool Aborted;

        public SettingsLoadOutcome(Settings settings, bool openSettingsOnStart, bool showMiniOnStart, bool aborted)
        {
            Settings = settings;
            OpenSettingsOnStart = openSettingsOnStart;
            ShowMiniOnStart = showMiniOnStart;
            Aborted = aborted;
        }
    }

    // Two-phase startup builder (All-or-Nothing): prepares environment, recovers settings, and wires a hidden TrayContext.
    static class AppBuilder
    {
        public static TrayContext Build()
        {
            Control marshal = null;
            ConnectionProbeService probeService = null;
            Poller poller = null;
            InstanceDiscoveryPoller discoveryPoller = null;
            TrayContext ctx = null;

            try
            {
                Ui.UseMonitorDpi();   // each window follows its monitor's DPI; see Dpi.cs
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);

                var load = LoadOrRecoverSettings(Settings.DefaultFilePath, RecoveryDialog.Ask, ShowError);
                if (load.Aborted || load.Settings == null) return null;

                var startupRegistry = new StartupRegistry(Application.ExecutablePath);
                var coordinator = new SettingsCoordinator(startupRegistry);

                marshal = new Control();
                marshal.CreateControl();
                if (marshal.Handle == IntPtr.Zero) throw new InvalidOperationException("no window handle");

                Action<Action> dispatch = delegate(Action action)
                {
                    // the control may go between the check and the call, while the tray is closing
                    try { if (!marshal.IsDisposed && marshal.IsHandleCreated) marshal.BeginInvoke(action); }
                    catch (InvalidOperationException) { }
                };
                probeService = new ConnectionProbeService(dispatch);

                InstanceManager manager = null;
                poller = Poller.CreateDetailed(dispatch, delegate(long gen, Snapshot snap, ServerKind kind)
                {
                    if (manager != null) manager.OnDetailedPoll(gen, snap, kind);
                });
                discoveryPoller = new InstanceDiscoveryPoller(
                    new StrataInstanceProbe(),
                    dispatch,
                    delegate(long gen, string id, InstanceProbeResult res)
                    {
                        if (manager != null) manager.OnDiscoveryProbe(gen, id, res);
                    },
                    delegate(long gen)
                    {
                        if (manager != null) manager.OnScanRoundCompleted(gen);
                    });

                manager = new InstanceManager(load.Settings, poller, discoveryPoller);
                var chat = BuildChat(manager, dispatch);

                ctx = new TrayContext(
                    load.Settings,
                    marshal,
                    startupRegistry,
                    coordinator,
                    probeService,
                    poller,
                    discoveryPoller,
                    manager,
                    load.OpenSettingsOnStart,
                    load.ShowMiniOnStart,
                    Settings.DefaultFilePath,
                    chat);
                return ctx;
            }
            catch (Exception e)
            {
                if (ctx != null)
                {
                    try { ctx.Dispose(); } catch { }
                }
                else
                {
                    if (discoveryPoller != null) try { discoveryPoller.Dispose(); } catch { }
                    if (poller != null) try { poller.Dispose(); } catch { }
                    if (probeService != null) try { probeService.Dispose(); } catch { }
                    if (marshal != null && !marshal.IsDisposed) try { marshal.Dispose(); } catch { }
                }
                ShowError("StrataTray 초기화에 실패해 종료한다: " + e.Message);
                return null;
            }
        }

        // Only wires the chat: no file, thread, connection or WebView2 part is touched before the chat tab is first used.
        internal static ChatCoordinator BuildChat(InstanceManager manager, Action<Action> dispatch)
        {
            var log = new ChatLog(ChatLog.DefaultPath);
            return new ChatCoordinator(new ChatDependencies
            {
                Find = manager.FindDescriptor,
                KindOf = manager.KindOf,
                SelectedId = delegate { return manager.CurrentView != null ? manager.CurrentView.SelectedInstanceId : ""; },
                Searching = delegate { return manager.CurrentView == null || manager.CurrentView.IsInitialScanPending; },
                CreateSurface = delegate { return new ChatRuntime().Create(); },
                CreateInfo = delegate(InstanceDescriptor d, Func<ServerKind> kind) { return new StrataChatInfo(d.Target, kind); },
                CreateTransport = delegate(InstanceDescriptor d, IChatServerInfo info) { return new HttpChatTransport(d.Id, d.Target, info, log); },
                Dispatch = dispatch,
                Background = delegate(Action work) { ThreadPool.QueueUserWorkItem(delegate { work(); }); },
                Now = delegate { return DateTime.UtcNow; },
                LogSurface = log.Surface,
                Language = PageLanguage(CultureInfo.CurrentUICulture.TwoLetterISOLanguageName)
            });
        }

        internal static string PageLanguage(string code)
        {
            return Array.IndexOf(new[] { "de", "fr", "es", "ja", "ko", "pt", "ru", "zh", "he" }, code) >= 0 ? code : "en";
        }

        // Pure read-only load & recovery (never writes default settings.json on missing file).
        internal static SettingsLoadOutcome LoadOrRecoverSettings(
            string filePath,
            Func<string, bool, RecoveryChoice> askUser,
            Action<string> notifyError)
        {
            if (!File.Exists(filePath))
                return new SettingsLoadOutcome(Settings.CreateDefault(), openSettingsOnStart: false, showMiniOnStart: true, aborted: false);

            try
            {
                var loaded = Settings.LoadStrict(filePath);
                if (loaded == null)
                    return new SettingsLoadOutcome(Settings.CreateDefault(), openSettingsOnStart: false, showMiniOnStart: true, aborted: false);
                bool needSettings = loaded.HasAnyDecryptFailure || loaded.HasIncompleteMigratedEntry;
                return new SettingsLoadOutcome(loaded, openSettingsOnStart: needSettings, showMiniOnStart: false, aborted: false);
            }
            catch (InvalidDataException parseErr)
            {
                string bakPath = filePath + ".bak";
                bool hasBak = File.Exists(bakPath);
                RecoveryChoice choice = askUser != null ? askUser(parseErr.Message, hasBak) : RecoveryChoice.Exit;

                if (choice == RecoveryChoice.RestoreBackup && hasBak)
                {
                    try
                    {
                        // Pre-validate .bak in memory before touching settings.json.
                        var restored = Settings.LoadStrict(bakPath);
                        if (restored == null) throw new InvalidDataException("백업 파일이 비어 있다.");

                        BackupCorruptFile(filePath);
                        File.Copy(bakPath, filePath, true);
                        bool needSettings = restored.HasAnyDecryptFailure || restored.HasIncompleteMigratedEntry;
                        return new SettingsLoadOutcome(restored, openSettingsOnStart: needSettings, showMiniOnStart: false, aborted: false);
                    }
                    catch (InvalidDataException bakErr)
                    {
                        // .bak is also corrupted: fall back to 2-button reset/exit without touching settings.json yet.
                        choice = askUser != null
                            ? askUser("직전 정상본(.bak)도 손상되어 복원할 수 없다: " + bakErr.Message, false)
                            : RecoveryChoice.Exit;
                    }
                    catch (Exception ioErr)
                    {
                        if (notifyError != null) notifyError("설정 파일을 백업·복원할 수 없어 종료한다: " + ioErr.Message);
                        return new SettingsLoadOutcome(null, false, false, aborted: true);
                    }
                }

                if (choice == RecoveryChoice.ResetWithBackup)
                {
                    try
                    {
                        BackupCorruptFile(filePath);
                        return new SettingsLoadOutcome(Settings.CreateDefault(), openSettingsOnStart: true, showMiniOnStart: false, aborted: false);
                    }
                    catch (Exception ioErr)
                    {
                        if (notifyError != null) notifyError("손상된 설정 파일을 백업할 수 없어 종료한다: " + ioErr.Message);
                        return new SettingsLoadOutcome(null, false, false, aborted: true);
                    }
                }

                return new SettingsLoadOutcome(null, false, false, aborted: true);
            }
            catch (Exception ioErr)
            {
                if (notifyError != null) notifyError("설정 파일을 읽을 수 없어 종료한다: " + ioErr.Message);
                return new SettingsLoadOutcome(null, false, false, aborted: true);
            }
        }

        static void BackupCorruptFile(string filePath)
        {
            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            string dest = filePath + ".corrupt." + stamp;
            if (File.Exists(dest)) dest = filePath + ".corrupt." + stamp + "." + Guid.NewGuid().ToString("N").Substring(0, 6);
            File.Move(filePath, dest);
        }

        static void ShowError(string message)
        {
            try { MessageBox.Show(message, "StrataTray", MessageBoxButtons.OK, MessageBoxIcon.Error); } catch { }
        }
    }
}
