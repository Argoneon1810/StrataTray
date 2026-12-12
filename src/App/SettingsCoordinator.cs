using System;
using System.Collections.Generic;
using StrataTray.Domain;
using StrataTray.Infra;
using StrataTray.UI;

namespace StrataTray.App
{
    class SettingsSaveOutcome
    {
        public readonly Settings Committed;
        public readonly MiniViewOptions ViewOptions;
        public readonly SaveResult UiResult;

        SettingsSaveOutcome(Settings committed, MiniViewOptions viewOptions, SaveResult uiResult)
        {
            Committed = committed;
            ViewOptions = viewOptions;
            UiResult = uiResult;
        }

        public static SettingsSaveOutcome Ok(Settings committed, MiniViewOptions viewOptions, string warning)
        {
            return new SettingsSaveOutcome(committed, viewOptions, SaveResult.Ok(warning));
        }

        public static SettingsSaveOutcome Fail(string error)
        {
            return new SettingsSaveOutcome(null, null, SaveResult.Fail(error));
        }
    }

    // Stateless use-case service: v2 draft creation, latest-Settings candidate copy, atomic save, non-blocking startup registry.
    class SettingsCoordinator
    {
        readonly StartupRegistry startupRegistry;

        public SettingsCoordinator(StartupRegistry startupRegistry)
        {
            this.startupRegistry = startupRegistry;
        }

        public static MiniViewOptions BuildViewOptions(Settings s)
        {
            return new MiniViewOptions(s.MiniCount, s.MiniCards, s.Pinned, s.MiniX, s.MiniY, s.ChatWidth, s.ChatHeight);
        }

        public SettingsDraft CreateDraft(Settings current, InstanceRoster roster = null)
        {
            var s = current ?? Settings.CreateDefault();
            var cards = new string[4];
            for (int i = 0; i < 4; i++)
            {
                if (s.MiniCards != null && i < s.MiniCards.Count && !string.IsNullOrEmpty(s.MiniCards[i]))
                    cards[i] = s.MiniCards[i];
                else
                    cards[i] = CardKeys.All[i];
            }

            bool startEnabled = false;
            try { if (startupRegistry != null) startEnabled = startupRegistry.IsEnabled; } catch { }

            var disabledSet = new HashSet<string>(s.DisabledBuiltInIds ?? new List<string>(), StringComparer.Ordinal);
            var effective = s.BuildEffectiveInstances();

            var diagnostics = new List<BuiltInDiagnosticItem>(BuiltInInstances.All.Length);
            for (int i = 0; i < BuiltInInstances.All.Length; i++)
            {
                var bi = BuiltInInstances.All[i];
                bool overridden = effective.OverriddenBuiltInIds.Contains(bi.Id);
                bool enabled = !disabledSet.Contains(bi.Id);
                InstanceStateSummary summary = null;
                if (roster != null && roster.ById != null)
                    roster.ById.TryGetValue(bi.Id, out summary);
                diagnostics.Add(new BuiltInDiagnosticItem
                {
                    Id = bi.Id,
                    Name = bi.Name,
                    BaseUrl = bi.BaseUrl,
                    Enabled = enabled,
                    OverriddenByCustom = overridden,
                    StatusText = InstanceFormatter.FormatBuiltInDiagnostic(enabled, overridden, summary)
                });
            }

            var customDrafts = new List<CustomInstanceDraft>();
            if (s.CustomInstances != null)
            {
                for (int i = 0; i < s.CustomInstances.Count; i++)
                {
                    var e = s.CustomInstances[i];
                    if (e == null) continue;
                    customDrafts.Add(new CustomInstanceDraft
                    {
                        Id = e.Id ?? "",
                        Name = e.Name ?? "",
                        BaseUrl = e.BaseUrl ?? "",
                        ApiKeyInput = e.ApiKeyDecryptFailed ? "" : e.ApiKey,
                        KeyAction = ApiKeyEditAction.KeepCurrent,
                        ApiKeyDecryptFailed = e.ApiKeyDecryptFailed,
                        HasSavedKey = !string.IsNullOrEmpty(e.ApiKeyProtected),
                        PinAuthority = e.PinnedAuthority ?? "",
                        PinSha256 = e.PinnedSha256 ?? ""
                    });
                }
            }

            return new SettingsDraft
            {
                DisabledBuiltInIds = new List<string>(disabledSet),
                CustomInstances = customDrafts,
                BuiltInDiagnostics = diagnostics,
                MiniCount = s.MiniCount == 2 ? 2 : 4,
                MiniCards = cards,
                StartWithWindows = startEnabled
            };
        }

        // The instances a draft would leave, without saving it. An entry that is new has no ID yet and needs none here.
        public static EffectiveInstanceSet Preview(SettingsDraft draft)
        {
            var custom = new List<InstanceDescriptor>();
            foreach (var c in draft.CustomInstances ?? new List<CustomInstanceDraft>())
                if (c != null) custom.Add(new InstanceDescriptor((c.Id ?? "").Trim(), InstanceOrigin.Custom, c.Name, new ConnectionTarget(ConnectionTarget.NormalizeBase(c.BaseUrl), "")));
            return EffectiveInstances.Compose(draft.DisabledBuiltInIds, custom);
        }

        // Always clones from the latest current Settings at save time so non-modal layout changes are preserved.
        public SettingsSaveOutcome SaveSettings(Settings current, SettingsDraft draft, string filePath = null)
        {
            if (current == null) return SettingsSaveOutcome.Fail("현재 설정이 비어 있다.");
            if (draft == null) return SettingsSaveOutcome.Fail("저장할 초안이 비어 있다.");

            var candidate = current.Clone();

            // 1. Validate & copy DisabledBuiltInIds.
            var nextDisabled = new List<string>();
            var seenDisabled = new HashSet<string>(StringComparer.Ordinal);
            if (draft.DisabledBuiltInIds != null)
            {
                for (int i = 0; i < draft.DisabledBuiltInIds.Count; i++)
                {
                    string id = draft.DisabledBuiltInIds[i];
                    if (BuiltInInstances.IsBuiltInId(id) && seenDisabled.Add(id))
                        nextDisabled.Add(id);
                }
            }
            candidate.DisabledBuiltInIds = nextDisabled;

            // 2. Index existing custom entries by Id to preserve DPAPI ciphertexts on KeepCurrent.
            var existingById = new Dictionary<string, CustomInstanceEntry>(StringComparer.Ordinal);
            if (candidate.CustomInstances != null)
            {
                for (int i = 0; i < candidate.CustomInstances.Count; i++)
                {
                    var e = candidate.CustomInstances[i];
                    if (e != null && !string.IsNullOrEmpty(e.Id)) existingById[e.Id] = e;
                }
            }

            // 3. Validate custom instances: strict non-empty URL (zero exceptions) and no duplicate CanonicalKey.
            var nextCustom = new List<CustomInstanceEntry>();
            var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenIds = new HashSet<string>(StringComparer.Ordinal);

            if (draft.CustomInstances != null)
            {
                for (int i = 0; i < draft.CustomInstances.Count; i++)
                {
                    var item = draft.CustomInstances[i];
                    if (item == null) continue;

                    string normUrl = ConnectionTarget.NormalizeBase(item.BaseUrl);
                    if (normUrl.Length == 0)
                        return SettingsSaveOutcome.Fail("인스턴스 주소 형식이 올바르지 않다: " + (string.IsNullOrEmpty(item.Name) ? "(이름 없음)" : item.Name));

                    string key = ConnectionTarget.CanonicalKey(normUrl);
                    if (!seenKeys.Add(key))
                        return SettingsSaveOutcome.Fail("중복된 인스턴스 주소가 있다: " + normUrl);

                    string id = (item.Id ?? "").Trim();
                    if (id.Length == 0 || !seenIds.Add(id))
                    {
                        do { id = CustomInstanceEntry.GenerateId(); } while (!seenIds.Add(id));
                    }

                    CustomInstanceEntry existing;
                    CustomInstanceEntry entry = existingById.TryGetValue(id, out existing)
                        ? existing.Clone()
                        : new CustomInstanceEntry { Id = id };

                    entry.Id = id;
                    entry.Name = (item.Name ?? "").Trim();
                    if (entry.Name.Length == 0) entry.Name = ConnectionTarget.AuthorityOf(normUrl);
                    entry.BaseUrl = normUrl;
                    entry.PinnedAuthority = (item.PinAuthority ?? "").Trim();
                    entry.PinnedSha256 = (item.PinSha256 ?? "").Trim();

                    try
                    {
                        if (item.KeyAction == ApiKeyEditAction.Clear)
                            entry.ClearApiKey();
                        else if (item.KeyAction == ApiKeyEditAction.Replace)
                            entry.ApiKey = (item.ApiKeyInput ?? "").Trim();
                        // KeepCurrent leaves entry.ApiKeyProtected / RawEncryptedApiKey untouched.
                    }
                    catch (Exception e)
                    {
                        return SettingsSaveOutcome.Fail("API 키 암호화 실패: " + e.Message);
                    }

                    nextCustom.Add(entry);
                }
            }
            candidate.CustomInstances = nextCustom;

            // 4. Copy layout preferences.
            candidate.MiniCount = draft.MiniCount == 2 ? 2 : 4;
            var nextCards = new List<string>(4);
            for (int i = 0; i < 4; i++)
            {
                string key = draft.MiniCards != null && i < draft.MiniCards.Length && !string.IsNullOrEmpty(draft.MiniCards[i])
                    ? draft.MiniCards[i]
                    : CardKeys.All[i];
                nextCards.Add(key);
            }
            candidate.MiniCards = nextCards;

            // 5. Dangling Pin check: if current Pinned ID was deleted, disabled, or overridden, fall back to Auto.
            var effective = candidate.BuildEffectiveInstances();
            if (candidate.GetSelectionMode() == SelectionMode.Pinned && !effective.ContainsId(candidate.SelectedInstanceId))
            {
                candidate.SelectionMode = "Auto";
                candidate.SelectedInstanceId = "";
            }

            // 6. Atomic save.
            try
            {
                if (string.IsNullOrEmpty(filePath)) candidate.Save();
                else candidate.Save(filePath);
            }
            catch (Exception e)
            {
                return SettingsSaveOutcome.Fail("저장 실패: " + e.Message);
            }

            // 7. Non-blocking Windows startup registry update.
            string warning = "";
            if (startupRegistry != null)
            {
                try
                {
                    startupRegistry.SetEnabled(draft.StartWithWindows);
                }
                catch (Exception e)
                {
                    warning = "설정은 저장됐지만 Windows 자동 실행 등록을 바꾸지 못했다: " + e.Message;
                }
            }

            return SettingsSaveOutcome.Ok(candidate, BuildViewOptions(candidate), warning);
        }
    }
}
