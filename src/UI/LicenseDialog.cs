using System;
using System.Drawing;
using System.Text;
using System.Windows.Forms;
using StrataTray.UI.Chat;

namespace StrataTray.UI
{
    // The licenses of what is embedded in the exe: showing them is a condition of using it.
    class LicenseDialog : ScaledForm
    {
        static readonly string[,] Parts =
        {
            { "Strata web page (github.com/Niko1221/Strata)", "strata/LICENSE" },
            { "Outfit font", "strata/web/fonts/OFL.txt" },
            { "KaTeX", "strata/web/vendor/katex/LICENSE" },
            { "Microsoft WebView2 SDK", "webview2/LICENSE.txt" },
            { "Microsoft WebView2 SDK: notices", "webview2/NOTICE.txt" }
        };

        public LicenseDialog()
        {
            Text = ChatText.LicenseTitle;
            StartPosition = FormStartPosition.CenterScreen;
            MinimizeBox = false;
            MaximizeBox = false;
            ShowInTaskbar = false;
            ClientSize = new Size(ui.S(560), ui.S(480));
            BackColor = Palette.Bg;
            KeyPreview = true;
            var box = new TextBox
            {
                Multiline = true,
                ReadOnly = true,
                WordWrap = true,
                ScrollBars = ScrollBars.Vertical,
                Dock = DockStyle.Fill,
                BorderStyle = BorderStyle.None,
                BackColor = Palette.Surface,
                ForeColor = Palette.Ink,
                Font = ui.Unit,
                Text = AllText(),
                TabStop = false
            };
            Controls.Add(box);
            KeyDown += delegate(object s, KeyEventArgs e) { if (e.KeyCode == Keys.Escape) Close(); };
        }

        internal static string AllText(Func<string, byte[]> load = null)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < Parts.GetLength(0); i++)
            {
                byte[] bytes = (load ?? ChatAssets.Resource)(Parts[i, 1]);
                if (bytes == null) continue;
                sb.Append("== ").Append(Parts[i, 0]).Append(" ==\r\n\r\n")
                  .Append(Encoding.UTF8.GetString(bytes).TrimStart('﻿').Replace("\r\n", "\n").Replace("\n", "\r\n").Trim())
                  .Append("\r\n\r\n\r\n");
            }
            return sb.ToString();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            SystemTheme.ApplyTitleBar(Handle, Palette.IsDark);
        }
    }
}
