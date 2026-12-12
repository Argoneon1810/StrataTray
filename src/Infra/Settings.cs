using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;
using StrataTray.Domain;

namespace StrataTray.Infra
{
    class CustomInstanceEntry
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string BaseUrl { get; set; }
        public string ApiKeyProtected { get; set; }
        public string PinnedAuthority { get; set; }
        public string PinnedSha256 { get; set; }

        // Per-instance ciphertext preservation when DPAPI decryption fails on another PC/account.
        [ScriptIgnore]
        public string RawEncryptedApiKey { get; internal set; }

        [ScriptIgnore]
        public bool ApiKeyDecryptFailed { get; internal set; }

        public CustomInstanceEntry()
        {
            Id = "";
            Name = "";
            BaseUrl = "";
            ApiKeyProtected = "";
            PinnedAuthority = "";
            PinnedSha256 = "";
        }

        public static string GenerateId()
        {
            return "custom:" + Guid.NewGuid().ToString("N").Substring(0, 8);
        }

        [ScriptIgnore]
        public string ApiKey
        {
            get
            {
                if (ApiKeyDecryptFailed || string.IsNullOrEmpty(ApiKeyProtected)) return "";
                try
                {
                    var raw = ProtectedData.Unprotect(Convert.FromBase64String(ApiKeyProtected), null, DataProtectionScope.CurrentUser);
                    return Encoding.UTF8.GetString(raw);
                }
                catch
                {
                    RawEncryptedApiKey = ApiKeyProtected;
                    ApiKeyDecryptFailed = true;
                    return "";
                }
            }
            set
            {
                ApiKeyDecryptFailed = false;
                RawEncryptedApiKey = null;
                ApiKeyProtected = string.IsNullOrEmpty(value)
                    ? ""
                    : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser));
            }
        }

        public void ClearApiKey()
        {
            ApiKey = "";
        }

        internal void ValidateCiphertext()
        {
            if (string.IsNullOrEmpty(ApiKeyProtected))
            {
                ApiKeyDecryptFailed = false;
                RawEncryptedApiKey = null;
                return;
            }
            try
            {
                ProtectedData.Unprotect(Convert.FromBase64String(ApiKeyProtected), null, DataProtectionScope.CurrentUser);
                ApiKeyDecryptFailed = false;
                RawEncryptedApiKey = null;
            }
            catch
            {
                RawEncryptedApiKey = ApiKeyProtected;
                ApiKeyDecryptFailed = true;
            }
        }

        internal void PrepareForSave()
        {
            if (ApiKeyDecryptFailed && !string.IsNullOrEmpty(RawEncryptedApiKey))
                ApiKeyProtected = RawEncryptedApiKey;
        }

        public CustomInstanceEntry Clone()
        {
            return new CustomInstanceEntry
            {
                Id = Id ?? "",
                Name = Name ?? "",
                BaseUrl = BaseUrl ?? "",
                ApiKeyProtected = ApiKeyProtected ?? "",
                PinnedAuthority = PinnedAuthority ?? "",
                PinnedSha256 = PinnedSha256 ?? "",
                RawEncryptedApiKey = RawEncryptedApiKey,
                ApiKeyDecryptFailed = ApiKeyDecryptFailed
            };
        }

        public InstanceDescriptor ToDescriptor()
        {
            var target = new ConnectionTarget(BaseUrl ?? "", ApiKey, new TlsPin(PinnedAuthority, PinnedSha256));
            return new InstanceDescriptor(Id ?? "", InstanceOrigin.Custom, Name ?? "", target);
        }
    }

    class Settings
    {
        // Schema v2 fields.
        public int SchemaVersion { get; set; }
        public string SelectionMode { get; set; }
        public string SelectedInstanceId { get; set; }
        public List<string> DisabledBuiltInIds { get; set; }
        public List<CustomInstanceEntry> CustomInstances { get; set; }

        // Legacy v1 top-level fields: read only during v1 -> v2 migration, always cleared on v2 Save().
        public string BaseUrl { get; set; }
        public string ApiKeyProtected { get; set; }
        public string PinnedAuthority { get; set; }
        public string PinnedSha256 { get; set; }

        // Layout fields (preserved across v1 and v2).
        public int MiniCount { get; set; }
        public List<string> MiniCards { get; set; }
        public bool Pinned { get; set; }
        public int MiniX { get; set; }
        public int MiniY { get; set; }
        public int FullWidth { get; set; }
        public int FullHeight { get; set; }
        public int ChatWidth { get; set; }      // unscaled, like every size in the mini window
        public int ChatHeight { get; set; }

        [ScriptIgnore]
        public bool HasIncompleteMigratedEntry { get; private set; }

        [ScriptIgnore]
        public bool HasAnyDecryptFailure
        {
            get
            {
                if (CustomInstances == null) return false;
                for (int i = 0; i < CustomInstances.Count; i++)
                    if (CustomInstances[i] != null && CustomInstances[i].ApiKeyDecryptFailed) return true;
                return false;
            }
        }

        // Parameterless constructor strictly for JavaScriptSerializer deserialization:
        // keeps SchemaVersion = 0 and BaseUrl = "" so v1 JSON without SchemaVersion triggers v1 -> v2 migration.
        public Settings()
        {
            SchemaVersion = 0;
            SelectionMode = "Auto";
            SelectedInstanceId = "";
            DisabledBuiltInIds = new List<string>();
            CustomInstances = new List<CustomInstanceEntry>();
            BaseUrl = "";
            ApiKeyProtected = "";
            PinnedAuthority = "";
            PinnedSha256 = "";
            MiniCount = 4;
            MiniCards = new List<string>(CardKeys.Default);
            MiniX = -1;
            MiniY = -1;
            FullWidth = 620;
            FullHeight = 1100;
            ChatWidth = 480;
            ChatHeight = 720;
        }

        public static Settings CreateDefault()
        {
            var s = new Settings();
            s.SchemaVersion = 2;
            s.SelectionMode = "Auto";
            s.SelectedInstanceId = "";
            return s;
        }

        static string Dir { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "StrataTray"); } }
        public static string DefaultFilePath { get { return Path.Combine(Dir, "settings.json"); } }
        public static bool Exists { get { return File.Exists(DefaultFilePath); } }

        public Domain.SelectionMode GetSelectionMode()
        {
            return string.Equals(SelectionMode, "Pinned", StringComparison.OrdinalIgnoreCase)
                ? Domain.SelectionMode.Pinned
                : Domain.SelectionMode.Auto;
        }

        public EffectiveInstanceSet BuildEffectiveInstances()
        {
            var custom = new List<InstanceDescriptor>();
            if (CustomInstances != null)
            {
                for (int i = 0; i < CustomInstances.Count; i++)
                    if (CustomInstances[i] != null) custom.Add(CustomInstances[i].ToDescriptor());
            }
            return EffectiveInstances.Compose(DisabledBuiltInIds, custom);
        }

        public Settings Clone()
        {
            var copy = CreateDefault();
            copy.SchemaVersion = SchemaVersion >= 2 ? SchemaVersion : 2;
            copy.SelectionMode = SelectionMode ?? "Auto";
            copy.SelectedInstanceId = SelectedInstanceId ?? "";
            copy.DisabledBuiltInIds = DisabledBuiltInIds != null ? new List<string>(DisabledBuiltInIds) : new List<string>();
            copy.CustomInstances = new List<CustomInstanceEntry>();
            if (CustomInstances != null)
            {
                for (int i = 0; i < CustomInstances.Count; i++)
                    if (CustomInstances[i] != null) copy.CustomInstances.Add(CustomInstances[i].Clone());
            }
            copy.MiniCount = MiniCount;
            copy.MiniCards = MiniCards != null ? new List<string>(MiniCards) : new List<string>(CardKeys.Default);
            copy.Pinned = Pinned;
            copy.MiniX = MiniX;
            copy.MiniY = MiniY;
            copy.FullWidth = FullWidth;
            copy.FullHeight = FullHeight;
            copy.ChatWidth = ChatWidth;
            copy.ChatHeight = ChatHeight;
            copy.HasIncompleteMigratedEntry = HasIncompleteMigratedEntry;
            return copy;
        }

        public static Settings Load()
        {
            return Load(DefaultFilePath);
        }

        public static Settings Load(string filePath)
        {
            try
            {
                return LoadStrict(filePath) ?? CreateDefault();
            }
            catch
            {
                return CreateDefault();
            }
        }

        // Strict loader for AppBuilder startup and .bak pre-validation:
        // returns null when file is missing; throws InvalidDataException on 0-byte/"null"/malformed JSON;
        // lets I/O errors (locked/denied) propagate directly.
        public static Settings LoadStrict(string filePath)
        {
            if (!File.Exists(filePath)) return null;
            string text = File.ReadAllText(filePath, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(text))
                throw new InvalidDataException("설정 파일이 비어 있다.");

            Settings s;
            try
            {
                s = new JavaScriptSerializer().Deserialize<Settings>(text);
            }
            catch (Exception e)
            {
                throw new InvalidDataException("설정 JSON 파싱 실패: " + e.Message, e);
            }
            if (s == null)
                throw new InvalidDataException("설정 파일 내용이 null이다.");

            NormalizeLoaded(s);
            return s;
        }

        internal static void NormalizeLoaded(Settings s)
        {
            if (s.MiniCards == null) s.MiniCards = new List<string>();
            while (s.MiniCards.Count < 4) s.MiniCards.Add(CardKeys.All[s.MiniCards.Count]);
            if (s.MiniCount != 2) s.MiniCount = 4;
            if (s.DisabledBuiltInIds == null) s.DisabledBuiltInIds = new List<string>();
            if (s.CustomInstances == null) s.CustomInstances = new List<CustomInstanceEntry>();

            // v1 -> v2 lossless automatic migration.
            if (s.SchemaVersion < 2)
            {
                string normUrl = ConnectionTarget.NormalizeBase(s.BaseUrl);
                string oldCipher = (s.ApiKeyProtected ?? "").Trim();
                string oldPinAuth = (s.PinnedAuthority ?? "").Trim();
                string oldPinSha = (s.PinnedSha256 ?? "").Trim();
                bool hasKeyOrPin = oldCipher.Length > 0 || oldPinSha.Length > 0;
                string key = ConnectionTarget.CanonicalKey(normUrl);
                bool isBuiltIn = normUrl.Length == 0
                    || key == BuiltInInstances.App.CanonicalKey
                    || key == BuiltInInstances.Launch.CanonicalKey
                    || key == BuiltInInstances.Serve.CanonicalKey;

                if (isBuiltIn && !hasKeyOrPin)
                {
                    // Case A: default built-in URL with no key/pin -> Auto mode, no duplicate custom entry.
                    s.SelectionMode = "Auto";
                    s.SelectedInstanceId = "";
                }
                else
                {
                    // Case B: custom URL or key/pin present -> promote to custom:migrated.
                    var migrated = new CustomInstanceEntry
                    {
                        Id = "custom:migrated",
                        Name = normUrl.Length > 0 ? ConnectionTarget.AuthorityOf(normUrl) : "(이전된 키 — 주소 입력 필요)",
                        BaseUrl = normUrl,
                        ApiKeyProtected = oldCipher,
                        PinnedAuthority = oldPinAuth,
                        PinnedSha256 = oldPinSha
                    };
                    migrated.ValidateCiphertext();
                    s.CustomInstances.Add(migrated);

                    if (normUrl.Length > 0)
                    {
                        s.SelectionMode = "Pinned";
                        s.SelectedInstanceId = "custom:migrated";
                    }
                    else
                    {
                        s.SelectionMode = "Auto";
                        s.SelectedInstanceId = "";
                    }
                }

                s.BaseUrl = "";
                s.ApiKeyProtected = "";
                s.PinnedAuthority = "";
                s.PinnedSha256 = "";
                s.SchemaVersion = 2;
            }

            // Common v1 & v2 normalization.
            var cleanDisabled = new List<string>();
            var seenDisabled = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < s.DisabledBuiltInIds.Count; i++)
            {
                string id = s.DisabledBuiltInIds[i];
                if (BuiltInInstances.IsBuiltInId(id) && seenDisabled.Add(id))
                    cleanDisabled.Add(id);
            }
            s.DisabledBuiltInIds = cleanDisabled;

            bool hasIncomplete = false;
            var cleanCustom = new List<CustomInstanceEntry>();
            for (int i = 0; i < s.CustomInstances.Count; i++)
            {
                var entry = s.CustomInstances[i];
                if (entry == null) continue;
                if (string.IsNullOrEmpty(entry.Id)) entry.Id = CustomInstanceEntry.GenerateId();
                entry.Name = entry.Name ?? "";
                entry.ApiKeyProtected = (entry.ApiKeyProtected ?? "").Trim();
                entry.PinnedAuthority = (entry.PinnedAuthority ?? "").Trim();
                entry.PinnedSha256 = (entry.PinnedSha256 ?? "").Trim();
                entry.BaseUrl = ConnectionTarget.NormalizeBase(entry.BaseUrl);
                if (entry.BaseUrl.Length == 0) hasIncomplete = true;
                entry.ValidateCiphertext();
                cleanCustom.Add(entry);
            }
            s.CustomInstances = cleanCustom;
            s.HasIncompleteMigratedEntry = hasIncomplete;

            // Normalize SelectionMode and guard against Dangling Pin.
            if (string.Equals(s.SelectionMode, "Pinned", StringComparison.OrdinalIgnoreCase))
            {
                s.SelectionMode = "Pinned";
                var effective = s.BuildEffectiveInstances();
                if (!effective.ContainsId(s.SelectedInstanceId))
                {
                    s.SelectionMode = "Auto";
                    s.SelectedInstanceId = "";
                }
            }
            else
            {
                s.SelectionMode = "Auto";
                s.SelectedInstanceId = "";
            }
        }

        public void Save()
        {
            Save(DefaultFilePath);
        }

        public void Save(string filePath)
        {
            SchemaVersion = 2;
            BaseUrl = "";
            ApiKeyProtected = "";
            PinnedAuthority = "";
            PinnedSha256 = "";

            if (CustomInstances != null)
            {
                for (int i = 0; i < CustomInstances.Count; i++)
                    if (CustomInstances[i] != null) CustomInstances[i].PrepareForSave();
            }

            string dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            string tmp = filePath + ".tmp";
            string bak = filePath + ".bak";
            string json = new JavaScriptSerializer().Serialize(this);
            try
            {
                File.WriteAllText(tmp, json, Encoding.UTF8);
                if (File.Exists(filePath))
                    File.Replace(tmp, filePath, bak, true);
                else
                    File.Move(tmp, filePath);
            }
            catch
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                throw;
            }
        }
    }
}
