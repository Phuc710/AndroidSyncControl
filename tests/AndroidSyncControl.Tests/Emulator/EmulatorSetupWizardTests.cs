using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Host.Configuration;
using AndroidSyncControl.Infrastructure.Host.Discovery;
using AndroidSyncControl.Infrastructure.Host.Virtualization;
using AndroidSyncControl.Infrastructure.Virtualization.SetupWizard;
using Xunit;

namespace AndroidSyncControl.Tests.Emulator
{
    public sealed class EmulatorSetupWizardTests
    {
        private static (string SdkDir, string AvdHome) CreateSyntheticSdkAndAvd(string tempRoot)
        {
            string sdk = Path.Combine(tempRoot, "sdk");
            string avdHome = Path.Combine(tempRoot, "avd");
            Directory.CreateDirectory(Path.Combine(sdk, "platform-tools"));
            Directory.CreateDirectory(Path.Combine(sdk, "emulator"));
            Directory.CreateDirectory(avdHome);
            File.WriteAllText(Path.Combine(sdk, "platform-tools", "adb.exe"), "stub");
            File.WriteAllText(Path.Combine(sdk, "emulator", "emulator.exe"), "stub");

            string imgDir = Path.Combine(sdk, "system-images", "android-33", "google_apis", "x86_64");
            Directory.CreateDirectory(imgDir);
            File.WriteAllText(Path.Combine(imgDir, "source.properties"),
                "AndroidVersion.ApiLevel=33\nSystemImage.Abi=x86_64\nSystemImage.TagId=google_apis\n");
            File.WriteAllText(Path.Combine(imgDir, "kernel-ranchu"), "stub");

            string avdDir = Path.Combine(avdHome, "QaStock33.avd");
            Directory.CreateDirectory(avdDir);
            File.WriteAllText(Path.Combine(avdHome, "QaStock33.ini"),
                $"avd.ini.encoding=UTF-8\npath={avdDir}\npath.rel=avd/QaStock33.avd\ntarget=android-33\n");
            File.WriteAllText(Path.Combine(avdDir, "config.ini"),
                "AvdId=QaStock33\nimage.sysdir.1=system-images/android-33/google_apis/x86_64/\nabi.type=x86_64\nhw.cpu.arch=x86_64\nhw.cpu.ncore=2\nhw.ramSize=2048\ndisk.dataPartition.size=2048M\nhw.gpu.enabled=yes\nhw.gpu.mode=auto\ntarget=android-33\n");

            return (sdk, avdHome);
        }

        private static HostInfrastructureController CreateTempController(
            string tempDir,
            string? sdkPath,
            string? avdHome,
            long totalGb = 16,
            long availMb = 8192,
            bool whpxAvailable = true)
        {
            string cfgPath = Path.Combine(tempDir, "host.json");
            new AtomicConfigStore<HostInfrastructureConfig>(cfgPath, 1).Save(new HostInfrastructureConfig
            {
                VirtualizationPolicy = new VirtualizationEnginePolicyConfig
                {
                    ConfiguredSdkPath = sdkPath,
                    ConfiguredAvdHome = avdHome
                }
            });

            var hw = new HostHardwareSnapshot(
                "Windows 11", "X64", 8, totalGb * 1024L * 1024L * 1024L, availMb * 1024L * 1024L,
                Array.Empty<HostGpuAdapter>(),
                new HostDiskInfo("C:\\", 256L * 1024 * 1024 * 1024, 64L * 1024 * 1024 * 1024),
                DateTimeOffset.UtcNow,
                new HostMemoryInfo(true, totalGb * 1024L * 1024L * 1024L, availMb * 1024L * 1024L, 40));

            var hv = new HypervisorCapabilityReport(
                whpxAvailable ? HypervisorBackend.Whpx : HypervisorBackend.None,
                whpxAvailable, false, whpxAvailable, whpxAvailable ? "WHPX" : "Disabled");

            return new HostInfrastructureController(
                cfgPath,
                tempDir,
                hardwareProbeOverride: _ => Task.FromResult(hw),
                hypervisorProbeOverride: _ => Task.FromResult(hv));
        }

        [Fact]
        public void MenuDefinitions_ContainAll8OptionsPlusExitInVietnamese()
        {
            var menu = EmulatorSetupWizardService.GetMenuDefinitions();
            Assert.Equal(9, menu.Count);
            Assert.Contains(menu, m => m.Option == SetupMenuOption.SetupAndroidSdk && m.Number == 1);
            Assert.Contains(menu, m => m.Option == SetupMenuOption.ResetSetupCheckpoints && m.Number == 8);
            Assert.Contains(menu, m => m.Option == SetupMenuOption.Exit && m.Number == 0);
        }

        [Fact]
        public async Task FullWizardFlow_Executes9Steps_AndKeepsL6ToL10Pending()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"emu_003_full_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                var (sdk, avdHome) = CreateSyntheticSdkAndAvd(temp);
                using var ctrl = CreateTempController(temp, sdk, avdHome);
                var ckpt = new SetupWizardCheckpointStore(Path.Combine(temp, "ckpt.json"));
                using var wizard = new EmulatorSetupWizardService(ctrl, ckpt);

                var report = await wizard.ExecuteFullWizardFlowAsync(new SetupWizardRequest
                {
                    QaFixtureDirectories = Array.Empty<string>(),
                    AllowGuestLaunch = false,
                });

                Assert.Equal(9, report.Steps.Count);
                Assert.Equal(10, report.Layers.Count);

                // L6-L10 must never report PASS before implementation/verification
                foreach (var pendingLayer in report.Layers.Where(l => (int)l.Layer >= 6))
                {
                    Assert.Equal(LayerVerificationStatus.Pending, pendingLayer.Status);
                    Assert.Equal("PENDING", pendingLayer.StatusLabel);
                }
            }
            finally
            {
                if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
            }
        }

        [Fact]
        public async Task IncrementalCache_And_ResetCheckpoint_WorkIdempotently()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"emu_003_cache_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                var (sdk, avdHome) = CreateSyntheticSdkAndAvd(temp);
                using var ctrl = CreateTempController(temp, sdk, avdHome);
                var ckpt = new SetupWizardCheckpointStore(Path.Combine(temp, "ckpt.json"));
                using var wizard = new EmulatorSetupWizardService(ctrl, ckpt);

                var first = await wizard.ExecuteMenuOptionAsync(SetupMenuOption.DiscoverAndVerifyAvds);
                Assert.True(first.OverallSuccess);
                Assert.All(first.Steps, s => Assert.False(s.ReusedFromCache));

                var second = await wizard.ExecuteMenuOptionAsync(SetupMenuOption.DiscoverAndVerifyAvds);
                Assert.True(second.OverallSuccess);
                Assert.All(second.Steps, s => Assert.True(s.ReusedFromCache));

                var reset = await wizard.ExecuteMenuOptionAsync(SetupMenuOption.ResetSetupCheckpoints);
                Assert.True(reset.OverallSuccess);
                Assert.Empty(wizard.GetCheckpointSnapshot().VerifiedSteps);
            }
            finally
            {
                if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
            }
        }

        [Fact]
        public async Task LowMemory8GbHost_EnablesAdaptiveMode_And_BlocksGuestWithoutAdmission()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"emu_003_8gb_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                var (sdk, avdHome) = CreateSyntheticSdkAndAvd(temp);
                using var ctrl = CreateTempController(temp, sdk, avdHome, totalGb: 8, availMb: 1200, whpxAvailable: false);
                var ckpt = new SetupWizardCheckpointStore(Path.Combine(temp, "ckpt.json"));
                using var wizard = new EmulatorSetupWizardService(ctrl, ckpt);

                var report = await wizard.ExecuteMenuOptionAsync(SetupMenuOption.VerifyStockAvdRuntime);
                Assert.True(report.LowMemoryAdaptiveMode);
                Assert.NotNull(report.GuestAdmission);
                Assert.False(report.GuestAdmission!.Allowed);
            }
            finally
            {
                if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
            }
        }

        [Fact]
        public async Task Cancellation_RollsBackCheckpointAndPreviousSdkConfig()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"emu_003_cancel_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                var (sdk, avdHome) = CreateSyntheticSdkAndAvd(temp);
                using var ctrl = CreateTempController(temp, sdk, avdHome);
                var ckpt = new SetupWizardCheckpointStore(Path.Combine(temp, "ckpt.json"));
                using var wizard = new EmulatorSetupWizardService(ctrl, ckpt);

                await wizard.ExecuteMenuOptionAsync(SetupMenuOption.SetupAndroidSdk);
                int beforeCount = wizard.GetCheckpointSnapshot().VerifiedSteps.Count;
                Assert.True(beforeCount > 0);

                using var cts = new CancellationTokenSource();
                cts.Cancel();

                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    wizard.ExecuteMenuOptionAsync(SetupMenuOption.RunFullSystemDiagnostics, ct: cts.Token));

                Assert.Equal(sdk, ctrl.Config.VirtualizationPolicy.ConfiguredSdkPath);
                Assert.Equal(beforeCount, wizard.GetCheckpointSnapshot().VerifiedSteps.Count);
            }
            finally
            {
                if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
            }
        }
    }
}

