using System;
using System.Collections.Generic;
using System.Drawing;
using System.Text;
using System.Windows.Forms;
using StrataTray.Domain;

namespace StrataTray.UI
{
    class SettingsForm : ScaledForm
    {
        readonly SettingsDraft initialDraft;
        readonly Func<SettingsDraft, SaveResult> onSave;
        readonly Action<string, string, TlsPin, Action<ConnectionTestResult>> onProbe;
        readonly Action onCancelProbe;

        readonly List<CheckBox> builtInChecks = new List<CheckBox>();
        readonly List<string> builtInIds = new List<string>();
        readonly List<Label> builtInUrlLabels = new List<Label>();
        readonly List<Label> builtInDiagLabels = new List<Label>();
        readonly List<CustomInstanceDraft> customDrafts = new List<CustomInstanceDraft>();

        readonly ThemedGroupBox builtInGroup, customGroup;
        readonly ListBox instanceList;
        readonly Button btnAdd, btnRemove, btnTest, btnUnpin, btnOk, btnCancel;
        readonly TextBox txtName, txtAddress, txtApiKey;
        readonly CheckBox chkShowKey, chkClearKey, chkStartup;
        readonly Label lblName, lblAddress, lblApiKey, lblDecryptWarn, lblTestResult, lblPinInfo, lblSaveError, lblEmptyDetail, lblCardCount;
        readonly RadioButton two, four;
        readonly ComboBox[] cards = new ComboBox[4];

        int selectedIndex = -1;
        bool loadingDetail;
        int probeId;

        public SettingsForm(
            SettingsDraft draft,
            Func<SettingsDraft, SaveResult> onSave,
            Action<string, string, TlsPin, Action<ConnectionTestResult>> onProbe,
            Action onCancelProbe)
        {
            initialDraft = draft ?? new SettingsDraft();
            this.onSave = onSave;
            this.onProbe = onProbe;
            this.onCancelProbe = onCancelProbe;

            // Deep-copy custom instance drafts so Cancel never mutates live state.
            if (initialDraft.CustomInstances != null)
            {
                for (int i = 0; i < initialDraft.CustomInstances.Count; i++)
                {
                    var src = initialDraft.CustomInstances[i];
                    if (src == null) continue;
                    customDrafts.Add(new CustomInstanceDraft
                    {
                        Id = src.Id ?? "",
                        Name = src.Name ?? "",
                        BaseUrl = src.BaseUrl ?? "",
                        ApiKeyInput = src.ApiKeyInput ?? "",
                        KeyAction = src.KeyAction,
                        ApiKeyDecryptFailed = src.ApiKeyDecryptFailed,
                        HasSavedKey = src.HasSavedKey,
                        PinAuthority = src.PinAuthority ?? "",
                        PinSha256 = src.PinSha256 ?? ""
                    });
                }
            }

            Text = "StrataTray 설정";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            Font = ui.Body;
            ClientSize = new Size(ui.S(680), ui.S(585));

            int pad = ui.S(16);
            int fullW = ClientSize.Width - 2 * pad;
            int y = ui.S(12);

            // 1. Top block: Built-in 3 default ports (auto-discovery toggle + live diagnostics).
            builtInGroup = new ThemedGroupBox
            {
                Text = "기본 내장 포트 (로컬 자동 탐지 — 설정 없이 자동 부착)",
                Left = pad,
                Top = y,
                Width = fullW,
                Height = ui.S(102)
            };
            Controls.Add(builtInGroup);

            var diags = initialDraft.BuiltInDiagnostics ?? new List<BuiltInDiagnosticItem>();
            for (int i = 0; i < diags.Count && i < 3; i++)
            {
                var d = diags[i];
                int ry = ui.S(22) + i * ui.S(24);
                var chk = new CheckBox
                {
                    Left = ui.S(12),
                    Top = ry,
                    Width = ui.S(150),
                    Height = ui.S(20),
                    Text = d.Name,
                    Checked = d.Enabled && !d.OverriddenByCustom,
                    Enabled = !d.OverriddenByCustom
                };
                builtInChecks.Add(chk);
                builtInIds.Add(d.Id);
                builtInGroup.Controls.Add(chk);

                var lblUrl = new Label
                {
                    Left = ui.S(168),
                    Top = ry + ui.S(2),
                    Width = ui.S(175),
                    Height = ui.S(18),
                    Text = d.BaseUrl
                };
                builtInUrlLabels.Add(lblUrl);
                builtInGroup.Controls.Add(lblUrl);

                var lblDiag = new Label
                {
                    Left = ui.S(350),
                    Top = ry + ui.S(2),
                    Width = fullW - ui.S(362),
                    Height = ui.S(18),
                    AutoEllipsis = true,
                    Text = d.StatusText
                };
                builtInDiagLabels.Add(lblDiag);
                builtInGroup.Controls.Add(lblDiag);
            }
            y += builtInGroup.Height + ui.S(10);

            // 2. Middle block: Custom instances Master-Detail (left list, right editor).
            customGroup = new ThemedGroupBox
            {
                Text = "사용자 추가 인스턴스 (비기본 포트 · 원격 PC · 리버스 프록시)",
                Left = pad,
                Top = y,
                Width = fullW,
                Height = ui.S(286)
            };
            Controls.Add(customGroup);

            int leftW = ui.S(200);
            instanceList = new ListBox
            {
                Left = ui.S(12),
                Top = ui.S(24),
                Width = leftW,
                Height = ui.S(216),
                IntegralHeight = false
            };
            ThemedControls.ConfigureListBox(instanceList, ui);
            instanceList.SelectedIndexChanged += delegate { OnSelectionChanged(); };
            customGroup.Controls.Add(instanceList);

            btnAdd = new Button { Left = ui.S(12), Top = ui.S(246), Width = ui.S(96), Height = ui.S(28), Text = "추가" };
            btnRemove = new Button { Left = ui.S(116), Top = ui.S(246), Width = ui.S(96), Height = ui.S(28), Text = "삭제" };
            btnAdd.Click += delegate { AddCustomInstance(); };
            btnRemove.Click += delegate { RemoveSelectedInstance(); };
            customGroup.Controls.Add(btnAdd);
            customGroup.Controls.Add(btnRemove);

            int rx = ui.S(226);
            int rw = fullW - rx - ui.S(14);
            int dy = ui.S(22);

            lblEmptyDetail = new Label
            {
                Left = rx,
                Top = dy + ui.S(40),
                Width = rw,
                Height = ui.S(60),
                ForeColor = SystemColors.GrayText,
                Text = "사용자 추가 인스턴스가 없다.\n기본 3포트 외 원격 PC·Caddy 프록시·비기본 포트 서버가 있으면 왼쪽 [추가]를 누른다."
            };
            customGroup.Controls.Add(lblEmptyDetail);

            lblName = MakeLabel("이름 (별칭, 비우면 주소로 표시)", rx, dy);
            customGroup.Controls.Add(lblName);
            txtName = new TextBox { Left = rx, Top = dy + ui.S(18), Width = rw };
            txtName.TextChanged += delegate { SyncDetailToDraft(false); };
            customGroup.Controls.Add(txtName);
            dy += ui.S(46);

            lblAddress = MakeLabel("Strata 주소 (예: https://host:port 또는 http://192.0.2.10:8080)", rx, dy);
            customGroup.Controls.Add(lblAddress);
            txtAddress = new TextBox { Left = rx, Top = dy + ui.S(18), Width = rw };
            txtAddress.TextChanged += delegate { SyncDetailToDraft(false); CancelActiveProbe(); };
            customGroup.Controls.Add(txtAddress);
            dy += ui.S(46);

            lblApiKey = MakeLabel("API 키 (서버가 요구할 때만 입력)", rx, dy);
            customGroup.Controls.Add(lblApiKey);
            txtApiKey = new TextBox { Left = rx, Top = dy + ui.S(18), Width = rw - ui.S(70), UseSystemPasswordChar = true };
            txtApiKey.TextChanged += delegate { SyncDetailToDraft(true); CancelActiveProbe(); };
            chkShowKey = new CheckBox { Left = rx + rw - ui.S(62), Top = dy + ui.S(19), Width = ui.S(62), Text = "보이기" };
            chkShowKey.CheckedChanged += delegate { txtApiKey.UseSystemPasswordChar = !chkShowKey.Checked; };
            customGroup.Controls.Add(txtApiKey);
            customGroup.Controls.Add(chkShowKey);
            dy += ui.S(44);

            lblDecryptWarn = new Label
            {
                Left = rx,
                Top = dy,
                Width = rw,
                Height = ui.S(30),
                ForeColor = Color.FromArgb(180, 90, 0),
                Text = "이 항목의 저장된 API 키를 복호화할 수 없다. 새 키를 입력하거나 아래 체크로 삭제할 수 있다."
            };
            customGroup.Controls.Add(lblDecryptWarn);
            dy += ui.S(30);

            chkClearKey = new CheckBox { Left = rx, Top = dy, Width = rw, Text = "저장된 암호화 API 키 삭제" };
            chkClearKey.CheckedChanged += delegate
            {
                if (loadingDetail) return;
                txtApiKey.Enabled = !chkClearKey.Checked;
                if (chkClearKey.Checked) txtApiKey.Text = "";
                SyncDetailToDraft(true);
                CancelActiveProbe();
            };
            customGroup.Controls.Add(chkClearKey);
            dy += ui.S(26);

            btnTest = new Button { Left = rx, Top = dy, Width = ui.S(96), Height = ui.S(26), Text = "연결 확인" };
            lblTestResult = new Label { Left = rx + ui.S(104), Top = dy + ui.S(5), Width = rw - ui.S(104), Height = ui.S(18), AutoEllipsis = true };
            btnTest.Click += delegate { StartProbe(false); };
            customGroup.Controls.Add(btnTest);
            customGroup.Controls.Add(lblTestResult);
            dy += ui.S(32);

            lblPinInfo = new Label { Left = rx, Top = dy + ui.S(4), Width = rw - ui.S(96), Height = ui.S(18), AutoEllipsis = true, ForeColor = SystemColors.GrayText };
            btnUnpin = new Button { Left = rx + rw - ui.S(88), Top = dy, Width = ui.S(88), Height = ui.S(24), Text = "신뢰 해제" };
            btnUnpin.Click += delegate
            {
                if (selectedIndex < 0 || selectedIndex >= customDrafts.Count) return;
                customDrafts[selectedIndex].PinAuthority = "";
                customDrafts[selectedIndex].PinSha256 = "";
                CancelActiveProbe();
                UpdatePinInfo();
            };
            customGroup.Controls.Add(lblPinInfo);
            customGroup.Controls.Add(btnUnpin);

            y += customGroup.Height + ui.S(10);

            // 3. Bottom block: Mini card layout + startup + Save/Cancel.
            lblCardCount = MakeLabel("미니 보기 카드 수", pad, y + ui.S(2));
            Controls.Add(lblCardCount);
            two = new RadioButton { Left = pad + ui.S(120), Top = y, Width = ui.S(52), Text = "2개", Checked = initialDraft.MiniCount == 2 };
            four = new RadioButton { Left = pad + ui.S(178), Top = y, Width = ui.S(52), Text = "4개", Checked = initialDraft.MiniCount != 2 };
            two.CheckedChanged += delegate { UpdateCardEnable(); };
            Controls.Add(two);
            Controls.Add(four);

            chkStartup = new CheckBox
            {
                Left = pad + ui.S(250),
                Top = y,
                Width = ui.S(220),
                Text = "Windows 시작 시 함께 실행",
                Checked = initialDraft.StartWithWindows
            };
            Controls.Add(chkStartup);
            y += ui.S(28);

            int cw = (fullW - ui.S(30)) / 4;
            for (int i = 0; i < 4; i++)
            {
                var cb = new ThemedComboBox(ui)
                {
                    Left = pad + i * (cw + ui.S(10)),
                    Top = y,
                    Width = cw
                };
                foreach (var d in CardDefs.All) cb.Items.Add(d.Label);
                string cardKey = initialDraft.MiniCards != null && i < initialDraft.MiniCards.Length ? initialDraft.MiniCards[i] : CardKeys.All[i];
                cb.SelectedIndex = Math.Max(0, CardDefs.All.IndexOf(CardDefs.Find(cardKey)));
                cards[i] = cb;
                Controls.Add(cb);
            }
            y += ui.S(34);

            lblSaveError = new Label
            {
                Left = pad,
                Top = y + ui.S(4),
                Width = fullW - ui.S(200),
                Height = ui.S(32),
                AutoEllipsis = true
            };
            Controls.Add(lblSaveError);

            btnOk = new Button { Text = "저장", Width = ui.S(90), Height = ui.S(30), Left = ClientSize.Width - ui.S(200), Top = ClientSize.Height - ui.S(44) };
            btnCancel = new Button { Text = "취소", Width = ui.S(90), Height = ui.S(30), Left = ClientSize.Width - ui.S(104), Top = ClientSize.Height - ui.S(44) };
            btnOk.Click += delegate { SaveAndClose(); };
            btnCancel.Click += delegate { Close(); };
            Controls.Add(btnOk);
            Controls.Add(btnCancel);
            AcceptButton = btnOk;
            CancelButton = btnCancel;

            UpdateCardEnable();
            RefreshInstanceList(customDrafts.Count > 0 ? 0 : -1);
            ApplyTheme();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            SystemTheme.ApplyTitleBar(Handle, Palette.IsDark);
        }

        public void ApplyTheme()
        {
            var p = Palette.Current;
            BackColor = p.Bg;
            ForeColor = p.Ink;
            if (IsHandleCreated) SystemTheme.ApplyTitleBar(Handle, p.IsDark);

            builtInGroup.BackColor = p.Bg;
            builtInGroup.ForeColor = p.Muted;
            customGroup.BackColor = p.Bg;
            customGroup.ForeColor = p.Muted;

            for (int i = 0; i < builtInChecks.Count; i++)
            {
                builtInChecks[i].BackColor = p.Bg;
                builtInChecks[i].ForeColor = builtInChecks[i].Enabled ? p.Ink : p.Muted;
            }
            for (int i = 0; i < builtInUrlLabels.Count; i++)
            {
                builtInUrlLabels[i].BackColor = p.Bg;
                builtInUrlLabels[i].ForeColor = p.Muted;
            }
            for (int i = 0; i < builtInDiagLabels.Count; i++)
            {
                builtInDiagLabels[i].BackColor = p.Bg;
                builtInDiagLabels[i].ForeColor = p.Ink;
            }

            instanceList.BackColor = p.Surface;
            instanceList.ForeColor = p.Ink;

            ThemedControls.ApplyTextBox(txtName);
            ThemedControls.ApplyTextBox(txtAddress);
            ThemedControls.ApplyTextBox(txtApiKey);

            ThemedControls.ApplyButton(btnAdd, false);
            ThemedControls.ApplyButton(btnRemove, false);
            ThemedControls.ApplyButton(btnTest, false);
            ThemedControls.ApplyButton(btnUnpin, false);
            ThemedControls.ApplyButton(btnOk, true);
            ThemedControls.ApplyButton(btnCancel, false);

            lblName.ForeColor = p.Ink;
            lblAddress.ForeColor = p.Ink;
            lblApiKey.ForeColor = p.Ink;
            lblEmptyDetail.ForeColor = p.Muted;
            lblDecryptWarn.ForeColor = p.Warn;
            lblTestResult.ForeColor = p.Ink;
            lblPinInfo.ForeColor = p.Muted;
            lblSaveError.ForeColor = p.Danger;
            lblCardCount.ForeColor = p.Ink;

            chkShowKey.BackColor = p.Bg;
            chkShowKey.ForeColor = p.Ink;
            chkClearKey.BackColor = p.Bg;
            chkClearKey.ForeColor = p.Ink;
            chkStartup.BackColor = p.Bg;
            chkStartup.ForeColor = p.Ink;
            two.BackColor = p.Bg;
            two.ForeColor = p.Ink;
            four.BackColor = p.Bg;
            four.ForeColor = p.Ink;

            for (int i = 0; i < cards.Length; i++)
            {
                cards[i].BackColor = p.Surface;
                cards[i].ForeColor = p.Ink;
            }

            Invalidate(true);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            CancelActiveProbe();
            base.OnFormClosing(e);
        }

        void CancelActiveProbe()
        {
            probeId++;
            if (onCancelProbe != null) onCancelProbe();
        }

        static Label MakeLabel(string text, int x, int y)
        {
            return new Label { Text = text, Left = x, Top = y, AutoSize = true };
        }

        void UpdateCardEnable()
        {
            cards[2].Enabled = cards[3].Enabled = !two.Checked;
        }

        string ListDisplayFor(CustomInstanceDraft item)
        {
            string title = !string.IsNullOrEmpty(item.Name)
                ? item.Name
                : (!string.IsNullOrEmpty(item.BaseUrl) ? item.BaseUrl : "(새 인스턴스)");
            if (string.IsNullOrEmpty(item.BaseUrl) || item.ApiKeyDecryptFailed)
                return title + " [복구 필요]";
            return title;
        }

        void RefreshInstanceList(int selectIdx)
        {
            loadingDetail = true;
            instanceList.Items.Clear();
            for (int i = 0; i < customDrafts.Count; i++)
                instanceList.Items.Add(ListDisplayFor(customDrafts[i]));
            if (selectIdx >= 0 && selectIdx < customDrafts.Count)
                instanceList.SelectedIndex = selectIdx;
            else
                instanceList.SelectedIndex = -1;
            loadingDetail = false;
            OnSelectionChanged();
        }

        void OnSelectionChanged()
        {
            if (loadingDetail) return;
            CancelActiveProbe();
            selectedIndex = instanceList.SelectedIndex;
            bool hasSel = selectedIndex >= 0 && selectedIndex < customDrafts.Count;

            lblEmptyDetail.Visible = !hasSel;
            lblName.Visible = hasSel;
            lblAddress.Visible = hasSel;
            lblApiKey.Visible = hasSel;
            txtName.Visible = hasSel;
            txtAddress.Visible = hasSel;
            txtApiKey.Visible = hasSel;
            chkShowKey.Visible = hasSel;
            btnTest.Visible = hasSel;
            lblTestResult.Visible = hasSel;
            lblPinInfo.Visible = hasSel;
            btnUnpin.Visible = hasSel;
            btnRemove.Enabled = hasSel;

            if (!hasSel)
            {
                lblDecryptWarn.Visible = false;
                chkClearKey.Visible = false;
                return;
            }

            loadingDetail = true;
            var item = customDrafts[selectedIndex];
            txtName.Text = item.Name ?? "";
            txtAddress.Text = item.BaseUrl ?? "";
            txtApiKey.Text = item.KeyAction == ApiKeyEditAction.Clear ? "" : (item.ApiKeyInput ?? "");
            bool showDecrypt = item.ApiKeyDecryptFailed;
            lblDecryptWarn.Visible = showDecrypt;
            chkClearKey.Visible = showDecrypt;
            chkClearKey.Checked = showDecrypt && item.KeyAction == ApiKeyEditAction.Clear;
            txtApiKey.Enabled = !(showDecrypt && chkClearKey.Checked);
            lblTestResult.Text = "";
            UpdatePinInfo();
            loadingDetail = false;
        }

        void SyncDetailToDraft(bool keyTouched)
        {
            if (loadingDetail || selectedIndex < 0 || selectedIndex >= customDrafts.Count) return;
            var item = customDrafts[selectedIndex];
            item.Name = txtName.Text;
            item.BaseUrl = txtAddress.Text;
            if (keyTouched)
            {
                item.ApiKeyInput = txtApiKey.Text.Trim();
                if (item.ApiKeyDecryptFailed && chkClearKey.Checked)
                    item.KeyAction = ApiKeyEditAction.Clear;
                else if (item.ApiKeyDecryptFailed)
                    item.KeyAction = item.ApiKeyInput.Length > 0 ? ApiKeyEditAction.Replace : ApiKeyEditAction.KeepCurrent;
                else
                    item.KeyAction = item.ApiKeyInput.Length == 0 ? ApiKeyEditAction.Clear : ApiKeyEditAction.Replace;
            }

            // Refresh list item caption in place without breaking selection.
            string caption = ListDisplayFor(item);
            if (!string.Equals(instanceList.Items[selectedIndex] as string, caption, StringComparison.Ordinal))
            {
                loadingDetail = true;
                instanceList.Items[selectedIndex] = caption;
                loadingDetail = false;
            }
        }

        void AddCustomInstance()
        {
            CancelActiveProbe();
            customDrafts.Add(new CustomInstanceDraft
            {
                Id = "",
                Name = "",
                BaseUrl = "",
                ApiKeyInput = "",
                KeyAction = ApiKeyEditAction.KeepCurrent
            });
            RefreshInstanceList(customDrafts.Count - 1);
            txtAddress.Focus();
        }

        void RemoveSelectedInstance()
        {
            if (selectedIndex < 0 || selectedIndex >= customDrafts.Count) return;
            CancelActiveProbe();
            int nextIdx = selectedIndex;
            customDrafts.RemoveAt(selectedIndex);
            if (nextIdx >= customDrafts.Count) nextIdx = customDrafts.Count - 1;
            RefreshInstanceList(nextIdx);
        }

        void StartProbe(bool afterTrust)
        {
            if (onProbe == null || selectedIndex < 0 || selectedIndex >= customDrafts.Count) return;
            var item = customDrafts[selectedIndex];
            int myProbe = ++probeId;
            lblTestResult.Text = "확인 중…";
            var pin = new TlsPin(item.PinAuthority, item.PinSha256);
            string probeKey = (item.ApiKeyDecryptFailed && chkClearKey.Checked) ? "" : txtApiKey.Text.Trim();
            int probedIdx = selectedIndex;
            onProbe(txtAddress.Text, probeKey, pin, delegate(ConnectionTestResult res)
            {
                if (IsDisposed || myProbe != probeId || probedIdx != selectedIndex) return;
                HandleProbeResult(res, afterTrust);
            });
        }

        void HandleProbeResult(ConnectionTestResult res, bool afterTrust)
        {
            if (res == null || selectedIndex < 0 || selectedIndex >= customDrafts.Count) return;
            if (res.InvalidUrl)
            {
                lblTestResult.Text = res.ValidationError;
                return;
            }
            var s = res.Snapshot;
            if (s != null && s.Problem == Problem.Untrusted && !afterTrust && res.RejectedCert != null && AskTrust(res.RejectedCert))
            {
                StartProbe(true);
                return;
            }
            lblTestResult.Text = Describe(res.Kind, s);
        }

        static string Describe(ServerKind kind, Snapshot s)
        {
            if (s == null) return "연결 실패";
            switch (s.Problem)
            {
                case Problem.None:
                    string what = kind == ServerKind.App ? "Strata 앱" : kind == ServerKind.Cli ? "Strata CLI 서버" : "Strata 서버";
                    string model = s.State == "unloaded" ? (s.HostBusy ? "모델 불러오는 중" : "불러온 모델 없음") : s.Model;
                    return "연결됨 · " + what + (string.IsNullOrEmpty(model) ? "" : " · " + model);
                case Problem.Unauthorized: return "API 키가 필요하거나 틀렸다.";
                case Problem.Untrusted: return "인증서를 신뢰하지 않아 연결하지 않았다.";
                case Problem.ApiOnly: return "LLM API 전용 포트다. 앱 제어 주소나 서빙 주소를 넣는다.";
                case Problem.NotStrata: return "응답은 왔지만 Strata가 아니다.";
                default: return "연결 실패: " + s.Reason;
            }
        }

        void UpdatePinInfo()
        {
            if (selectedIndex < 0 || selectedIndex >= customDrafts.Count) return;
            var item = customDrafts[selectedIndex];
            bool has = !string.IsNullOrEmpty(item.PinSha256);
            string preview = has && item.PinSha256.Length > 23 ? item.PinSha256.Substring(0, 23) + "…" : item.PinSha256;
            lblPinInfo.Text = has ? "직접 신뢰한 인증서: " + item.PinAuthority + " · " + preview : "직접 신뢰한 인증서 없음";
            btnUnpin.Enabled = has;
        }

        bool AskTrust(RejectedCertInfo r)
        {
            var text = new StringBuilder();
            text.AppendLine(r.Authority + "의 인증서를 Windows가 신뢰하지 않는다.");
            text.AppendLine();
            text.AppendLine("문제:");
            text.AppendLine(r.Problems.Length > 0 ? r.Problems : "(Windows가 이유를 알려 주지 않았다)");
            text.AppendLine();
            text.AppendLine("발급 대상: " + r.Subject);
            text.AppendLine("발급자: " + r.Issuer);
            text.AppendLine("유효 기간: " + r.NotBefore.ToString("yyyy-MM-dd") + " ~ " + r.NotAfter.ToString("yyyy-MM-dd"));
            text.AppendLine("SHA-256 지문:");
            text.AppendLine(r.Sha256);
            text.AppendLine();
            text.AppendLine("이 지문이 Strata 서버에 넣은 인증서의 지문과 같은지 확인한 뒤에만 신뢰한다.");
            text.AppendLine("신뢰하면 이 주소에서는 지문이 똑같은 인증서만 받아들이고, 인증서가 바뀌면 다시 묻는다.");
            text.AppendLine();
            text.Append("이 인증서를 신뢰할까?");
            var answer = MessageBox.Show(this, text.ToString(), "인증서 확인", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
            if (answer != DialogResult.Yes) return false;
            customDrafts[selectedIndex].PinAuthority = r.Authority;
            customDrafts[selectedIndex].PinSha256 = r.Sha256;
            UpdatePinInfo();
            return true;
        }

        void SaveAndClose()
        {
            if (onSave == null) { Close(); return; }

            var priorDisabled = new HashSet<string>(initialDraft.DisabledBuiltInIds ?? new List<string>(), StringComparer.Ordinal);
            var disabled = new List<string>();
            for (int i = 0; i < builtInChecks.Count; i++)
            {
                if (builtInChecks[i].Enabled)
                {
                    if (!builtInChecks[i].Checked) disabled.Add(builtInIds[i]);
                }
                else if (priorDisabled.Contains(builtInIds[i]))
                {
                    // Preserve prior disabled state for built-in rows currently overridden by a custom entry.
                    disabled.Add(builtInIds[i]);
                }
            }

            var selectedCards = new string[4];
            for (int i = 0; i < 4; i++)
                selectedCards[i] = CardDefs.All[Math.Max(0, cards[i].SelectedIndex)].Key;

            var draft = new SettingsDraft
            {
                DisabledBuiltInIds = disabled,
                CustomInstances = new List<CustomInstanceDraft>(customDrafts),
                MiniCount = two.Checked ? 2 : 4,
                MiniCards = selectedCards,
                StartWithWindows = chkStartup.Checked
            };

            var res = onSave(draft);
            if (!res.Succeeded)
            {
                lblSaveError.Text = res.Error;
                return;
            }
            if (!string.IsNullOrEmpty(res.Warning))
            {
                MessageBox.Show(this, res.Warning, "StrataTray 설정", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            Close();
        }
    }
}
