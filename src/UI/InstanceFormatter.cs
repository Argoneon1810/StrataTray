using System;
using System.Collections.Generic;
using StrataTray.Domain;
using StrataTray.Shared;

namespace StrataTray.UI
{
    // Single formatter for 3-axis instance status text, mismatch banner, 63-char tray tooltip, and built-in diagnostics.
    static class InstanceFormatter
    {
        static string FormatLocation(InstanceDescriptor d)
        {
            if (d == null) return "";
            string host = d.HostLabel ?? "";
            int port = ConnectionTarget.PortOf(d.BaseUrl);
            return port > 0 ? host + ":" + port : host;
        }

        public static string FormatMenuItem(InstanceStateSummary s)
        {
            if (s == null || s.Descriptor == null) return "";
            string name = s.Descriptor.Name ?? "";
            string location = FormatLocation(s.Descriptor);
            bool sameLoc = string.Equals(name, location, StringComparison.OrdinalIgnoreCase);
            string head = (sameLoc || string.IsNullOrEmpty(location)) ? name : name + " (" + location + ")";
            return head + " — " + FormatStatusSummary(s);
        }

        public static string FormatSubtitle(InstanceStateSummary s)
        {
            if (s == null || s.Descriptor == null) return "";
            string name = s.Descriptor.Name ?? "";
            string location = FormatLocation(s.Descriptor);
            bool sameLoc = string.Equals(name, location, StringComparison.OrdinalIgnoreCase);
            string model = (s.IsAlive && s.Snapshot != null && !string.IsNullOrEmpty(s.Snapshot.Model))
                ? s.Snapshot.Model : "";

            if (!sameLoc && !string.IsNullOrEmpty(location) && !string.IsNullOrEmpty(model))
                return location + " · " + model;
            if (!sameLoc && !string.IsNullOrEmpty(location))
                return location;
            if (!string.IsNullOrEmpty(model))
                return model;
            if (!s.IsAlive || s.Availability == ModelAvailability.Offline)
                return "연결되지 않음";
            if (s.Availability == ModelAvailability.Unloaded)
                return "모델 미로드";
            if (s.Availability == ModelAvailability.Error)
                return "서버 오류";
            return "";
        }

        public static string FormatStatusBadge(InstanceStateSummary s)
        {
            if (s == null || !s.IsAlive || s.Availability == ModelAvailability.Offline) return "오프라인";
            if (s.Availability == ModelAvailability.Error) return "오류";
            if (s.Availability == ModelAvailability.Unloaded) return "미로드";
            if (s.Availability == ModelAvailability.Loading) return "로딩 중";
            if (s.Readiness == ResponseReadiness.Busy) return FormatBusyLabel(s.Snapshot);
            if (s.Readiness == ResponseReadiness.Ready) return "대기";
            return "확인 불가";
        }

        public static string FormatStateKey(InstanceStateSummary s)
        {
            if (s == null || !s.IsAlive || s.Availability == ModelAvailability.Offline || s.Availability == ModelAvailability.Error)
                return "error";
            if (s.Availability == ModelAvailability.Unloaded)
                return "unloaded";
            if (s.Snapshot != null && !string.IsNullOrEmpty(s.Snapshot.IconState))
                return s.Snapshot.IconState;
            return "idle";
        }

        public static string FormatStatusSummary(InstanceStateSummary s)
        {
            if (s == null || !s.IsAlive || s.Availability == ModelAvailability.Offline)
                return "오프라인";
            if (s.Availability == ModelAvailability.Error)
                return "오류";
            if (s.Availability == ModelAvailability.Unloaded)
                return "미로드";

            string model = s.Snapshot != null && !string.IsNullOrEmpty(s.Snapshot.Model) ? s.Snapshot.Model : "";
            string prefix = model.Length > 0 ? model + " · " : "";

            if (s.Availability == ModelAvailability.Loading)
                return prefix + "로딩 중";

            // Loaded.
            if (s.Readiness == ResponseReadiness.Ready)
                return prefix + "대기";
            if (s.Readiness == ResponseReadiness.Busy)
                return prefix + FormatBusyLabel(s.Snapshot);
            return prefix + "상태 확인 불가";
        }

        static string FormatBusyLabel(Snapshot snap)
        {
            if (snap == null) return "작업 중";
            if (snap.Queued > 0 || snap.State == "queued")
                return snap.Queued > 0 ? "대기열 " + snap.Queued : "대기열";
            if (snap.State == "generating") return "생성 중";
            if (snap.State == "reading") return "프롬프트 읽는 중";
            return "작업 중";
        }

        static string FormatShortActivity(InstanceStateSummary s)
        {
            if (s == null) return "";
            if (s.Availability == ModelAvailability.Loading) return "로딩 중";
            if (s.Readiness == ResponseReadiness.Busy) return FormatBusyLabel(s.Snapshot);
            if (s.Readiness == ResponseReadiness.Ready) return "대기";
            return FormatStatusSummary(s);
        }

        public static string FormatMismatchNotice(InstanceRoster roster)
        {
            if (roster == null || roster.Mode != SelectionMode.Pinned || roster.OtherUsableInstances.Count == 0)
                return "";
            var first = roster.OtherUsableInstances[0];
            string extra = roster.OtherUsableInstances.Count > 1
                ? " +" + (roster.OtherUsableInstances.Count - 1)
                : "";
            return "다른 서버 활성: " + first.Descriptor.Name + " (" + FormatShortActivity(first) + ")" + extra + " ▾";
        }

        public static string FormatTooltip(InstanceRoster roster, Snapshot currentSnap)
        {
            // The icon is the selected server's: who, then what it does, then (pinned) who else could be used.
            if (roster != null && roster.IsInitialScanPending) return "Strata\n서버 탐색 중…";
            if (currentSnap == null) return "Strata\n실행 중인 서버 없음";

            string status = currentSnap.Headline ?? "";
            if (currentSnap.State == "generating")
                status += " · " + Fmt.N(currentSnap.DecodeNow, 1) + " t/s";
            string name = roster != null && roster.Selected != null ? roster.Selected.Descriptor.Name : "";
            if (name.Length == 0) name = "Strata";
            string other = roster != null && roster.Mode == SelectionMode.Pinned && roster.OtherUsableInstances.Count > 0
                ? roster.OtherUsableInstances[0].Descriptor.Name
                : "";

            // Windows shows 63 characters. What it does is kept whole; names give way, the other server's first.
            const string otherShort = "\n다른 서버 활성", otherLabel = otherShort + ": ";
            status = Shorten(status, TooltipLimit - 1 - MinName);
            int room = TooltipLimit - 1 - status.Length;
            string otherLine = "";
            if (other.Length > 0)
            {
                int left = room - otherLabel.Length - Math.Min(name.Length, MinOwnName);
                if (left >= Math.Min(other.Length, MinName)) otherLine = otherLabel + Shorten(other, left);
                else if (room - otherShort.Length >= Math.Min(name.Length, MinName)) otherLine = otherShort;
            }
            return Shorten(name, room - otherLine.Length) + "\n" + status + otherLine;
        }

        const int TooltipLimit = 63, MinName = 4, MinOwnName = 14;

        static string Shorten(string s, int max)
        {
            if (s.Length <= max) return s;
            int cut = Math.Max(0, max - 1);
            if (cut > 0 && char.IsHighSurrogate(s[cut - 1])) cut--;
            return s.Substring(0, cut) + "…";
        }

        public static string FormatBuiltInDiagnostic(bool enabled, bool overriddenByCustom, InstanceStateSummary summary)
        {
            if (overriddenByCustom) return "사용자 항목으로 대체됨";
            if (!enabled) return "비활성화됨";
            if (summary == null) return "탐색 대기 중";
            if (summary.IsAlive) return summary.Kind + " 연결됨 (" + FormatStatusSummary(summary) + ")";
            if (summary.AuthRejected) return "인증 필요(401) 또는 비-Strata";
            if (summary.Snapshot != null && summary.Snapshot.Problem == Problem.NotStrata) return "비-Strata 서버 감지";
            return "응답 없음";
        }

        public static InstanceRosterView BuildRosterView(InstanceRoster roster, Snapshot currentSnap)
        {
            var view = new InstanceRosterView();
            if (roster == null)
            {
                view.TooltipText = FormatTooltip(null, currentSnap);
                return view;
            }

            view.Mode = roster.Mode;
            view.SelectedInstanceId = roster.SelectedInstanceId;
            view.IsInitialScanPending = roster.IsInitialScanPending;
            view.HasAnyAlive = roster.AliveInstances.Count > 0;
            view.MismatchNotice = FormatMismatchNotice(roster);
            view.TooltipText = FormatTooltip(roster, currentSnap);

            if (roster.Selected != null)
            {
                view.SelectedBaseUrl = roster.Selected.Descriptor.BaseUrl;
                view.SelectedTitle = roster.Selected.Descriptor.Name;
                view.SelectedIsAlive = roster.Selected.IsAlive;
                view.SelectedIsPinnedOffline = roster.Mode == SelectionMode.Pinned && !roster.Selected.IsAlive;
            }

            var items = new List<InstanceMenuItemView>();
            bool addedSelected = false;
            for (int i = 0; i < roster.AliveInstances.Count; i++)
            {
                var s = roster.AliveInstances[i];
                bool isSel = s.Descriptor.Id == roster.SelectedInstanceId;
                if (isSel) addedSelected = true;
                items.Add(BuildMenuItemView(s, isSel, true, false));
            }

            // Include Pinned offline instance so user can always see and recognize what is pinned.
            if (roster.Mode == SelectionMode.Pinned && roster.Selected != null && !addedSelected)
            {
                items.Insert(0, BuildMenuItemView(roster.Selected, true, false, true));
            }

            view.Items = items;
            return view;
        }

        static InstanceMenuItemView BuildMenuItemView(InstanceStateSummary s, bool isSelected, bool isAlive, bool isOfflinePinned)
        {
            return new InstanceMenuItemView
            {
                Id = s.Descriptor.Id,
                DisplayText = FormatMenuItem(s),
                Title = s.Descriptor.Name ?? "",
                Subtitle = FormatSubtitle(s),
                StatusBadge = FormatStatusBadge(s),
                StateKey = FormatStateKey(s),
                IsSelected = isSelected,
                IsAlive = isAlive,
                IsOfflinePinned = isOfflinePinned
            };
        }
    }
}
