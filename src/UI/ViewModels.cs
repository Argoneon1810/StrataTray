using System.Collections.Generic;
using StrataTray.Domain;

namespace StrataTray.UI
{
    // Pure POCO view models shared between UI and App (no WinForms/Drawing/Infra dependency).
    class MiniViewOptions
    {
        public readonly int MiniCount;
        public readonly string[] MiniCards;
        public readonly bool Pinned;
        public readonly int MiniX;
        public readonly int MiniY;
        public readonly int ChatWidth, ChatHeight;   // unscaled

        public MiniViewOptions(int miniCount, IList<string> miniCards, bool pinned, int miniX, int miniY, int chatWidth = 480, int chatHeight = 720)
        {
            ChatWidth = chatWidth;
            ChatHeight = chatHeight;
            MiniCount = miniCount == 2 ? 2 : 4;
            var copy = new string[4];
            for (int i = 0; i < 4; i++)
            {
                if (miniCards != null && i < miniCards.Count && !string.IsNullOrEmpty(miniCards[i]))
                    copy[i] = miniCards[i];
                else
                    copy[i] = CardKeys.All[i];
            }
            MiniCards = copy;
            Pinned = pinned;
            MiniX = miniX;
            MiniY = miniY;
        }
    }

    enum ApiKeyEditAction
    {
        KeepCurrent,
        Clear,
        Replace
    }

    class CustomInstanceDraft
    {
        public string Id = "";
        public string Name = "";
        public string BaseUrl = "";
        public string ApiKeyInput = "";
        public ApiKeyEditAction KeyAction = ApiKeyEditAction.KeepCurrent;
        public bool ApiKeyDecryptFailed;
        public bool HasSavedKey;
        public string PinAuthority = "";
        public string PinSha256 = "";
    }

    class BuiltInDiagnosticItem
    {
        public string Id = "";
        public string Name = "";
        public string BaseUrl = "";
        public bool Enabled = true;
        public bool OverriddenByCustom;
        public string StatusText = "";
    }

    class InstanceMenuItemView
    {
        public string Id = "";
        public string DisplayText = "";
        public string Title = "";
        public string Subtitle = "";
        public string StatusBadge = "";
        public string StateKey = "idle";
        public bool IsSelected;
        public bool IsAlive;
        public bool IsOfflinePinned;
    }

    class InstanceRosterView
    {
        public SelectionMode Mode = SelectionMode.Auto;
        public string SelectedInstanceId = "";
        public string SelectedBaseUrl = "";
        public string SelectedTitle = "";
        public bool SelectedIsAlive;
        public bool SelectedIsPinnedOffline;
        public bool IsInitialScanPending;
        public bool HasAnyAlive;
        public string MismatchNotice = "";
        public string TooltipText = "Strata";
        public List<InstanceMenuItemView> Items = new List<InstanceMenuItemView>();
    }

    // Who the chat is with, shown in the header while the chat tab is open.
    class ChatHeaderView
    {
        public string InstanceId = "";      // "" while the chat is bound to nobody
        public string Title = "";
        public string StateKey = "unloaded";
        public string Headline = "";
        public string Band = "";
        public StrataTray.UI.Chat.ChatAction BandAction;
        public bool IsAlive;
        public bool NewAnswer;
    }

    class SettingsDraft
    {
        // v2 multi-instance fields.
        public List<string> DisabledBuiltInIds = new List<string>();
        public List<CustomInstanceDraft> CustomInstances = new List<CustomInstanceDraft>();
        public List<BuiltInDiagnosticItem> BuiltInDiagnostics = new List<BuiltInDiagnosticItem>();

        // Layout & startup fields.
        public int MiniCount = 4;
        public string[] MiniCards = { "speed", "gpu", "vram", "context" };
        public bool StartWithWindows;
    }

    class ConnectionTestResult
    {
        public bool InvalidUrl;
        public string ValidationError = "";
        public ServerKind Kind = ServerKind.Unknown;
        public Snapshot Snapshot;
        public RejectedCertInfo RejectedCert;
    }

    class SaveResult
    {
        public readonly bool Succeeded;
        public readonly string Error;
        public readonly string Warning;

        public SaveResult(bool succeeded, string error, string warning)
        {
            Succeeded = succeeded;
            Error = error ?? "";
            Warning = warning ?? "";
        }

        public static SaveResult Ok(string warning = "")
        {
            return new SaveResult(true, "", warning);
        }

        public static SaveResult Fail(string error)
        {
            return new SaveResult(false, error, "");
        }
    }
}
