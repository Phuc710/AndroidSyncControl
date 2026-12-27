using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Host.Discovery;
using AndroidSyncControl.Infrastructure.Host.Storage;
using AndroidSyncControl.Infrastructure.Host.Virtualization;
using AndroidSyncControl.Infrastructure.Virtualization;
using Xunit;
using Xunit.Abstractions;

namespace AndroidSyncControl.Tests.Virtualization
{
    public sealed class AvdConfigurationTests
    {
        private readonly ITestOutputHelper _output;

        public AvdConfigurationTests(ITestOutputHelper output)
        {
            _output = output;
        }

        private static HostHardwareSnapshot MakeHost(long totalGb, long availMb, IReadOnlyList<HostGpuAdapter>? gpus = null)
        {
            long totalBytes = totalGb * 1024L * 1024L * 1024L;
            long availBytes = availMb * 1024L * 1024L;
            return new HostHardwareSnapshot(
                "Windows 11", "X64", 12, totalBytes, availBytes,
                gpus ?? new List<HostGpuAdapter>
                {
                    new("NVIDIA GeForce RTX 3050", "31.0.15", 4L * 1024 * 1024 * 1024, true, GpuClass.Discrete, true),
                },
                new HostDiskInfo("C:\\", 500L * 1024 * 1024 * 1024, 100L * 1024 * 1024 * 1024),
                DateTimeOffset.UtcNow,
                new HostMemoryInfo(true, totalBytes, availBytes, (uint)Math.Clamp((1.0 - (double)availBytes / totalBytes) * 100, 0, 100)),
                new HostCpuInfo("X64", 6, 12, true));
        }

        private static Task<ProcessExecutionResult> StubRunner(string exe, string args, TimeSpan t, CancellationToken ct)
        {
            if (args.Contains("-version"))
                return Task.FromResult(new ProcessExecutionResult(ProcessExecutionStatus.Success, 0, "Android emulator version 37.3.10.0\n", string.Empty));
            if (args.Contains("-accel-check"))
                return Task.FromResult(new ProcessExecutionResult(ProcessExecutionStatus.Success, 0, "accel:\n0\nWHPX usable\n", string.Empty));
            return Task.FromResult(new ProcessExecutionResult(ProcessExecutionStatus.Success, 0, "Android Debug Bridge version 1.0.41\n", string.Empty));
        }

        private static (string SdkDir, string AvdHome, string AvdDataDir, string RootIni) CreateFixture(
            string root, string avdName, string configIniContent, string sysImgAbi = "x86_64", bool createSysImg = true, bool createConfigIni = true)
        {
            string sdkDir = Path.Combine(root, "sdk");
            Directory.CreateDirectory(Path.Combine(sdkDir, "emulator"));
            File.WriteAllText(Path.Combine(sdkDir, "emulator", "emulator.exe"), "stub");
            Directory.CreateDirectory(Path.Combine(sdkDir, "platform-tools"));
            File.WriteAllText(Path.Combine(sdkDir, "platform-tools", "adb.exe"), "stub");

            if (createSysImg)
            {
                string imgDir = Path.Combine(sdkDir, "system-images", "android-34", "google_apis", sysImgAbi);
                Directory.CreateDirectory(imgDir);
                File.WriteAllText(Path.Combine(imgDir, "system.img"), "stub");
            }

            string avdHome = Path.Combine(root, "avd");
            string avdData = Path.Combine(avdHome, $"{avdName}.avd");
            Directory.CreateDirectory(avdData);
            string rootIni = Path.Combine(avdHome, $"{avdName}.ini");
            File.WriteAllText(rootIni, $"path={avdData}\ntarget=android-34\n");

            if (createConfigIni)
                File.WriteAllText(Path.Combine(avdData, "config.ini"), configIniContent);

            return (sdkDir, avdHome, avdData, rootIni);
        }

        [Fact]
        public async Task AvdValidation_ValidConfigPreservesUnknownKeysAndPassesAllDimensions()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l2_002_valid_{Guid.NewGuid():N}");
            try
            {
                string cfg = """
                    # Standard AVD config
                    abi.type=x86_64
                    hw.cpu.arch=x86_64
                    hw.cpu.ncore=4
                    hw.ramSize=4096M
                    hw.lcd.width=1080
                    hw.lcd.height=2400
                    hw.lcd.density=420
                    disk.dataPartition.size=6G
                    hw.gpu.enabled=yes
                    hw.gpu.mode=auto
                    image.sysdir.1=system-images\android-34\google_apis\x86_64\
                    custom.vendor.key=preserve_me_123
                    """;
                var (sdkDir, avdHome, _, _) = CreateFixture(tempDir, "Standard_Test_AVD", cfg);

                var goodHost = MakeHost(16, 10240);
                var whpx = new HypervisorCapabilityReport(HypervisorBackend.Whpx, true, false, true, "WHPX active");
                using var ctrl = new HostInfrastructureController(
                    Path.Combine(tempDir, "host.json"), tempDir,
                    hardwareProbeOverride: _ => Task.FromResult(goodHost),
                    hypervisorProbeOverride: _ => Task.FromResult(whpx));
                await ctrl.InitializeAsync();

                using var sdk = new AndroidSdkDiscoveryService(
                    new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = sdkDir, ConfiguredAvdHome = avdHome },
                    hostController: ctrl, processRunnerOverride: StubRunner, hostArchitectureOverride: Architecture.X64);
                var svc = new AvdConfigurationService(sdk, ctrl);

                var reports = await svc.ValidateAllDiscoveredAvdsAsync();
                Assert.Single(reports);
                var r = reports[0];

                Assert.Equal(AvdValidationStatus.Valid, r.ConfigurationStatus);
                Assert.Equal(AvdValidationStatus.Valid, r.ImageCompatibilityStatus);
                Assert.Equal(AvdValidationStatus.Valid, r.ArchitectureCompatibilityStatus);
                Assert.Equal(AvdValidationStatus.Valid, r.ResourceCompatibilityStatus);
                Assert.Equal(CapabilityState.Available, r.GraphicsStatus);
                Assert.Equal("host", r.RecommendedGraphicsBackend);
                Assert.Equal(4096, r.Configuration.ConfiguredRamMb);
                Assert.Equal(6144, r.Configuration.DataPartitionSizeMb);
                Assert.Equal("preserve_me_123", r.Configuration.UnknownKeys["custom.vendor.key"]);
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task AvdValidation_MissingCorruptedInvalidMemoryMissingImageAndUnsupportedAbi()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l2_002_neg_{Guid.NewGuid():N}");
            try
            {
                // 1. Missing config.ini
                var f1 = CreateFixture(Path.Combine(tempDir, "t1"), "NoCfg", "", createConfigIni: false);
                using (var sdk = new AndroidSdkDiscoveryService(new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = f1.SdkDir, ConfiguredAvdHome = f1.AvdHome }, processRunnerOverride: StubRunner))
                {
                    var r = (await new AvdConfigurationService(sdk).ValidateAllDiscoveredAvdsAsync())[0];
                    Assert.Equal(AvdValidationStatus.Invalid, r.ConfigurationStatus);
                    Assert.Equal(AvdValidationStatus.Invalid, r.OverallStatus);
                }

                // 2. Corrupted config.ini + invalid RAM/vCPU
                var f2 = CreateFixture(Path.Combine(tempDir, "t2"), "BadVals", "NOT_A_KEY_VALUE\nabi.type=x86_64\nhw.ramSize=-128\nhw.cpu.ncore=abc\n");
                using (var sdk = new AndroidSdkDiscoveryService(new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = f2.SdkDir, ConfiguredAvdHome = f2.AvdHome }, processRunnerOverride: StubRunner))
                {
                    var r = (await new AvdConfigurationService(sdk).ValidateAllDiscoveredAvdsAsync())[0];
                    Assert.Equal(AvdValidationStatus.Invalid, r.ConfigurationStatus);
                    Assert.NotEmpty(r.Errors);
                }

                // 3. Missing system image + unsupported ABI + ArmBridge name skepticism
                var f3 = CreateFixture(Path.Combine(tempDir, "t3"), "FakeArmBridge", "abi.type=arm64-v8a\nhw.ramSize=4096\nhw.cpu.ncore=4\nimage.sysdir.1=system-images/android-34/google_apis/arm64-v8a/\n", createSysImg: false);
                using (var sdk = new AndroidSdkDiscoveryService(new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = f3.SdkDir, ConfiguredAvdHome = f3.AvdHome }, processRunnerOverride: StubRunner, hostArchitectureOverride: Architecture.X64))
                {
                    var r = (await new AvdConfigurationService(sdk).ValidateAllDiscoveredAvdsAsync())[0];
                    Assert.Equal(AvdValidationStatus.Unsupported, r.ArchitectureCompatibilityStatus);
                    Assert.Equal(AvdValidationStatus.Invalid, r.ImageCompatibilityStatus);
                    Assert.Equal(AvdValidationStatus.Unsupported, r.OverallStatus);
                }

                // 4. ArmBridge name with x86_64 ABI produces explicit skepticism warning
                var f4 = CreateFixture(Path.Combine(tempDir, "t4"), "Aosp14_ArmBridge_x86_64", "abi.type=x86_64\nhw.ramSize=4096\nhw.cpu.ncore=4\nimage.sysdir.1=system-images/android-34/google_apis/x86_64/\n");
                using (var sdk = new AndroidSdkDiscoveryService(new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = f4.SdkDir, ConfiguredAvdHome = f4.AvdHome }, processRunnerOverride: StubRunner, hostArchitectureOverride: Architecture.X64))
                {
                    var r = (await new AvdConfigurationService(sdk).ValidateAllDiscoveredAvdsAsync())[0];
                    Assert.Contains(r.Warnings, w => w.Contains("not assumed from profile name", StringComparison.OrdinalIgnoreCase));
                }
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task AvdValidation_ValidGpuCapabilityIsIndependentOfRejectedRamAdmission_AndUnknownGpuHandled()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l2_002_gpu_{Guid.NewGuid():N}");
            try
            {
                string cfg = "abi.type=x86_64\nhw.ramSize=4096\nhw.cpu.ncore=4\nimage.sysdir.1=system-images/android-34/google_apis/x86_64/\n";
                var (sdkDir, avdHome, _, _) = CreateFixture(tempDir, "AvdGpuTest", cfg);

                // 1. Discrete RTX GPU + Low RAM (500 MB free) -> RuntimeBlocked for RAM, BUT GraphicsStatus MUST remain Available ("host")!
                var lowRamGoodGpu = MakeHost(totalGb: 8, availMb: 500);
                var whpx = new HypervisorCapabilityReport(HypervisorBackend.Whpx, true, false, true, "WHPX active");
                using (var ctrl = new HostInfrastructureController(
                    Path.Combine(tempDir, "h1.json"), tempDir,
                    hardwareProbeOverride: _ => Task.FromResult(lowRamGoodGpu),
                    hypervisorProbeOverride: _ => Task.FromResult(whpx)))
                {
                    await ctrl.InitializeAsync();
                    using var sdk = new AndroidSdkDiscoveryService(new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = sdkDir, ConfiguredAvdHome = avdHome }, hostController: ctrl, processRunnerOverride: StubRunner);
                    var r = (await new AvdConfigurationService(sdk, ctrl).ValidateAllDiscoveredAvdsAsync())[0];

                    Assert.Equal(AvdValidationStatus.Valid, r.ConfigurationStatus);
                    Assert.Equal(AvdValidationStatus.RuntimeBlocked, r.ResourceCompatibilityStatus);
                    Assert.Equal(AvdValidationStatus.RuntimeBlocked, r.OverallStatus);
                    Assert.False(r.HostAdmission!.Allowed);
                    Assert.Equal(CapabilityState.Available, r.GraphicsStatus);
                    Assert.Equal("host", r.RecommendedGraphicsBackend);
                }

                // 2. Unknown GPU (0 adapters) -> GraphicsStatus == Unknown
                var noGpuHost = MakeHost(totalGb: 16, availMb: 10240, gpus: Array.Empty<HostGpuAdapter>());
                using (var ctrl2 = new HostInfrastructureController(
                    Path.Combine(tempDir, "h2.json"), tempDir,
                    hardwareProbeOverride: _ => Task.FromResult(noGpuHost),
                    hypervisorProbeOverride: _ => Task.FromResult(whpx)))
                {
                    await ctrl2.InitializeAsync();
                    using var sdk2 = new AndroidSdkDiscoveryService(new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = sdkDir, ConfiguredAvdHome = avdHome }, hostController: ctrl2, processRunnerOverride: StubRunner);
                    var r2 = (await new AvdConfigurationService(sdk2, ctrl2).ValidateAllDiscoveredAvdsAsync())[0];

                    Assert.Equal(CapabilityState.Unknown, r2.GraphicsStatus);
                }
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task AvdValidation_ConcurrencyChangeDetectionSnapshotCompatAndNoUnauthorizedMutation()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l2_002_life_{Guid.NewGuid():N}");
            try
            {
                string cfg = "abi.type=x86_64\nhw.ramSize=4096\nhw.cpu.ncore=4\nimage.sysdir.1=system-images/android-34/google_apis/x86_64/\ncustom.keep=orig\n";
                var (sdkDir, avdHome, avdData, rootIni) = CreateFixture(tempDir, "ManagedAvd", cfg);
                string cfgPath = Path.Combine(avdData, "config.ini");

                // Write a valid managed snapshot manifest matching config.ini
                string snapDir = Path.Combine(avdData, "snapshots", "clean_boot");
                var snapMgr = new SnapshotIntegrityManager();
                snapMgr.WriteManifest(snapDir, "clean_boot", "37.3.10.0", "system-images/android-34/google_apis/x86_64/", cfgPath);

                using var sdk = new AndroidSdkDiscoveryService(
                    new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = sdkDir, ConfiguredAvdHome = avdHome },
                    processRunnerOverride: StubRunner);
                var svc = new AvdConfigurationService(sdk);

                // 1. Concurrent validation (24 parallel tasks) -> consistent & read-only
                var tasks = Enumerable.Range(0, 24).Select(_ => svc.ValidateAvdIniPathAsync(rootIni)).ToArray();
                var results = await Task.WhenAll(tasks);
                string origSha = results[0].Configuration.ConfigSha256!;
                Assert.All(results, r => Assert.Equal(origSha, r.Configuration.ConfigSha256));
                Assert.Equal(1, results[0].SnapshotCompatibility.CompatibleSnapshots);
                Assert.False(results[0].SnapshotCompatibility.CleanBootRecommended);

                // 2. Unauthorized mutation rejected (AVD not in ownedAvdNames)
                await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                    svc.ApplyApprovedConfigUpdateAsync("ManagedAvd", avdData, new Dictionary<string, string> { ["hw.ramSize"] = "2048" }, new[] { "OtherAvd" }));
                Assert.Equal(origSha, AvdConfigurationService.ParseIniFileSafe(cfgPath).FileSha256);

                // 3. Approved update creates backup, preserves unknown key, invalidates cache, and flags snapshot incompatible
                await Task.Delay(30); // ensure mtime ticks advance on Windows filesystem
                await svc.ApplyApprovedConfigUpdateAsync("ManagedAvd", avdData, new Dictionary<string, string> { ["hw.ramSize"] = "2048" }, new[] { "ManagedAvd" });
                var afterUpdate = await svc.ValidateAvdIniPathAsync(rootIni);
                Assert.NotEqual(origSha, afterUpdate.Configuration.ConfigSha256);
                Assert.Equal(2048, afterUpdate.Configuration.ConfiguredRamMb);
                Assert.Equal("orig", afterUpdate.Configuration.UnknownKeys["custom.keep"]);
                Assert.True(afterUpdate.SnapshotCompatibility.CleanBootRecommended);
                Assert.Equal(1, afterUpdate.SnapshotCompatibility.IncompatibleSnapshots);

                // 4. Safe rollback restores original config & snapshot compatibility
                await Task.Delay(30);
                Assert.True(svc.TryRollbackConfig(avdData));
                var afterRollback = await svc.ValidateAvdIniPathAsync(rootIni);
                Assert.Equal(origSha, afterRollback.Configuration.ConfigSha256);
                Assert.Equal(4096, afterRollback.Configuration.ConfiguredRamMb);
                Assert.False(afterRollback.SnapshotCompatibility.CleanBootRecommended);
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task AvdConfiguration_LiveHostValidationReadOnlyAndBenchmark()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l2_002_live_{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(tempDir);
                using var ctrl = new HostInfrastructureController(Path.Combine(tempDir, "host-l202.json"), tempDir);
                await ctrl.InitializeAsync();

                var swCold = Stopwatch.StartNew();
                var reports = await ctrl.AvdConfiguration.ValidateAllDiscoveredAvdsAsync(forceRefresh: true);
                swCold.Stop();

                // Warm-up + 200 cached validation measurements
                for (int i = 0; i < 5; i++) await ctrl.AvdConfiguration.ValidateAllDiscoveredAvdsAsync(forceRefresh: false);
                var swCached = Stopwatch.StartNew();
                for (int i = 0; i < 200; i++) await ctrl.AvdConfiguration.ValidateAllDiscoveredAvdsAsync(forceRefresh: false);
                swCached.Stop();
                double cachedMs = swCached.Elapsed.TotalMilliseconds / 200.0;

                _output.WriteLine($"[L2-002-LIVE] DiscoveredAvds={reports.Count} | ColdValidationMs={swCold.Elapsed.TotalMilliseconds:F2} | CachedValidationMs={cachedMs:F3}");
                foreach (var r in reports)
                {
                    // Verify read-only invariant: config.ini SHA unchanged
                    string shaAfter = r.Configuration.ConfigIniPath is not null
                        ? AvdConfigurationService.ParseIniFileSafe(r.Configuration.ConfigIniPath).FileSha256 ?? ""
                        : "";
                    Assert.Equal(r.Configuration.ConfigSha256 ?? "", shaAfter);

                    _output.WriteLine($"[L2-002-LIVE] AVD={r.AvdName} | Overall={r.OverallStatus} | Cfg={r.ConfigurationStatus} | Img={r.ImageCompatibilityStatus} | Arch={r.ArchitectureCompatibilityStatus} | Res={r.ResourceCompatibilityStatus} | HV={r.HypervisorStatus} | GPU={r.GraphicsStatus}({r.RecommendedGraphicsBackend})");
                    _output.WriteLine($"[L2-002-LIVE]   Spec: Target={r.Configuration.TargetApi} ABI={r.Configuration.GuestAbi} RAM={r.Configuration.ConfiguredRamMb}MB vCPU={r.Configuration.ConfiguredVcpuCores} LCD={r.Configuration.DisplayWidthPx}x{r.Configuration.DisplayHeightPx}@{r.Configuration.DisplayDensityDpi}dpi DataPart={r.Configuration.DataPartitionSizeMb}MB GpuMode={r.Configuration.GpuMode} UnknownKeys={r.Configuration.UnknownKeys.Count}");
                    _output.WriteLine($"[L2-002-LIVE]   Admission={r.HostAdmission?.Allowed} ({r.HostAdmission?.Reason}) | Snapshots={r.SnapshotCompatibility.TotalSnapshotsFound} (Compat={r.SnapshotCompatibility.CompatibleSnapshots}, Incompat={r.SnapshotCompatibility.IncompatibleSnapshots})");
                    foreach (var w in r.Warnings) _output.WriteLine($"[L2-002-LIVE]   Warn: {w}");
                    foreach (var e in r.Errors) _output.WriteLine($"[L2-002-LIVE]   Err: {e}");
                }
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}

