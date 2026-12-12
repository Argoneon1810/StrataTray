using System;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using StrataTray.Domain;

namespace StrataTray.UI
{
    enum PostPopupAction
    {
        KeepOpen,
        Reactivate,
        Hide
    }

    // Owns MiniForm's instance-switcher ContextMenuStrip lifecycle, generation guard, and Win32 post-close focus reconciliation.
    sealed class MiniPopupHost : IDisposable
    {
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        readonly Form owner;
        readonly Func<bool> isPinned;
        readonly Action onAutoHide;

        ContextMenuStrip activePopup;
        int popupGeneration;
        bool disposed;

        public MiniPopupHost(Form owner, Func<bool> isPinned, Action onAutoHide)
        {
            this.owner = owner;
            this.isPinned = isPinned ?? delegate { return false; };
            this.onAutoHide = onAutoHide;
        }

        public bool IsOpen { get { return activePopup != null; } }

        public void Show(
            Point anchor,
            int menuWidth,
            InstanceRosterView roster,
            Action<string> onSelectInstance,
            Action onOpenSettings)
        {
            if (disposed || owner == null || owner.IsDisposed) return;

            CloseActivePopup();
            int gen = ++popupGeneration;

            var ui = Ui.Of(owner);
            int clampedWidth = Math.Max(ui.S(200), menuWidth);
            int itemWidth = clampedWidth - 2;
            var popup = DarkMenuFactory.CreateDeckMenu(ui);

            string autoLabel = "자동 추적";
            if (roster != null && roster.Mode == Domain.SelectionMode.Auto && !string.IsNullOrEmpty(roster.SelectedTitle))
                autoLabel += " (" + roster.SelectedTitle + ")";
            bool autoChecked = roster == null || roster.Mode == Domain.SelectionMode.Auto;
            popup.Items.Add(DarkMenuFactory.CreateFixedSingleItem(autoLabel, itemWidth, autoChecked, delegate
            {
                if (onSelectInstance != null) onSelectInstance("auto");
            }, ui));
            popup.Items.Add(DarkMenuFactory.CreateFixedSeparator(itemWidth, ui));

            if (roster != null && roster.IsInitialScanPending)
            {
                var scanning = DarkMenuFactory.CreateFixedSingleItem("서버 탐색 중…", itemWidth, false, null, ui);
                scanning.Enabled = false;
                popup.Items.Add(scanning);
            }
            else if (roster == null || roster.Items == null || roster.Items.Count == 0)
            {
                var empty = DarkMenuFactory.CreateFixedSingleItem("실행 중인 Strata 서버 없음", itemWidth, false, null, ui);
                empty.Enabled = false;
                popup.Items.Add(empty);
                popup.Items.Add(DarkMenuFactory.CreateFixedSingleItem("설정에서 인스턴스 추가…", itemWidth, false, delegate
                {
                    if (activePopup == popup) activePopup = null;
                    if (onOpenSettings != null) onOpenSettings();
                }, ui));
            }
            else
            {
                for (int i = 0; i < roster.Items.Count; i++)
                {
                    var entry = roster.Items[i];
                    string id = entry.Id;
                    popup.Items.Add(DarkMenuFactory.CreateTwoLineItem(entry, itemWidth, delegate
                    {
                        if (onSelectInstance != null) onSelectInstance(id);
                    }, ui));
                }
            }

            DarkMenuFactory.FinalizeDeckMenu(popup, clampedWidth, ui);

            activePopup = popup;
            popup.Closed += delegate(object sender, ToolStripDropDownClosedEventArgs closedArgs)
            {
                if (activePopup == popup) activePopup = null;
                var reason = closedArgs != null ? closedArgs.CloseReason : ToolStripDropDownCloseReason.CloseCalled;

                // Hide immediately on external focus transfer so tray JustAutoHidden timestamps stay accurate.
                if (gen == popupGeneration && !isPinned() && reason == ToolStripDropDownCloseReason.AppFocusChange)
                {
                    if (onAutoHide != null) onAutoHide();
                }

                if (!owner.IsDisposed && owner.IsHandleCreated)
                {
                    try
                    {
                        owner.BeginInvoke((Action)delegate
                        {
                            try { popup.Dispose(); } catch { }
                            if (ShouldReconcile(gen, popupGeneration, activePopup != null))
                                ReconcileFocus(reason);
                        });
                        return;
                    }
                    catch { }
                }
                try { popup.Dispose(); } catch { }
            };

            try
            {
                popup.Show(owner, anchor);
            }
            catch
            {
                if (activePopup == popup) activePopup = null;
                try { popup.Dispose(); } catch { }
                throw;
            }
        }

        // A click the menu cannot see itself (on the chat page). Leaves the focus where the click put it.
        public void CloseByClick()
        {
            if (activePopup != null) activePopup.Close(ToolStripDropDownCloseReason.AppClicked);
        }

        void CloseActivePopup()
        {
            var prev = activePopup;
            activePopup = null;
            if (prev == null) return;
            try { prev.Close(ToolStripDropDownCloseReason.CloseCalled); } catch { }
            try { prev.Dispose(); } catch { }
        }

        void ReconcileFocus(ToolStripDropDownCloseReason reason)
        {
            if (disposed || owner.IsDisposed || !owner.Visible || isPinned()) return;

            IntPtr fg = GetForegroundWindow();
            bool miniIsForeground = owner.IsHandleCreated && fg == owner.Handle;
            bool externalProcessForeground = IsExternalProcessWindow(fg);
            Form active = Form.ActiveForm;
            bool anotherAppFormActive = active != null && active != owner;
            bool cursorInsideMini = owner.Bounds.Contains(Cursor.Position);

            var action = DecidePostPopupAction(
                isPinned(),
                owner.Visible,
                reason,
                miniIsForeground,
                externalProcessForeground,
                anotherAppFormActive,
                cursorInsideMini);

            if (action == PostPopupAction.Hide)
            {
                if (onAutoHide != null) onAutoHide();
            }
            else if (action == PostPopupAction.Reactivate)
            {
                try { owner.Activate(); } catch { }
            }
        }

        static bool IsExternalProcessWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return false;
            try
            {
                uint pid;
                GetWindowThreadProcessId(hwnd, out pid);
                return pid != 0 && pid != (uint)Process.GetCurrentProcess().Id;
            }
            catch { return false; }
        }

        internal static bool ShouldReconcile(int callbackGeneration, int currentGeneration, bool hasActivePopup)
        {
            return callbackGeneration == currentGeneration && !hasActivePopup;
        }

        internal static PostPopupAction DecidePostPopupAction(
            bool pinned,
            bool visible,
            ToolStripDropDownCloseReason reason,
            bool miniIsForeground,
            bool externalProcessForeground,
            bool anotherAppFormActive,
            bool cursorInsideMini)
        {
            if (pinned || !visible) return PostPopupAction.KeepOpen;
            if (reason == ToolStripDropDownCloseReason.AppFocusChange) return PostPopupAction.Hide;
            if (externalProcessForeground || anotherAppFormActive) return PostPopupAction.Hide;

            if (reason == ToolStripDropDownCloseReason.ItemClicked || reason == ToolStripDropDownCloseReason.Keyboard)
                return miniIsForeground ? PostPopupAction.KeepOpen : PostPopupAction.Reactivate;

            if (miniIsForeground) return PostPopupAction.KeepOpen;
            return cursorInsideMini ? PostPopupAction.Reactivate : PostPopupAction.Hide;
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            popupGeneration++;
            CloseActivePopup();
        }
    }
}
