using System;
using System.Collections.Generic;
using StrataTray.Domain;

namespace StrataTray.Tests
{
    static class MultiInstanceDomainTests
    {
        public static void RunAll(Action<string, Action> run)
        {
            run("Domain_LoopbackHostAndCanonicalKey_IPv4LocalhostIPv6", TestLoopbackAndCanonicalKey);
            run("Domain_EffectiveInstances_Compose_OverrideDisableAndDefendDuplicates", TestEffectiveInstancesCompose);
            run("Domain_Classify_ThreeAxes_IncludingEngineErrorAndUnknownFallback", TestClassifyThreeAxes);
            run("Domain_Selector_AutoPriorityAndHysteresis", TestAutoSelectorAndHysteresis);
            run("Domain_Selector_PinnedNeverSwitchesAndComputesOtherUsable", TestPinnedAndOtherUsable);
        }

        static void Assert(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }

        static void TestLoopbackAndCanonicalKey()
        {
            Assert(ConnectionTarget.HostOf("http://127.0.0.1:47831") == "127.0.0.1", "IPv4 host mismatch");
            Assert(ConnectionTarget.HostOf("http://localhost:8080") == "localhost", "localhost host mismatch");
            Assert(ConnectionTarget.HostOf("http://[::1]:8095") == "::1", "IPv6 loopback host mismatch");
            Assert(ConnectionTarget.HostOf("https://Workstation.Local:8443/prefix") == "workstation.local", "remote host mismatch");
            Assert(ConnectionTarget.PortOf("http://[::1]:8095") == 8095, "IPv6 port mismatch");

            Assert(ConnectionTarget.IsLoopback("http://127.0.0.1:47831"), "127.0.0.1 must be loopback");
            Assert(ConnectionTarget.IsLoopback("http://localhost:8080"), "localhost must be loopback");
            Assert(ConnectionTarget.IsLoopback("http://[::1]:8095"), "[::1] must be loopback");
            Assert(!ConnectionTarget.IsLoopback("https://192.0.2.10:8443"), "a remote IP must not be loopback");

            string k1 = ConnectionTarget.CanonicalKey("http://127.0.0.1:8080/");
            string k2 = ConnectionTarget.CanonicalKey("http://localhost:8080/v1/models");
            string k3 = ConnectionTarget.CanonicalKey("http://[::1]:8080");
            Assert(k1 == "http://127.0.0.1:8080", "k1 mismatch: " + k1);
            Assert(k1 == k2 && k2 == k3, "loopback aliases must share CanonicalKey: " + k1 + " vs " + k2 + " vs " + k3);
            Assert(ConnectionTarget.CanonicalKey("") == "", "empty URL must return empty CanonicalKey");

            var localDesc = new InstanceDescriptor("custom:1", InstanceOrigin.Custom, "My Local", new ConnectionTarget("http://[::1]:9000", ""));
            var remoteDesc = new InstanceDescriptor("custom:2", InstanceOrigin.Custom, "", new ConnectionTarget("https://192.0.2.10:8443", ""));
            Assert(localDesc.HostLabel == "로컬", "IPv6 loopback HostLabel must be 로컬");
            Assert(remoteDesc.HostLabel == "192.0.2.10", "remote HostLabel mismatch: " + remoteDesc.HostLabel);
            Assert(remoteDesc.Name == "192.0.2.10:8443", "empty custom Name must fall back to AuthorityOf");
        }

        static void TestEffectiveInstancesCompose()
        {
            var custom = new List<InstanceDescriptor>
            {
                new InstanceDescriptor("custom:empty", InstanceOrigin.Custom, "Bad", new ConnectionTarget("", "")),
                new InstanceDescriptor("custom:launch", InstanceOrigin.Custom, "Auth Launch", new ConnectionTarget("http://localhost:8080", "secret")),
                new InstanceDescriptor("custom:dup", InstanceOrigin.Custom, "Dup Launch", new ConnectionTarget("http://[::1]:8080", "")),
                new InstanceDescriptor("custom:remote", InstanceOrigin.Custom, "Remote", new ConnectionTarget("https://workstation:8443", ""))
            };

            var set = EffectiveInstances.Compose(new[] { BuiltInInstances.ServeId }, custom);

            Assert(set.OverriddenBuiltInIds.Contains(BuiltInInstances.LaunchId), "localhost:8080 custom must override builtin:launch");
            Assert(!set.OverriddenBuiltInIds.Contains(BuiltInInstances.AppId), "builtin:app must not be overridden");
            Assert(set.ActiveDescriptors.Count == 3, "expected app + custom:launch + custom:remote, got " + set.ActiveDescriptors.Count);
            Assert(set.ActiveDescriptors[0].Id == BuiltInInstances.AppId, "first must be builtin:app");
            Assert(set.ActiveDescriptors[1].Id == "custom:launch", "second must be first custom for 8080");
            Assert(set.ActiveDescriptors[2].Id == "custom:remote", "third must be custom:remote");
            Assert(!set.ContainsId(BuiltInInstances.ServeId), "disabled builtin:serve must be excluded");
            Assert(!set.ContainsId("custom:empty") && !set.ContainsId("custom:dup"), "empty and duplicate URLs must be defended");
        }

        static void TestClassifyThreeAxes()
        {
            var desc = BuiltInInstances.App;

            var offline = InstanceStateClassifier.Classify(desc, ServerKind.Unknown, Snapshot.Fail(Problem.Unreachable, "down"), true);
            Assert(!offline.IsAlive && offline.Availability == ModelAvailability.Offline && offline.Readiness == ResponseReadiness.Unavailable && offline.AuthRejected,
                "offline classification failed");

            var unloaded = InstanceStateClassifier.Classify(desc, ServerKind.App, new Snapshot { State = "unloaded", HostBusy = false });
            Assert(unloaded.IsAlive && unloaded.Availability == ModelAvailability.Unloaded && unloaded.Readiness == ResponseReadiness.Unavailable && !unloaded.IsUsable,
                "unloaded classification failed");

            var loading = InstanceStateClassifier.Classify(desc, ServerKind.App, new Snapshot { State = "unloaded", HostBusy = true });
            Assert(loading.IsAlive && loading.Availability == ModelAvailability.Loading && loading.Readiness == ResponseReadiness.Busy && loading.IsUsable,
                "loading classification failed");

            var errSnap = new Snapshot { State = "error", Problem = Problem.None, Error = "OOM" };
            var engineError = InstanceStateClassifier.Classify(desc, ServerKind.App, errSnap);
            Assert(engineError.IsAlive && engineError.Availability == ModelAvailability.Error && engineError.Readiness == ResponseReadiness.Unavailable && !engineError.IsUsable,
                "engine error must map to ModelAvailability.Error and Unavailable");

            var ready = InstanceStateClassifier.Classify(desc, ServerKind.Cli, new Snapshot { State = "idle", Queued = 0, Model = "qwen" });
            Assert(ready.IsAlive && ready.Availability == ModelAvailability.Loaded && ready.Readiness == ResponseReadiness.Ready && ready.IsUsable,
                "idle ready classification failed");

            var queued = InstanceStateClassifier.Classify(desc, ServerKind.Cli, new Snapshot { State = "idle", Queued = 2, Model = "qwen" });
            Assert(queued.Availability == ModelAvailability.Loaded && queued.Readiness == ResponseReadiness.Busy,
                "queued > 0 must be Busy");

            var generating = InstanceStateClassifier.Classify(desc, ServerKind.Legacy, new Snapshot { State = "generating", Model = "llama" });
            Assert(generating.Availability == ModelAvailability.Loaded && generating.Readiness == ResponseReadiness.Busy,
                "legacy generating must be Loaded+Busy");

            var unknownState = InstanceStateClassifier.Classify(desc, ServerKind.App, new Snapshot { State = "mystery_phase", Queued = 0 });
            Assert(unknownState.Availability == ModelAvailability.Loaded && unknownState.Readiness == ResponseReadiness.Unavailable,
                "unknown state must fall back safely to Unavailable");
        }

        static void TestAutoSelectorAndHysteresis()
        {
            var appErr = InstanceStateClassifier.Classify(BuiltInInstances.App, ServerKind.App, new Snapshot { State = "error", Error = "OOM" });
            var launchUnloaded = InstanceStateClassifier.Classify(BuiltInInstances.Launch, ServerKind.Cli, new Snapshot { State = "unloaded" });
            var serveOff = InstanceStateClassifier.Classify(BuiltInInstances.Serve, ServerKind.Unknown, Snapshot.Fail(Problem.Unreachable, "down"));

            // Unloaded beats Error.
            var r1 = InstanceSelector.Resolve(SelectionMode.Auto, "", "", new List<InstanceStateSummary> { appErr, launchUnloaded, serveOff });
            Assert(r1.SelectedInstanceId == BuiltInInstances.LaunchId, "Unloaded must beat Error, got " + r1.SelectedInstanceId);

            // Only Error alive -> picks Error rather than null.
            var rErrOnly = InstanceSelector.Resolve(SelectionMode.Auto, "", "", new List<InstanceStateSummary> { appErr, serveOff });
            Assert(rErrOnly.SelectedInstanceId == BuiltInInstances.AppId, "Error alone must still select Error instance");

            // None alive -> null.
            var rNone = InstanceSelector.Resolve(SelectionMode.Auto, BuiltInInstances.AppId, "", new List<InstanceStateSummary> { serveOff });
            Assert(rNone.Selected == null && rNone.SelectedInstanceId == "", "no alive instances must return null");

            // Loaded+Busy beats Loaded+Ready beats Loading.
            var appReady = InstanceStateClassifier.Classify(BuiltInInstances.App, ServerKind.App, new Snapshot { State = "idle" });
            var launchLoading = InstanceStateClassifier.Classify(BuiltInInstances.Launch, ServerKind.Cli, new Snapshot { State = "unloaded", HostBusy = true });
            var serveBusy = InstanceStateClassifier.Classify(BuiltInInstances.Serve, ServerKind.Cli, new Snapshot { State = "generating" });
            var rBusy = InstanceSelector.Resolve(SelectionMode.Auto, BuiltInInstances.AppId, "", new List<InstanceStateSummary> { appReady, launchLoading, serveBusy });
            Assert(rBusy.SelectedInstanceId == BuiltInInstances.ServeId, "Loaded+Busy must beat Ready and Loading");

            // Hysteresis: when both App and Launch are Loaded+Ready, keep Launch if currently selected.
            var launchReady = InstanceStateClassifier.Classify(BuiltInInstances.Launch, ServerKind.Cli, new Snapshot { State = "idle" });
            var rHyst = InstanceSelector.Resolve(SelectionMode.Auto, BuiltInInstances.LaunchId, "", new List<InstanceStateSummary> { appReady, launchReady });
            Assert(rHyst.SelectedInstanceId == BuiltInInstances.LaunchId, "hysteresis must retain current equal-tier selection");
        }

        static void TestPinnedAndOtherUsable()
        {
            var remoteDesc = new InstanceDescriptor("custom:remote", InstanceOrigin.Custom, "Workstation", new ConnectionTarget("https://workstation:8443", ""));
            var appOff = InstanceStateClassifier.Classify(BuiltInInstances.App, ServerKind.Unknown, Snapshot.Fail(Problem.Unreachable, "down"));
            var launchReady = InstanceStateClassifier.Classify(BuiltInInstances.Launch, ServerKind.Cli, new Snapshot { State = "idle", Model = "m1" });
            var remoteBusy = InstanceStateClassifier.Classify(remoteDesc, ServerKind.Cli, new Snapshot { State = "generating", Model = "m2" });

            var roster = InstanceSelector.Resolve(
                SelectionMode.Pinned, BuiltInInstances.AppId, BuiltInInstances.AppId,
                new List<InstanceStateSummary> { appOff, launchReady, remoteBusy });

            Assert(roster.Mode == SelectionMode.Pinned, "mode must remain Pinned");
            Assert(roster.SelectedInstanceId == BuiltInInstances.AppId, "Pinned must NEVER force-switch even when Offline");
            Assert(roster.Selected != null && !roster.Selected.IsAlive, "selected summary must reflect Offline");
            Assert(roster.OtherUsableInstances.Count == 2, "expected 2 other usable instances");
            Assert(roster.OtherUsableInstances[0].Descriptor.Id == "custom:remote", "Busy remote must sort first in OtherUsableInstances");
            Assert(roster.OtherUsableInstances[1].Descriptor.Id == BuiltInInstances.LaunchId, "Ready launch must sort second");
        }
    }
}
