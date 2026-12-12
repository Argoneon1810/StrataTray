// StrataTray: a Windows tray monitor for a Strata server (github.com/Niko1221/Strata).
// Collapsed: the tray icon's color is the model state. Mini: 2 or 4 chosen cards above the tray.
// Chat: the mini window's second tab, Strata's own chat page in WebView2 (fetched by tools/build/fetch.ps1).
// Full: Strata's own Monitor page (<address>/#monitor) in an Edge app window.
// Data: the Strata app's control address (GET /api/native + /api/monitor), a CLI server's serving address
// (GET /v1/telemetry on strata serve's port), or an older Strata server's GET /metrics; see StrataClient.cs.
// Written for C# 5 so the csc.exe that ships with Windows (.NET Framework 4) can build it too: run build.cmd.
using System;
using System.Threading;
using System.Windows.Forms;
using StrataTray.App;

namespace StrataTray
{
    static class Program
    {
        [STAThread]
        static void Main()
        {
            bool created;
            using (var mutex = new Mutex(true, "StrataTray.SingleInstance", out created))
            {
                if (!created) return;
                using (var ctx = AppBuilder.Build())
                {
                    if (ctx == null) return;
                    ctx.Start();
                    Application.Run(ctx);
                }
            }
        }
    }
}
