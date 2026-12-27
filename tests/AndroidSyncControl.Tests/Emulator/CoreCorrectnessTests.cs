using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Host.Configuration;
using AndroidSyncControl.Infrastructure.Host.Discovery;
using AndroidSyncControl.Infrastructure.Host.Resources;
using AndroidSyncControl.Infrastructure.Host.Virtualization;
using AndroidSyncControl.Infrastructure.Virtualization;
using AndroidSyncControl.UI.ViewModels;
using Xunit;
using Xunit.Abstractions;

namespace AndroidSyncControl.Tests.Emulator
{
    [Collection("PerformanceBenchmarks")]
    public sealed class CoreCorrectnessTests
    {
        private readonly ITestOutputHelper _output;

        public CoreCorrectnessTests(ITestOutputHelper output)
        {
            _output = output;
        }

        private static HostHardwareSnapshot MakeHost(long totalMb, long availMb) =>
            new(
                "Windows 11", "X64", 8,
                totalMb * 1024L * 1024L,
                availMb * 1024L * 1024L,
                Array.Empty<HostGpuAdapter>(),
                new HostDiskInfo("C:\\", 256L * 1024 * 1024 * 1024, 64L * 1024 * 1024 * 1024),
                DateTimeOffset.UtcNow,
                new HostMemoryInfo(true, totalMb * 1024L * 1024L, availMb * 1024L * 1024L, 50));

        // 01, 02, 03, 04: Resource accounting, boundary, zero granted on reject, invalid policy
        [Fact]
        public void T01_T02_T03_T04_ResourceAccounting_RetainsRequired_ZeroGranted_ExactBoundary_Invalid()
        {
            var policy = new ResourcePolicyConfig(); // MinGuestRamMb=1024 or 2048 depending on default; never hardcode!
            var scheduler = new AdaptiveResourceScheduler(policy);

            // T01 & T02: Rejected admission retains required budget & grants 0
            var lowHost = MakeHost(8192, 500);
            var req = new GuestResourceRequest(RequestedRamMb: 2048, RequestedVcpuCores: 2, HardwareVirtualizationSupported: true);
            var rejected = scheduler.ComputeBudget(lowHost, req);

            Assert.Equal(AdmissionDecision.Rejected, rejected.Admission);
            Assert.Equal(0, rejected.GuestRamMb);
            Assert.Equal(0, rejected.GuestVcpuCores);
            Assert.True(rejected.RequiredGuestRamMb > 0);
            Assert.True(rejected.EstimatedOverheadMb > 0);
            Assert.True(rejected.HostReserveMb > 0);
            Assert.Equal(rejected.RequiredGuestRamMb + rejected.EstimatedOverheadMb + rejected.HostReserveMb, rejected.TotalRequiredRamMb);

            // T03: Exact boundary check computed dynamically from policy
            int reqGuest = Math.Clamp(2048, policy.MinGuestRamMb, policy.MaxGuestRamMb);
            long overhead = policy.VirtualizationBaseOverheadMb + (long)Math.Ceiling(reqGuest * policy.VirtualizationOverheadRatio);
            long exactAvail = reqGuest + overhead + policy.MinHostAvailableBufferMb;

            var exactPass = scheduler.ComputeBudget(MakeHost(16384, exactAvail), req);
            Assert.NotEqual(AdmissionDecision.Rejected, exactPass.Admission);
            Assert.True(exactPass.GuestRamMb >= reqGuest);

            var exactFail = scheduler.ComputeBudget(MakeHost(16384, exactAvail - 1), req);
            Assert.Equal(AdmissionDecision.Rejected, exactFail.Admission);
            Assert.Equal(0, exactFail.GuestRamMb);
            Assert.Equal(exactFail.RequiredGuestRamMb + exactFail.EstimatedOverheadMb + exactFail.HostReserveMb, exactFail.TotalRequiredRamMb);

            // T04: Invalid requests & overflow guard
            Assert.Equal(AdmissionDecision.Rejected, scheduler.ComputeBudget(lowHost, new GuestResourceRequest(ActiveInstances: 0)).Admission);
            Assert.Equal(AdmissionDecision.Rejected, scheduler.ComputeBudget(lowHost, new GuestResourceRequest(RequestedRamMb: -512)).Admission);
            Assert.Equal(AdmissionDecision.Rejected, scheduler.ComputeBudget(lowHost, new GuestResourceRequest(RequestedVcpuCores: 0)).Admission);
            Assert.Equal(AdmissionDecision.Rejected, scheduler.ComputeBudget(lowHost, new GuestResourceRequest(ActiveInstances: 65)).Admission);
        }

        // 05, 06, 07: SDK 5-axis separation (root missing, missing exe, missing system image)
        [Fact]
        public async Task T05_T06_T07_SdkAxesSeparated_Root_Tools_Platforms_SystemImages()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"core_sdk_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                var hv = new HypervisorCapabilityService();
                var stubRunner = new Func<string, string, TimeSpan, CancellationToken, Task<ProcessExecutionResult>>(
                    (_, _, _, _) => Task.FromResult(new ProcessExecutionResult(ProcessExecutionStatus.Success, 0, "", "", null, 0)));

                // T05: Missing SDK root
                var pMissing = new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = Path.Combine(temp, "missing") };
                using var sMissing = new AndroidSdkDiscoveryService(pMissing, hv, processRunnerOverride: stubRunner, envReaderOverride: _ => null);
                var rMissing = await sMissing.DiscoverAsync(forceRefresh: true);
                Assert.Equal(CapabilityState.Unavailable, rMissing.SdkState);
                Assert.Equal(CapabilityState.Unavailable, rMissing.PlatformsState);

                // T06 & T07: Valid SDK root + platform, but missing executables & missing system images
                string sdk = Path.Combine(temp, "sdk_partial");
                Directory.CreateDirectory(Path.Combine(sdk, "platforms", "android-34"));
                var pPartial = new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = sdk };
                using var sPartial = new AndroidSdkDiscoveryService(pPartial, hv, processRunnerOverride: stubRunner, envReaderOverride: _ => null);
                var rPartial = await sPartial.DiscoverAsync(forceRefresh: true);
                Assert.Equal(CapabilityState.Available, rPartial.SdkState);
                Assert.Equal(CapabilityState.Available, rPartial.PlatformsState);
                Assert.Equal(CapabilityState.Unavailable, rPartial.PlatformToolsState);
                Assert.Equal(CapabilityState.Unavailable, rPartial.EmulatorState);
                Assert.Equal(CapabilityState.Unavailable, rPartial.SystemImagesState);
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }

        // 08, 09, 10, 11, 12, 13, 14, 15: Config commit, rollback/preserve prior, cache invalidation, stale snapshot, unified UI parity, cancel, dispose
        [Fact]
        public async Task T08_To_T15_ConfigCommit_PriorPreserved_StaleSnapshot_UnifiedUiParity_Cancel_Dispose()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"core_cfg_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                string validSdk1 = Path.Combine(temp, "sdk1");
                string validSdk2 = Path.Combine(temp, "sdk2");
                Directory.CreateDirectory(Path.Combine(validSdk1, "platform-tools"));
                Directory.CreateDirectory(Path.Combine(validSdk2, "emulator"));

                string cfgPath = Path.Combine(temp, "host.json");
                new AtomicConfigStore<HostInfrastructureConfig>(cfgPath, 1).Save(new HostInfrastructureConfig
                {
                    VirtualizationPolicy = new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = validSdk1 }
                });

                var hw = MakeHost(8192, 985);
                var hv = new HypervisorCapabilityReport(HypervisorBackend.AehdLegacy, false, true, true, "AEHD 2.2");
                using var ctrl = new HostInfrastructureController(
                    cfgPath, temp,
                    hardwareProbeOverride: _ => Task.FromResult(hw),
                    hypervisorProbeOverride: _ => Task.FromResult(hv));
                await ctrl.InitializeAsync();

                // T09: Failed commit preserves prior state & generation
                long genBefore = ctrl.GetStatusSnapshot().ConfigGeneration;
                bool badOk = ctrl.TryUpdateAndroidSdkPath(Path.Combine(temp, "nonexistent"), out string? err);
                Assert.False(badOk);
                Assert.False(string.IsNullOrWhiteSpace(err));
                Assert.Equal(validSdk1, ctrl.Config.VirtualizationPolicy.ConfiguredSdkPath);
                Assert.Equal(genBefore, ctrl.GetStatusSnapshot().ConfigGeneration);

                // T08 & T10: Valid commit increments ConfigGeneration & updates persisted config
                bool goodOk = ctrl.TryUpdateAndroidSdkPath(validSdk2, out string? err2);
                Assert.True(goodOk, err2);
                Assert.Equal(validSdk2, ctrl.Config.VirtualizationPolicy.ConfiguredSdkPath);
                Assert.True(ctrl.GetStatusSnapshot().ConfigGeneration > genBefore);

                // T11 & T13: Unified UI snapshot parity (HostRamShortText uses canonical TotalRequiredRamMb)
                using var vm = new AvdManagementViewModel(ctrl);
                await vm.RefreshAsync(forceRefresh: true);
                var snap = ctrl.GetStatusSnapshot();
                Assert.NotNull(snap.LastResourceAdmission);
                Assert.Equal(
                    $"{snap.LastResourceAdmission!.AvailablePhysicalMemoryMb:N0} / {snap.LastResourceAdmission.TotalRequiredRamMb:N0} MB",
                    vm.HostRamShortText);

                // T12: Stale snapshot rejection
                var staleSnap = snap with { ConfigGeneration = snap.ConfigGeneration - 1 };
                Assert.False(vm.TryApplySnapshotMetadata(staleSnap));
                var olderTsSnap = snap with { CapturedAtUtc = snap.CapturedAtUtc.AddSeconds(-10) };
                Assert.False(vm.TryApplySnapshotMetadata(olderTsSnap));

                // T14: Cancellation
                using var cts = new CancellationTokenSource();
                cts.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => vm.RefreshAsync(externalCt: cts.Token));

                // T15: Idempotent disposal
                vm.Dispose();
                vm.Dispose();
                await Assert.ThrowsAsync<ObjectDisposedException>(() => vm.RefreshAsync());
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }

        // 16: Handle leak positive control
        [Fact]
        public void T16_HandleLeakPositiveControl_DetectsUnclosedHandlesAndCleanRelease()
        {
            using var proc = Process.GetCurrentProcess();
            proc.Refresh();
            int baselineHandles = proc.HandleCount;

            var leaked = new List<EventWaitHandle>(64);
            try
            {
                for (int i = 0; i < 64; i++)
                    leaked.Add(new ManualResetEvent(false));

                proc.Refresh();
                int duringLeak = proc.HandleCount;
                Assert.True(duringLeak - baselineHandles >= 32,
                    $"Positive leak control failed to observe handle growth: baseline={baselineHandles}, during={duringLeak}");
            }
            finally
            {
                foreach (var h in leaked) h.Dispose();
            }

            proc.Refresh();
            int afterDispose = proc.HandleCount;
            _output.WriteLine($"[EMU-002-CORE HANDLE-CONTROL] Baseline={baselineHandles} | During64Handles={afterDispose} (cleaned)");
            Assert.True(afterDispose - baselineHandles < 32);
        }
    }
}
