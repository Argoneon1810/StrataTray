using System;
using System.Collections.Generic;
using StrataTray.Domain;
using StrataTray.Infra;
using StrataTray.UI;

namespace StrataTray.App
{
    // UI-thread single owner of multi-instance state, dual-poller generation dropping, and Auto/Pinned selection.
    class InstanceManager
    {
        readonly Poller poller;
        readonly InstanceDiscoveryPoller discoveryPoller;
        readonly Func<InstanceDescriptor, ISnapshotSource> sourceFactory;
        readonly Dictionary<string, InstanceStateSummary> cache = new Dictionary<string, InstanceStateSummary>(StringComparer.Ordinal);
        readonly Dictionary<string, ConnectionTarget> targetsById = new Dictionary<string, ConnectionTarget>(StringComparer.Ordinal);

        EffectiveInstanceSet effective;
        SelectionMode mode;
        string pinnedId;
        string selectedId;
        ConnectionTarget activePollTarget;
        long activePollGeneration;
        long activeDiscoveryGeneration;
        bool isInitialScanPending;

        public InstanceRoster CurrentRoster { get; private set; }
        public InstanceRosterView CurrentView { get; private set; }
        public Snapshot CurrentSnapshot { get; private set; }
        public SelectionMode Mode { get { return mode; } }
        public string PinnedInstanceId { get { return pinnedId; } }

        public event Action<InstanceRosterView, Snapshot> StateUpdated;

        // null when the ID is not active (removed, disabled or overridden).
        public InstanceDescriptor FindDescriptor(string id) { return effective.FindById(id); }

        // The server kind last seen for an instance.
        public ServerKind KindOf(string id)
        {
            InstanceStateSummary s;
            return !string.IsNullOrEmpty(id) && cache.TryGetValue(id, out s) ? s.Kind : ServerKind.Unknown;
        }

        public InstanceManager(
            Settings initialSettings,
            Poller poller,
            InstanceDiscoveryPoller discoveryPoller,
            Func<InstanceDescriptor, ISnapshotSource> sourceFactory = null)
        {
            this.poller = poller;
            this.discoveryPoller = discoveryPoller;
            this.sourceFactory = sourceFactory ?? delegate(InstanceDescriptor desc)
            {
                return StrataClient.CreateForDescriptor(desc, true, true);
            };

            var s = initialSettings ?? Settings.CreateDefault();
            effective = s.BuildEffectiveInstances();
            RecordTargets(effective);
            mode = s.GetSelectionMode();
            pinnedId = mode == SelectionMode.Pinned ? (s.SelectedInstanceId ?? "") : "";
            if (mode == SelectionMode.Pinned && !effective.ContainsId(pinnedId))
            {
                mode = SelectionMode.Auto;
                pinnedId = "";
            }
            selectedId = mode == SelectionMode.Pinned ? pinnedId : "";
            RebuildState(false);
        }

        public void Start()
        {
            if (mode == SelectionMode.Pinned && effective.ContainsId(pinnedId))
            {
                isInitialScanPending = false;
                selectedId = pinnedId;
                var pinnedDesc = effective.FindById(pinnedId);
                activePollTarget = pinnedDesc.Target;
                if (poller != null) activePollGeneration = poller.Configure(sourceFactory(pinnedDesc));
                if (discoveryPoller != null) activeDiscoveryGeneration = discoveryPoller.UpdateTargets(effective.ActiveDescriptors, selectedId);
            }
            else
            {
                selectedId = "";
                if (effective.ActiveDescriptors.Count == 0)
                {
                    // Zero active targets: exit initial scan immediately to prevent permanent "searching..." lock.
                    isInitialScanPending = false;
                    activePollTarget = null;
                    if (poller != null) activePollGeneration = poller.Configure(null);
                    if (discoveryPoller != null) activeDiscoveryGeneration = discoveryPoller.UpdateTargets(effective.ActiveDescriptors, "");
                }
                else
                {
                    isInitialScanPending = true;
                    activePollTarget = null;
                    if (discoveryPoller != null) activeDiscoveryGeneration = discoveryPoller.UpdateTargets(effective.ActiveDescriptors, "");
                }
            }

            RebuildState(true);
        }

        public void OnDetailedPoll(long generation, Snapshot snap, ServerKind kind)
        {
            if (generation != activePollGeneration) return;
            if (string.IsNullOrEmpty(selectedId)) return;
            var desc = effective.FindById(selectedId);
            if (desc == null) return;

            cache[selectedId] = InstanceStateClassifier.Classify(desc, kind, snap, false);
            ResolveAndSync(false);
        }

        public void OnDiscoveryProbe(long discoveryGeneration, string instanceId, InstanceProbeResult result)
        {
            if (discoveryGeneration != activeDiscoveryGeneration) return;
            if (string.IsNullOrEmpty(instanceId)) return;
            // Drop delayed discovery results targeting the currently selected detailed-polled instance.
            if (!string.IsNullOrEmpty(selectedId) && instanceId == selectedId) return;
            var desc = effective.FindById(instanceId);
            if (desc == null) return;

            cache[instanceId] = InstanceStateClassifier.Classify(
                desc,
                result != null ? result.Kind : ServerKind.Unknown,
                result != null ? result.Snapshot : null,
                result != null && result.AuthRejected);

            if (isInitialScanPending)
            {
                // Accumulate initial scan round results without flashing until onScanRoundCompleted arrives.
                RebuildState(false);
                return;
            }

            ResolveAndSync(false);
        }

        public void OnScanRoundCompleted(long discoveryGeneration)
        {
            if (discoveryGeneration != activeDiscoveryGeneration) return;
            if (!isInitialScanPending) return;

            isInitialScanPending = false;
            ResolveAndSync(true);
        }

        // Passing "" or "auto" switches back to SelectionMode.Auto; passing an active ID pins it.
        public void SelectInstance(string idOrAuto)
        {
            if (string.IsNullOrEmpty(idOrAuto) || string.Equals(idOrAuto, "auto", StringComparison.OrdinalIgnoreCase))
            {
                mode = SelectionMode.Auto;
                pinnedId = "";
            }
            else if (effective.ContainsId(idOrAuto))
            {
                mode = SelectionMode.Pinned;
                pinnedId = idOrAuto;
                isInitialScanPending = false;
            }
            else
            {
                return;
            }

            ResolveAndSync(true);
        }

        public void ApplySettings(Settings updated)
        {
            var s = updated ?? Settings.CreateDefault();
            var nextEffective = s.BuildEffectiveInstances();

            // Invalidate cached snapshots for removed/disabled IDs and any custom ID whose ConnectionTarget changed.
            var toRemove = new List<string>();
            foreach (var kv in cache)
            {
                var nextDesc = nextEffective.FindById(kv.Key);
                if (nextDesc == null)
                {
                    toRemove.Add(kv.Key);
                    continue;
                }
                ConnectionTarget prevTarget;
                if (targetsById.TryGetValue(kv.Key, out prevTarget) && !prevTarget.SameConnectionAs(nextDesc.Target))
                    toRemove.Add(kv.Key);
            }
            for (int i = 0; i < toRemove.Count; i++) cache.Remove(toRemove[i]);

            effective = nextEffective;
            RecordTargets(effective);

            mode = s.GetSelectionMode();
            pinnedId = mode == SelectionMode.Pinned ? (s.SelectedInstanceId ?? "") : "";
            if (mode == SelectionMode.Pinned && !effective.ContainsId(pinnedId))
            {
                mode = SelectionMode.Auto;
                pinnedId = "";
            }
            if (mode == SelectionMode.Auto && effective.ActiveDescriptors.Count == 0)
                isInitialScanPending = false;

            ResolveAndSync(true);
        }

        void ResolveAndSync(bool forceDiscoveryUpdate)
        {
            string prevSelectedId = selectedId;
            var statuses = BuildActiveStatuses();
            var roster = InstanceSelector.Resolve(mode, selectedId, pinnedId, statuses, isInitialScanPending);

            selectedId = roster.SelectedInstanceId;
            bool selectedChanged = prevSelectedId != selectedId;

            // Update Tier-1 detailed poller only when the active ConnectionTarget actually changes.
            var selectedDesc = effective.FindById(selectedId);
            if (selectedDesc == null)
            {
                if (activePollTarget != null)
                {
                    activePollTarget = null;
                    if (poller != null) activePollGeneration = poller.Configure(null);
                }
            }
            else if (activePollTarget == null || !activePollTarget.SameConnectionAs(selectedDesc.Target))
            {
                activePollTarget = selectedDesc.Target;
                if (poller != null) activePollGeneration = poller.Configure(sourceFactory(selectedDesc));
            }

            // Always synchronize Tier-2 discovery targets when selection or settings change.
            if ((forceDiscoveryUpdate || selectedChanged) && discoveryPoller != null)
                activeDiscoveryGeneration = discoveryPoller.UpdateTargets(effective.ActiveDescriptors, selectedId);

            CurrentRoster = roster;
            CurrentSnapshot = roster.Selected != null ? roster.Selected.Snapshot : null;
            CurrentView = InstanceFormatter.BuildRosterView(CurrentRoster, CurrentSnapshot);

            var handler = StateUpdated;
            if (handler != null) handler(CurrentView, CurrentSnapshot);
        }

        void RebuildState(bool notify)
        {
            var statuses = BuildActiveStatuses();
            CurrentRoster = InstanceSelector.Resolve(mode, selectedId, pinnedId, statuses, isInitialScanPending);
            CurrentSnapshot = CurrentRoster.Selected != null ? CurrentRoster.Selected.Snapshot : null;
            CurrentView = InstanceFormatter.BuildRosterView(CurrentRoster, CurrentSnapshot);
            if (notify)
            {
                var handler = StateUpdated;
                if (handler != null) handler(CurrentView, CurrentSnapshot);
            }
        }

        List<InstanceStateSummary> BuildActiveStatuses()
        {
            var list = new List<InstanceStateSummary>(effective.ActiveDescriptors.Count);
            for (int i = 0; i < effective.ActiveDescriptors.Count; i++)
            {
                var d = effective.ActiveDescriptors[i];
                InstanceStateSummary cached;
                if (cache.TryGetValue(d.Id, out cached))
                {
                    // Rebind to latest descriptor metadata (e.g. renamed custom instance with unchanged target).
                    list.Add(new InstanceStateSummary(d, cached.Kind, cached.Snapshot, cached.AuthRejected, cached.IsAlive, cached.Availability, cached.Readiness));
                }
                else
                {
                    list.Add(InstanceStateClassifier.Classify(d, ServerKind.Unknown, null, false));
                }
            }
            return list;
        }

        void RecordTargets(EffectiveInstanceSet set)
        {
            targetsById.Clear();
            for (int i = 0; i < set.ActiveDescriptors.Count; i++)
            {
                var d = set.ActiveDescriptors[i];
                targetsById[d.Id] = d.Target;
            }
        }
    }
}
