using System;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Windows.Forms;
using Microsoft.Win32;
using StrataTray.Domain.Chat;

namespace StrataTray.UI.Chat
{
    // A surface that is also a WinForms control, for the pane that holds it.
    interface IChatView
    {
        Control View { get; }
    }

    class ChatUnavailableException : Exception
    {
        public readonly string Reason;   // for ChatText.SurfaceUnavailable
        public ChatUnavailableException(string reason) : base(reason) { Reason = reason; }
    }

    // Loads the embedded WebView2 parts on the first chat and turns everything that can go wrong into one exception.
    // Only Make names WebChatSurface: until it is called, no WebView2 type is loaded.
    class ChatRuntime
    {
        public const string SdkVersion = "1.0.4370.26";
        const string LoaderName = "WebView2Loader.dll";
        static bool resolving;

        readonly string root;
        readonly Func<string, byte[]> load;

        public ChatRuntime(string root = null, Func<string, byte[]> load = null)
        {
            this.root = root ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StrataTray");
            this.load = load ?? ChatAssets.Resource;
        }

        public IChatSurface Create()
        {
            try
            {
                if (!Environment.Is64BitProcess || !HasFramework462() || !IsX64()) throw new ChatUnavailableException("platform");
                if (load("webview2/Microsoft.Web.WebView2.Core.dll") == null) throw new ChatUnavailableException("runtime");
                if (!resolving)
                {
                    AppDomain.CurrentDomain.AssemblyResolve += Resolve;
                    resolving = true;
                }
                string folder = ExtractLoader();
                return Make(folder);
            }
            catch (ChatUnavailableException) { throw; }
            catch (Exception e)
            {
                throw new ChatUnavailableException(IsMissingRuntime(e) ? "runtime" : e.GetType().Name);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        IChatSurface Make(string loaderFolder)
        {
            WebChatEnvironment.Prepare(loaderFolder);
            return new WebChatSurface(new ChatAssets(load), Path.Combine(root, "chat"));
        }

        static bool IsMissingRuntime(Exception e)
        {
            for (; e != null; e = e.InnerException)
                if (e.GetType().Name == "WebView2RuntimeNotFoundException") return true;
            return false;
        }

        static bool IsX64()
        {
            return string.Equals(Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE"), "AMD64", StringComparison.OrdinalIgnoreCase);
        }

        static bool HasFramework462()
        {
            try
            {
                using (var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full"))
                    return k != null && k.GetValue("Release") is int && (int)k.GetValue("Release") >= 394802;
            }
            catch { return false; }
        }

        Assembly Resolve(object sender, ResolveEventArgs e)
        {
            string name = new AssemblyName(e.Name).Name;
            if (name != "Microsoft.Web.WebView2.Core" && name != "Microsoft.Web.WebView2.WinForms") return null;
            byte[] bytes = load("webview2/" + name + ".dll");
            return bytes != null ? Assembly.Load(bytes) : null;
        }

        // A native DLL cannot be loaded from memory. The file is compared with the embedded one every time before it is used.
        internal string ExtractLoader()
        {
            byte[] want = load("webview2/" + LoaderName);
            if (want == null) throw new ChatUnavailableException("runtime");
            string folder = Path.Combine(root, "webview2", SdkVersion), path = Path.Combine(folder, LoaderName);
            try
            {
                if (File.Exists(path) && Same(File.ReadAllBytes(path), want)) return folder;
                Directory.CreateDirectory(folder);
                string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllBytes(temp, want);
                try
                {
                    File.Delete(path);
                    File.Move(temp, path);
                }
                finally { try { File.Delete(temp); } catch { } }
                if (Same(File.ReadAllBytes(path), want)) return folder;
            }
            catch (Exception) { }
            throw new ChatUnavailableException("loader");
        }

        static bool Same(byte[] a, byte[] b)
        {
            using (var sha = SHA256.Create())
                return Convert.ToBase64String(sha.ComputeHash(a)) == Convert.ToBase64String(sha.ComputeHash(b));
        }
    }
}
