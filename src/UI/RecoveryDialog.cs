using System;
using System.Drawing;
using System.Windows.Forms;

namespace StrataTray.UI
{
    enum RecoveryChoice
    {
        RestoreBackup,
        ResetWithBackup,
        Exit
    }

    // Small dedicated 3-button recovery dialog when settings.json is corrupted and a .bak exists.
    class RecoveryDialog : ScaledForm
    {
        RecoveryChoice choice = RecoveryChoice.Exit;

        RecoveryDialog(string reason)
        {
            Text = "StrataTray 설정 복구";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            Font = ui.Body;
            ClientSize = new Size(ui.S(460), ui.S(210));

            int x = ui.S(16), w = ui.S(428);
            var msg = new Label
            {
                Left = x,
                Top = ui.S(16),
                Width = w,
                Height = ui.S(96),
                Text = "설정 파일(settings.json)을 읽을 수 없다.\n원인: " + (reason ?? "알 수 없는 오류") + "\n\n아래 방법 중 하나를 선택한다. 복원이나 초기화 전에 현재 손상 파일은 .corrupt 백업으로 보관한다."
            };
            Controls.Add(msg);

            int btnY = ui.S(126), btnH = ui.S(30);
            var btnRestore = new Button { Left = x, Top = btnY, Width = ui.S(160), Height = btnH, Text = "직전 정상본(.bak) 복원" };
            var btnReset = new Button { Left = x + ui.S(168), Top = btnY, Width = ui.S(162), Height = btnH, Text = "백업 후 기본값 초기화" };
            var btnExit = new Button { Left = x + ui.S(338), Top = btnY, Width = ui.S(90), Height = btnH, Text = "종료" };

            btnRestore.Click += delegate { choice = RecoveryChoice.RestoreBackup; DialogResult = DialogResult.OK; Close(); };
            btnReset.Click += delegate { choice = RecoveryChoice.ResetWithBackup; DialogResult = DialogResult.OK; Close(); };
            btnExit.Click += delegate { choice = RecoveryChoice.Exit; DialogResult = DialogResult.Cancel; Close(); };

            Controls.Add(btnRestore);
            Controls.Add(btnReset);
            Controls.Add(btnExit);
            AcceptButton = btnRestore;
            CancelButton = btnExit;

            var p = Palette.Current;
            BackColor = p.Bg;
            ForeColor = p.Ink;
            msg.ForeColor = p.Ink;
            ThemedControls.ApplyButton(btnRestore, true);
            ThemedControls.ApplyButton(btnReset, false);
            ThemedControls.ApplyButton(btnExit, false);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            SystemTheme.ApplyTitleBar(Handle, Palette.IsDark);
        }

        public static RecoveryChoice Ask(string reason, bool hasBackup)
        {
            if (!hasBackup)
            {
                string text = "설정 파일(settings.json)을 읽을 수 없다.\n원인: " + (reason ?? "알 수 없는 오류")
                    + "\n\n손상된 파일을 .corrupt 백업으로 옮긴 뒤 기본값으로 초기화할까?\n('아니요'를 선택하면 설정 파일을 건드리지 않고 종료한다.)";
                var ans = MessageBox.Show(text, "StrataTray 설정 복구", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
                return ans == DialogResult.Yes ? RecoveryChoice.ResetWithBackup : RecoveryChoice.Exit;
            }

            using (var dlg = new RecoveryDialog(reason))
            {
                dlg.ShowDialog();
                return dlg.choice;
            }
        }
    }
}
