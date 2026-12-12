using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using StrataTray.Domain.Chat;

namespace StrataTray.UI.Chat
{
    static class WebChatEnvironment
    {
        static bool prepared;

        // Throws WebView2RuntimeNotFoundException when this PC has no runtime.
        public static void Prepare(string loaderFolder)
        {
            if (!prepared)
            {
                CoreWebView2Environment.SetLoaderDllFolderPath(loaderFolder);
                prepared = true;
            }
            CoreWebView2Environment.GetAvailableBrowserVersionString();
        }
    }

    // The only file that names WebView2 types. ChatRuntime makes it, so a PC without WebView2 never loads them.
    class WebChatSurface : IChatSurface, IChatView
    {
        static Task<CoreWebView2Environment> environment;
        static readonly string[] MenuKept = { "undo", "redo", "cut", "copy", "paste", "pasteAndMatchStyle", "selectAll", "copyImage", "copyLinkLocation" };

        readonly ChatAssets assets;
        readonly string dataFolder;
        readonly WebView2 view = new WebView2();
        string host = "";
        bool disposed, navigated;

        // null also while the browser process is gone: the SDK's getter throws then.
        CoreWebView2 Core
        {
            get
            {
                if (disposed) return null;
                try { return view.CoreWebView2; } catch { return null; }
            }
        }

        public event Action Ready;
        public event Action<string> Broken;
        public event Action<int, string> ChatRequested;
        public event Action<int> AbortRequested;
        public event Action<int> Saved;
        public event Action<bool, bool> Held;
        public event Action Pressed;
        public event Action EscapePressed;
        public event Action<Action<ChatServerState>> InfoRequested;
        public event Action<string> Died;
        public event Action<string> OpenFailed;

        public Control View { get { return view; } }

        public WebChatSurface(ChatAssets assets, string dataFolder)
        {
            this.assets = assets;
            this.dataFolder = dataFolder;
            view.DefaultBackgroundColor = Palette.Bg;
            view.Visible = false;
            // A click inside a preview frame sends no message but moves the focus. The event can come late, after a menu
            // was opened by a click elsewhere, so it counts only while the mouse is over the page.
            view.GotFocus += delegate
            {
                if (!disposed && view.Visible && view.RectangleToScreen(view.ClientRectangle).Contains(Cursor.Position) && Pressed != null) Pressed();
            };
        }

        public async void Open(string host, string language, ChatTheme theme)
        {
            this.host = host;
            try
            {
                if (environment == null || environment.IsFaulted || environment.IsCanceled)
                    environment = CoreWebView2Environment.CreateAsync(null, dataFolder);
                await view.EnsureCoreWebView2Async(await environment);
                if (disposed) return;
                Configure();
                SetTheme(theme);
                await view.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(assets.Adapter());
                if (disposed) return;
                view.CoreWebView2.Navigate("https://" + host + "/?lang=" + language);
            }
            catch (Exception e)
            {
                if (!disposed && OpenFailed != null) OpenFailed(e.GetType().Name);
            }
        }

        void Configure()
        {
            var core = view.CoreWebView2;
            var s = core.Settings;
            s.AreDevToolsEnabled = false;
            s.AreHostObjectsAllowed = false;
            s.AreBrowserAcceleratorKeysEnabled = false;
            s.IsStatusBarEnabled = false;
            s.IsPasswordAutosaveEnabled = false;
            s.IsGeneralAutofillEnabled = false;

            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += OnResource;
            core.WebMessageReceived += OnMessage;
            core.PermissionRequested += delegate(object o, CoreWebView2PermissionRequestedEventArgs e)
            {
                e.State = CoreWebView2PermissionState.Deny;
                e.Handled = true;
            };
            core.NavigationStarting += OnNavigation;
            core.FrameNavigationStarting += delegate(object o, CoreWebView2NavigationStartingEventArgs e)
            {
                if (e.Uri != "about:srcdoc" && e.Uri != "about:blank") e.Cancel = true;
            };
            core.NewWindowRequested += delegate(object o, CoreWebView2NewWindowRequestedEventArgs e)
            {
                e.Handled = true;
                if (e.IsUserInitiated) OpenOutside(e.Uri);
            };
            core.LaunchingExternalUriScheme += delegate(object o, CoreWebView2LaunchingExternalUriSchemeEventArgs e) { e.Cancel = true; };
            core.ContextMenuRequested += delegate(object o, CoreWebView2ContextMenuRequestedEventArgs e)
            {
                // editing only: the default menu also reloads, prints, saves and goes back
                for (int i = e.MenuItems.Count - 1; i >= 0; i--)
                    if (Array.IndexOf(MenuKept, e.MenuItems[i].Name) < 0) e.MenuItems.RemoveAt(i);
                if (e.MenuItems.Count == 0) e.Handled = true;
            };
            core.DownloadStarting += OnDownload;
            core.ProcessFailed += OnProcessFailed;
        }

        static bool IsWeb(Uri uri) { return uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps; }

        static void OpenOutside(string address)
        {
            Uri uri;
            if (!Uri.TryCreate(address, UriKind.Absolute, out uri) || !IsWeb(uri)) return;
            try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); } catch { }
        }

        void OnNavigation(object sender, CoreWebView2NavigationStartingEventArgs e)
        {
            Uri uri;
            bool own = Uri.TryCreate(e.Uri, UriKind.Absolute, out uri) && uri.Scheme == Uri.UriSchemeHttps
                && uri.IsDefaultPort && uri.Host == host && uri.AbsolutePath == "/";
            // One document per surface: a reload would lose what is not saved, and its requests would be taken for the old ones.
            if (own && !navigated) { navigated = true; return; }
            e.Cancel = true;
            if (own) return;
            if (e.IsUserInitiated) OpenOutside(e.Uri);
        }

        void OnResource(object sender, CoreWebView2WebResourceRequestedEventArgs e)
        {
            Uri uri;
            if (!Uri.TryCreate(e.Request.Uri, UriKind.Absolute, out uri)) { Reply(e, ChatAssets.Forbidden()); return; }
            if (!IsWeb(uri)) return;                     // data: and blob: stay inside the page
            if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.Host != host) { Reply(e, ChatAssets.Forbidden()); return; }
            if (e.Request.Method != "GET") { Reply(e, ChatAssets.NotFound()); return; }
            switch (uri.AbsolutePath)
            {
                case "/metrics": Reply(e, ChatAssets.Metrics()); return;
                case "/health": AskHealth(e); return;
                default: Reply(e, assets.Get(uri.AbsolutePath)); return;
            }
        }

        void AskHealth(CoreWebView2WebResourceRequestedEventArgs e)
        {
            if (InfoRequested == null) { Reply(e, ChatAssets.NotFound()); return; }
            var deferral = e.GetDeferral();
            InfoRequested(delegate(ChatServerState state)
            {
                try { if (!disposed) Reply(e, ChatAssets.Health(state)); }
                catch { }
                finally { try { deferral.Complete(); } catch { } }
            });
        }

        void Reply(CoreWebView2WebResourceRequestedEventArgs e, ChatReply r)
        {
            e.Response = view.CoreWebView2.Environment.CreateWebResourceResponse(new MemoryStream(r.Body), r.Status, r.Reason, r.Headers);
        }

        void OnMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            string text;
            try { text = e.TryGetWebMessageAsString(); } catch { return; }
            var m = ChatBridge.Read(e.Source, host, text);
            if (m == null) return;
            switch (m.Kind)
            {
                case ChatMessageKind.Ready: if (Ready != null) Ready(); break;
                case ChatMessageKind.Broken: if (Broken != null) Broken(m.Value); break;
                case ChatMessageKind.Chat: if (ChatRequested != null) ChatRequested(m.Id, m.Value); break;
                case ChatMessageKind.Abort: if (AbortRequested != null) AbortRequested(m.Id); break;
                case ChatMessageKind.Saved: if (Saved != null) Saved(m.Id); break;
                case ChatMessageKind.Held: if (Held != null) Held(m.Value.StartsWith("1 ", StringComparison.Ordinal), m.Value.EndsWith(" 1", StringComparison.Ordinal)); break;
                case ChatMessageKind.Press: if (Pressed != null) Pressed(); break;
                case ChatMessageKind.Escape: if (EscapePressed != null) EscapePressed(); break;
            }
        }

        void OnDownload(object sender, CoreWebView2DownloadStartingEventArgs e)
        {
            e.Handled = true;
            var deferral = e.GetDeferral();
            string name = Path.GetFileName(e.ResultFilePath);
            Action ask = delegate
            {
                try
                {
                    using (var dlg = new SaveFileDialog { FileName = name, Filter = "Markdown (*.md)|*.md|모든 파일 (*.*)|*.*", OverwritePrompt = true })
                    {
                        if (disposed || dlg.ShowDialog(view.FindForm()) != DialogResult.OK) e.Cancel = true;
                        else e.ResultFilePath = dlg.FileName;
                    }
                }
                catch { e.Cancel = true; }
                finally { try { deferral.Complete(); } catch { } }
            };
            // A dialog may not run inside a WebView2 event.
            view.BeginInvoke(ask);
        }

        void OnProcessFailed(object sender, CoreWebView2ProcessFailedEventArgs e)
        {
            // Helper processes come back by themselves; without these two there is no page.
            if (e.ProcessFailedKind != CoreWebView2ProcessFailedKind.BrowserProcessExited
                && e.ProcessFailedKind != CoreWebView2ProcessFailedKind.RenderProcessExited) return;
            if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited) environment = null;
            string kind = e.ProcessFailedKind.ToString();
            Action tell = delegate { if (!disposed && Died != null) Died(kind); };
            view.BeginInvoke(tell);
        }

        public void ShowPage()
        {
            if (disposed) return;
            try
            {
                view.Visible = true;
                view.BringToFront();
            }
            catch { }            // the browser process is gone; Died is on its way
        }

        public void HidePage()
        {
            if (!disposed) try { view.Visible = false; } catch { }
        }

        public void FocusInput()
        {
            var core = Core;
            if (core == null) return;
            try { view.Focus(); var ignored = core.ExecuteScriptAsync("document.getElementById('input')?.focus()"); } catch { }
        }

        public void SetTheme(ChatTheme theme)
        {
            if (disposed) return;
            try
            {
                view.DefaultBackgroundColor = Palette.Bg;
                var core = Core;
                if (core != null) core.Profile.PreferredColorScheme = theme == ChatTheme.Dark
                    ? CoreWebView2PreferredColorScheme.Dark : CoreWebView2PreferredColorScheme.Light;
            }
            catch { }
        }

        public void Post(string message)
        {
            var core = Core;
            if (core != null) try { core.PostWebMessageAsString(message); } catch { }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            if (view.Parent != null) view.Parent.Controls.Remove(view);
            try { view.Dispose(); } catch { }
        }
    }
}
