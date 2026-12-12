using System;
using System.Collections.Generic;

namespace StrataTray.Domain
{
    enum InstanceOrigin { BuiltIn, Custom }

    // Axis 1: model availability (distinguishes engine error from normal unloaded).
    enum ModelAvailability { Offline, Unloaded, Error, Loading, Loaded }

    // Axis 3: immediate response readiness.
    enum ResponseReadiness { Unavailable, Ready, Busy }

    enum SelectionMode { Auto, Pinned }

    class InstanceDescriptor
    {
        public readonly string Id;
        public readonly InstanceOrigin Origin;
        public readonly string Name;
        public readonly ConnectionTarget Target;
        public readonly string HostLabel;
        public readonly string CanonicalKey;

        public InstanceDescriptor(string id, InstanceOrigin origin, string name, ConnectionTarget target)
        {
            Id = id ?? "";
            Origin = origin;
            Target = target ?? new ConnectionTarget("", "");
            string trimmedName = (name ?? "").Trim();
            Name = trimmedName.Length > 0 ? trimmedName : ConnectionTarget.AuthorityOf(Target.BaseUrl);
            HostLabel = ComputeHostLabel(Target.BaseUrl);
            CanonicalKey = ConnectionTarget.CanonicalKey(Target.BaseUrl);
        }

        public string BaseUrl { get { return Target.BaseUrl; } }

        static string ComputeHostLabel(string baseUrl)
        {
            if (ConnectionTarget.IsLoopback(baseUrl)) return "로컬";
            string host = ConnectionTarget.HostOf(baseUrl);
            return host.Length > 0 ? host : "";
        }
    }

    static class BuiltInInstances
    {
        public const string AppId = "builtin:app";
        public const string LaunchId = "builtin:launch";
        public const string ServeId = "builtin:serve";

        public static readonly InstanceDescriptor App = new InstanceDescriptor(
            AppId, InstanceOrigin.BuiltIn, "Strata 앱", new ConnectionTarget("http://127.0.0.1:47831", ""));

        public static readonly InstanceDescriptor Launch = new InstanceDescriptor(
            LaunchId, InstanceOrigin.BuiltIn, "Strata Launch", new ConnectionTarget("http://127.0.0.1:8080", ""));

        public static readonly InstanceDescriptor Serve = new InstanceDescriptor(
            ServeId, InstanceOrigin.BuiltIn, "Strata Serve", new ConnectionTarget("http://127.0.0.1:8095", ""));

        public static readonly InstanceDescriptor[] All = { App, Launch, Serve };

        public static bool IsBuiltInId(string id)
        {
            return id == AppId || id == LaunchId || id == ServeId;
        }
    }

    class EffectiveInstanceSet
    {
        public readonly List<InstanceDescriptor> ActiveDescriptors;
        public readonly HashSet<string> OverriddenBuiltInIds;

        public EffectiveInstanceSet(List<InstanceDescriptor> activeDescriptors, HashSet<string> overriddenBuiltInIds)
        {
            ActiveDescriptors = activeDescriptors ?? new List<InstanceDescriptor>();
            OverriddenBuiltInIds = overriddenBuiltInIds ?? new HashSet<string>(StringComparer.Ordinal);
        }

        public InstanceDescriptor FindById(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            for (int i = 0; i < ActiveDescriptors.Count; i++)
                if (ActiveDescriptors[i].Id == id) return ActiveDescriptors[i];
            return null;
        }

        public bool ContainsId(string id)
        {
            return FindById(id) != null;
        }
    }

    // Single source of truth for composing active built-in and custom descriptors.
    static class EffectiveInstances
    {
        public static EffectiveInstanceSet Compose(IEnumerable<string> disabledBuiltInIds, IEnumerable<InstanceDescriptor> customDescriptors)
        {
            var disabled = new HashSet<string>(StringComparer.Ordinal);
            if (disabledBuiltInIds != null)
            {
                foreach (var id in disabledBuiltInIds)
                    if (!string.IsNullOrEmpty(id)) disabled.Add(id);
            }

            var acceptedCustom = new List<InstanceDescriptor>();
            var customKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (customDescriptors != null)
            {
                foreach (var desc in customDescriptors)
                {
                    if (desc == null || string.IsNullOrEmpty(desc.CanonicalKey)) continue;
                    if (customKeys.Add(desc.CanonicalKey))
                        acceptedCustom.Add(desc);
                }
            }

            var overridden = new HashSet<string>(StringComparer.Ordinal);
            var active = new List<InstanceDescriptor>();
            for (int i = 0; i < BuiltInInstances.All.Length; i++)
            {
                var bi = BuiltInInstances.All[i];
                if (customKeys.Contains(bi.CanonicalKey))
                {
                    overridden.Add(bi.Id);
                    continue;
                }
                if (!disabled.Contains(bi.Id))
                    active.Add(bi);
            }

            for (int i = 0; i < acceptedCustom.Count; i++)
                active.Add(acceptedCustom[i]);

            return new EffectiveInstanceSet(active, overridden);
        }
    }

    class InstanceStateSummary
    {
        public readonly InstanceDescriptor Descriptor;
        public readonly ServerKind Kind;
        public readonly Snapshot Snapshot;
        public readonly bool AuthRejected;
        public readonly bool IsAlive;
        public readonly ModelAvailability Availability;
        public readonly ResponseReadiness Readiness;

        public InstanceStateSummary(
            InstanceDescriptor descriptor,
            ServerKind kind,
            Snapshot snapshot,
            bool authRejected,
            bool isAlive,
            ModelAvailability availability,
            ResponseReadiness readiness)
        {
            Descriptor = descriptor;
            Kind = kind;
            Snapshot = snapshot;
            AuthRejected = authRejected;
            IsAlive = isAlive;
            Availability = availability;
            Readiness = readiness;
        }

        public bool IsUsable
        {
            get { return IsAlive && (Availability == ModelAvailability.Loaded || Availability == ModelAvailability.Loading); }
        }
    }

    static class InstanceStateClassifier
    {
        public static InstanceStateSummary Classify(InstanceDescriptor descriptor, ServerKind kind, Snapshot snap, bool authRejected = false)
        {
            if (snap == null || snap.Problem != Problem.None)
            {
                return new InstanceStateSummary(
                    descriptor, kind, snap, authRejected, false,
                    ModelAvailability.Offline, ResponseReadiness.Unavailable);
            }

            string state = snap.State ?? "";
            if (state == "error")
            {
                return new InstanceStateSummary(
                    descriptor, kind, snap, authRejected, true,
                    ModelAvailability.Error, ResponseReadiness.Unavailable);
            }

            if (state == "unloaded")
            {
                if (snap.HostBusy)
                {
                    return new InstanceStateSummary(
                        descriptor, kind, snap, authRejected, true,
                        ModelAvailability.Loading, ResponseReadiness.Busy);
                }
                return new InstanceStateSummary(
                    descriptor, kind, snap, authRejected, true,
                    ModelAvailability.Unloaded, ResponseReadiness.Unavailable);
            }

            // HasData and not error/unloaded (includes LegacyBackend): model is loaded.
            ResponseReadiness readiness;
            if (state == "idle" && snap.Queued == 0)
                readiness = ResponseReadiness.Ready;
            else if (state == "reading" || state == "generating" || state == "queued" || snap.Queued > 0)
                readiness = ResponseReadiness.Busy;
            else
                readiness = ResponseReadiness.Unavailable; // Safe fallback for unknown state strings.

            return new InstanceStateSummary(
                descriptor, kind, snap, authRejected, true,
                ModelAvailability.Loaded, readiness);
        }
    }

    class InstanceRoster
    {
        public readonly SelectionMode Mode;
        public readonly string SelectedInstanceId;
        public readonly InstanceStateSummary Selected;
        public readonly List<InstanceStateSummary> ActiveInstances;
        public readonly List<InstanceStateSummary> AliveInstances;
        public readonly List<InstanceStateSummary> OtherUsableInstances;
        public readonly bool IsInitialScanPending;
        public readonly Dictionary<string, InstanceStateSummary> ById;

        public InstanceRoster(
            SelectionMode mode,
            string selectedInstanceId,
            InstanceStateSummary selected,
            List<InstanceStateSummary> activeInstances,
            List<InstanceStateSummary> aliveInstances,
            List<InstanceStateSummary> otherUsableInstances,
            bool isInitialScanPending)
        {
            Mode = mode;
            SelectedInstanceId = selectedInstanceId ?? "";
            Selected = selected;
            ActiveInstances = activeInstances ?? new List<InstanceStateSummary>();
            AliveInstances = aliveInstances ?? new List<InstanceStateSummary>();
            OtherUsableInstances = otherUsableInstances ?? new List<InstanceStateSummary>();
            IsInitialScanPending = isInitialScanPending;
            ById = new Dictionary<string, InstanceStateSummary>(StringComparer.Ordinal);
            for (int i = 0; i < ActiveInstances.Count; i++)
                ById[ActiveInstances[i].Descriptor.Id] = ActiveInstances[i];
        }
    }

    static class InstanceSelector
    {
        public static InstanceRoster Resolve(
            SelectionMode mode,
            string currentSelectedId,
            string pinnedId,
            List<InstanceStateSummary> activeStatuses,
            bool isInitialScanPending = false)
        {
            var statuses = activeStatuses ?? new List<InstanceStateSummary>();
            var alive = new List<InstanceStateSummary>();
            for (int i = 0; i < statuses.Count; i++)
                if (statuses[i].IsAlive) alive.Add(statuses[i]);

            InstanceStateSummary selected = null;
            string selectedId = "";

            if (mode == SelectionMode.Pinned)
            {
                selectedId = pinnedId ?? "";
                selected = FindById(statuses, selectedId);
            }
            else
            {
                int bestTier = int.MaxValue;
                for (int i = 0; i < alive.Count; i++)
                {
                    int t = AutoTier(alive[i]);
                    if (t < bestTier) bestTier = t;
                }

                if (bestTier < int.MaxValue)
                {
                    // Hysteresis: keep current selection if it is still alive and in the best tier.
                    var current = FindById(alive, currentSelectedId);
                    if (current != null && AutoTier(current) == bestTier)
                    {
                        selected = current;
                        selectedId = current.Descriptor.Id;
                    }
                    else
                    {
                        // Preserve deterministic order: builtin:app -> launch -> serve -> custom order.
                        for (int i = 0; i < alive.Count; i++)
                        {
                            if (AutoTier(alive[i]) == bestTier)
                            {
                                selected = alive[i];
                                selectedId = alive[i].Descriptor.Id;
                                break;
                            }
                        }
                    }
                }
            }

            // Other usable instances (Loaded or Loading) excluding current selection, Busy first.
            var otherBusy = new List<InstanceStateSummary>();
            var otherReadyOrLoading = new List<InstanceStateSummary>();
            for (int i = 0; i < statuses.Count; i++)
            {
                var s = statuses[i];
                if (!s.IsUsable) continue;
                if (s.Descriptor.Id == selectedId) continue;
                if (s.Readiness == ResponseReadiness.Busy) otherBusy.Add(s);
                else otherReadyOrLoading.Add(s);
            }
            var otherUsable = new List<InstanceStateSummary>(otherBusy.Count + otherReadyOrLoading.Count);
            otherUsable.AddRange(otherBusy);
            otherUsable.AddRange(otherReadyOrLoading);

            return new InstanceRoster(mode, selectedId, selected, statuses, alive, otherUsable, isInitialScanPending);
        }

        // Priority: 1 Loaded+Busy -> 2 Loaded+Ready -> 3 Loading -> 4 Loaded+Unavailable (unknown state) -> 5 Unloaded -> 6 Error.
        static int AutoTier(InstanceStateSummary s)
        {
            if (s.Availability == ModelAvailability.Loaded)
            {
                if (s.Readiness == ResponseReadiness.Busy) return 1;
                if (s.Readiness == ResponseReadiness.Ready) return 2;
                return 4;
            }
            if (s.Availability == ModelAvailability.Loading) return 3;
            if (s.Availability == ModelAvailability.Unloaded) return 5;
            if (s.Availability == ModelAvailability.Error) return 6;
            return 99;
        }

        static InstanceStateSummary FindById(List<InstanceStateSummary> list, string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            for (int i = 0; i < list.Count; i++)
                if (list[i].Descriptor.Id == id) return list[i];
            return null;
        }
    }
}
