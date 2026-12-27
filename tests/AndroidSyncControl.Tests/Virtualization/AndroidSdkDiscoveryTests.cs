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
using AndroidSyncControl.Infrastructure.Host.Virtualization;
using AndroidSyncControl.Infrastructure.Virtualization;
using Xunit;
using Xunit.Abstractions;

namespace AndroidSyncControl.Tests.Virtualization
{
    public sealed class AndroidSdkDiscoveryTests
    {
        private readonly ITestOutputHelper _output;

        public AndroidSdkDiscoveryTests(ITestOutputHelper output)
        {
            _output = output;
        }

        private static string CreateFixtureSdk(string rootDir, bool withEmulator = true, bool withAdb = true, string? sysImgAbi = "x86_64", bool withAvd = true)
        {
            string sdkDir = Path.Combine(rootDir, "sdk");
            Directory.CreateDirectory(sdkDir);

            if (withEmulator)
            {
                Directory.CreateDirectory(Path.Combine(sdkDir, "emulator"));
                File.WriteAllText(Path.Combine(sdkDir, "emulator", "emulator.exe"), "stub");
            }
            if (withAdb)
            {
                Directory.CreateDirectory(Path.Combine(sdkDir, "platform-tools"));
                File.WriteAllText(Path.Combine(sdkDir, "platform-tools", "adb.exe"), "stub");
            }
            if (!string.IsNullOrEmpty(sysImgAbi))
            {
                string imgDir = Path.Combine(sdkDir, "system-images", "android-34", "google_apis", sysImgAbi);
                Directory.CreateDirectory(imgDir);
                File.WriteAllText(Path.Combine(imgDir, "system.img"), "stub");
            }
            if (withAvd)
            {
                string avdHome = Path.Combine(rootDir, "avd");
                string avdData = Path.Combine(avdHome, "AVD_01.avd");
                Directory.CreateDirectory(avdData);
                File.WriteAllText(Path.Combine(avdHome, "AVD_01.ini"), $"path={avdData}\ntarget=android-34\n");
                File.WriteAllText(Path.Combine(avdData, "config.ini"), $"abi.type={sysImgAbi ?? "x86_64"}\nhw.ramSize=4096\n");
            }

            return sdkDir;
        }

        private static Task<ProcessExecutionResult> StubSuccessRunner(string exe, string args, TimeSpan timeout, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (args.Contains("-version"))
            {
                return Task.FromResult(new ProcessExecutionResult(
                    ProcessExecutionStatus.Success, 0,
                    "INFO | Android emulator version 35.2.10.0 (build_id 12414864)\nQEMU emulator version 8.2.0\n",
                    string.Empty));
            }
            if (args.Contains("-accel-check"))
            {
                return Task.FromResult(new ProcessExecutionResult(
                    ProcessExecutionStatus.Success, 0,
                    "accel:\n0\nWHPX (10.0.22631) is installed and usable.\naccel\n",
                    string.Empty));
            }
            return Task.FromResult(new ProcessExecutionResult(
                ProcessExecutionStatus.Success, 0,
                "Android Debug Bridge version 1.0.41\nVersion 35.0.2-12147458\n",
                string.Empty));
        }

        [Fact]
        public async Task Discovery_ValidSdkFixture_ReturnsAvailableCapabilitiesAndParsedMetadata()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l2_001_valid_{Guid.NewGuid():N}");
            try
            {
                string sdkDir = CreateFixtureSdk(tempDir);
                string avdHome = Path.Combine(tempDir, "avd");

                using var svc = new AndroidSdkDiscoveryService(
                    policy: new VirtualizationEnginePolicyConfig
                    {
                        ConfiguredSdkPath = sdkDir,
                        ConfiguredAvdHome = avdHome,
                    },
                    processRunnerOverride: StubSuccessRunner,
                    hostArchitectureOverride: Architecture.X64);

                var caps = await svc.DiscoverAsync();

                Assert.Equal(CapabilityState.Available, caps.SdkState);
                Assert.Equal("Configured", caps.SdkResolutionSource);
                Assert.Equal(CapabilityState.Available, caps.EmulatorState);
                Assert.Equal("35.2.10.0", caps.EmulatorVersion);
                Assert.Equal("8.2.0", caps.QemuVersion);
                Assert.Equal(CapabilityState.Available, caps.PlatformToolsState);
                Assert.Equal("1.0.41", caps.PlatformToolsVersion);
                Assert.Equal(CapabilityState.Available, caps.ArchitectureState);
                Assert.Equal(CapabilityState.Available, caps.SystemImagesState);
                Assert.Single(caps.InstalledSystemImages);
                Assert.True(caps.InstalledSystemImages[0].IsHostArchitectureCompatible);
                Assert.Single(caps.AvailableAvds);
                Assert.Equal("AVD_01", caps.AvailableAvds[0].Name);
                Assert.True(caps.AvailableAvds[0].HasConfigIni);
                Assert.Equal(0, caps.EmulatorAccelCheckExitCode);
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task Discovery_MissingSdkMissingToolsInvalidPathAndUnsupportedArch()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l2_001_neg_{Guid.NewGuid():N}");
            try
            {
                // 1. Policy rejects relative & invalid paths
                Assert.Throws<ArgumentException>(() =>
                    new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = @"relative\sdk" }.Validate());
                Assert.Throws<ArgumentOutOfRangeException>(() =>
                    new VirtualizationEnginePolicyConfig { ProbeCommandTimeout = TimeSpan.FromMilliseconds(10) }.Validate());

                // 2. Non-existent configured SDK -> Unavailable (no silent fallback)
                string missingPath = Path.Combine(tempDir, "does_not_exist");
                using (var svcMissing = new AndroidSdkDiscoveryService(
                    policy: new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = missingPath },
                    processRunnerOverride: StubSuccessRunner,
                    envReaderOverride: _ => null))
                {
                    var caps = await svcMissing.DiscoverAsync();
                    Assert.Equal(CapabilityState.Unavailable, caps.SdkState);
                    Assert.Equal(CapabilityState.Unavailable, caps.EmulatorState);
                    Assert.Equal(CapabilityState.Unavailable, caps.PlatformToolsState);
                    Assert.False(caps.IsEngineReady);
                    Assert.NotEmpty(caps.Diagnostics);
                }

                // 3. SDK exists, but missing emulator.exe, adb.exe, and system-images
                string partialSdk = CreateFixtureSdk(tempDir, withEmulator: false, withAdb: false, sysImgAbi: null, withAvd: false);
                using (var svcPartial = new AndroidSdkDiscoveryService(
                    policy: new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = partialSdk, ConfiguredAvdHome = Path.Combine(tempDir, "no_avd") },
                    processRunnerOverride: StubSuccessRunner))
                {
                    var caps = await svcPartial.DiscoverAsync();
                    Assert.Equal(CapabilityState.Available, caps.SdkState);
                    Assert.Equal(CapabilityState.Unavailable, caps.EmulatorState);
                    Assert.Equal(CapabilityState.Unavailable, caps.PlatformToolsState);
                    Assert.Equal(CapabilityState.Unavailable, caps.SystemImagesState);
                    Assert.False(caps.IsEngineReady);
                }

                // 4. Unsupported architecture & mismatched ABI system image
                string armImgSdk = CreateFixtureSdk(Path.Combine(tempDir, "arm"), withEmulator: true, withAdb: true, sysImgAbi: "arm64-v8a", withAvd: false);
                using (var svcArch = new AndroidSdkDiscoveryService(
                    policy: new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = armImgSdk },
                    processRunnerOverride: StubSuccessRunner,
                    hostArchitectureOverride: Architecture.X86))
                {
                    var caps = await svcArch.DiscoverAsync();
                    Assert.Equal(CapabilityState.Unsupported, caps.ArchitectureState);
                    Assert.Equal(CapabilityState.Unsupported, caps.SystemImagesState);
                    Assert.False(caps.IsEngineReady);
                }
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task Discovery_HandlesTimeoutCancellationCacheConsistencyAndConcurrency()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l2_001_conc_{Guid.NewGuid():N}");
            try
            {
                string sdkDir = CreateFixtureSdk(tempDir);

                // 1. Timeout handling
                using (var svcTimeout = new AndroidSdkDiscoveryService(
                    policy: new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = sdkDir },
                    processRunnerOverride: (_, _, _, _) => Task.FromResult(
                        new ProcessExecutionResult(ProcessExecutionStatus.Timeout, null, string.Empty, string.Empty, "Timed out"))))
                {
                    var caps = await svcTimeout.DiscoverAsync();
                    Assert.Equal(CapabilityState.Unknown, caps.EmulatorState);
                    Assert.Equal(CapabilityState.Unknown, caps.PlatformToolsState);
                    Assert.Contains(caps.Diagnostics, d => d.Contains("Timeout", StringComparison.OrdinalIgnoreCase) || d.Contains("timed out", StringComparison.OrdinalIgnoreCase));
                }

                // 2. Cancellation propagation
                using (var svcCancel = new AndroidSdkDiscoveryService(
                    policy: new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = sdkDir },
                    processRunnerOverride: StubSuccessRunner))
                {
                    using var cts = new CancellationTokenSource();
                    cts.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => svcCancel.DiscoverAsync(ct: cts.Token));
                }

                // 3. Single-flight concurrent discovery + cache consistency + explicit invalidation
                using var svcConc = new AndroidSdkDiscoveryService(
                    policy: new VirtualizationEnginePolicyConfig
                    {
                        ConfiguredSdkPath = sdkDir,
                        DiscoveryCacheTtl = TimeSpan.FromMinutes(5),
                    },
                    processRunnerOverride: async (exe, args, timeout, ct) =>
                    {
                        await Task.Delay(25, ct);
                        return await StubSuccessRunner(exe, args, timeout, ct);
                    });

                var tasks = Enumerable.Range(0, 32).Select(_ => svcConc.DiscoverAsync()).ToArray();
                var results = await Task.WhenAll(tasks);

                Assert.Equal(1, svcConc.ExecutedProbeCount);
                Assert.All(results, r => Assert.Same(results[0], r));

                svcConc.InvalidateCache();
                var refreshed = await svcConc.DiscoverAsync();
                Assert.Equal(2, svcConc.ExecutedProbeCount);
                Assert.NotSame(results[0], refreshed);
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task Discovery_IntegratesWithL1HostAdmissionRejection()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l2_001_adm_{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(tempDir);
                string sdkDir = CreateFixtureSdk(tempDir);

                var lowRamHost = new HostHardwareSnapshot(
                    "Windows 11", "X64", 12,
                    7L * 1024 * 1024 * 1024,
                    500L * 1024 * 1024,
                    new List<HostGpuAdapter> { new("Test GPU", "1.0", 4L * 1024 * 1024 * 1024, true, GpuClass.Discrete, true) },
                    new HostDiskInfo("C:\\", 500L * 1024 * 1024 * 1024, 100L * 1024 * 1024 * 1024),
                    DateTimeOffset.UtcNow,
                    new HostMemoryInfo(true, 7L * 1024 * 1024 * 1024, 500L * 1024 * 1024, 93),
                    new HostCpuInfo("X64", 6, 12, true));
                var noHv = new HypervisorCapabilityReport(HypervisorBackend.None, false, false, true, "WHPX disabled");

                using var ctrl = new HostInfrastructureController(
                    Path.Combine(tempDir, "host.json"),
                    tempDir,
                    hardwareProbeOverride: _ => Task.FromResult(lowRamHost),
                    hypervisorProbeOverride: _ => Task.FromResult(noHv));
                await ctrl.InitializeAsync();

                using var svc = new AndroidSdkDiscoveryService(
                    policy: new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = sdkDir },
                    hostController: ctrl,
                    processRunnerOverride: StubSuccessRunner);

                var caps = await svc.DiscoverAsync();
                Assert.NotNull(caps.HostAdmission);
                Assert.False(caps.HostAdmission!.Allowed);
                Assert.False(caps.IsEngineReady);
                Assert.Contains(caps.Diagnostics, d => d.Contains("L1 Host Admission rejected", StringComparison.OrdinalIgnoreCase));
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task AndroidSdkDiscovery_LiveHostDiscoveryAndBenchmark()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l2_001_live_{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(tempDir);
                using var ctrl = new HostInfrastructureController(Path.Combine(tempDir, "host-l2.json"), tempDir);
                await ctrl.InitializeAsync();

                var swCold = Stopwatch.StartNew();
                var liveCaps = await ctrl.SdkDiscovery.DiscoverAsync(forceRefresh: true);
                swCold.Stop();

                // Warm-up + 1000 cache-hit measurements
                for (int i = 0; i < 10; i++) await ctrl.SdkDiscovery.DiscoverAsync(forceRefresh: false);
                var swCache = Stopwatch.StartNew();
                for (int i = 0; i < 1000; i++) await ctrl.SdkDiscovery.DiscoverAsync(forceRefresh: false);
                swCache.Stop();
                double cacheHitUs = (swCache.Elapsed.TotalMilliseconds * 1000.0) / 1000.0;

                _output.WriteLine($"[L2-001-LIVE] SdkState={liveCaps.SdkState} Source={liveCaps.SdkResolutionSource} Root={liveCaps.SdkRootPath}");
                _output.WriteLine($"[L2-001-LIVE] Emulator={liveCaps.EmulatorState} Ver={liveCaps.EmulatorVersion} Qemu={liveCaps.QemuVersion} Path={liveCaps.EmulatorExecutablePath}");
                _output.WriteLine($"[L2-001-LIVE] PlatformTools={liveCaps.PlatformToolsState} Ver={liveCaps.PlatformToolsVersion} Adb={liveCaps.AdbExecutablePath}");
                _output.WriteLine($"[L2-001-LIVE] Arch={liveCaps.ArchitectureState} ({liveCaps.HostArchitecture}) | SysImgs={liveCaps.SystemImagesState} (Count={liveCaps.InstalledSystemImages.Count}) | Avds={liveCaps.AvailableAvds.Count}");
                foreach (var img in liveCaps.InstalledSystemImages)
                    _output.WriteLine($"[L2-001-LIVE]   SysImg: {img.ApiLevel}/{img.Tag}/{img.Abi} Compat={img.IsHostArchitectureCompatible}");
                foreach (var avd in liveCaps.AvailableAvds)
                    _output.WriteLine($"[L2-001-LIVE]   AVD: {avd.Name} Target={avd.Target} Abi={avd.TargetAbi} ConfigIni={avd.HasConfigIni}");
                _output.WriteLine($"[L2-001-LIVE] Hypervisor={liveCaps.HypervisorState} Backend={liveCaps.HypervisorReport?.PreferredBackend} WHPX={liveCaps.HypervisorReport?.WhpxEnabled} AEHD={liveCaps.HypervisorReport?.AehdDetected} AccelExit={liveCaps.EmulatorAccelCheckExitCode}");
                _output.WriteLine($"[L2-001-LIVE] Graphics={liveCaps.GraphicsState} ({liveCaps.RecommendedGraphicsBackend}) | HostAdmission={liveCaps.HostAdmission?.Allowed} ({liveCaps.HostAdmission?.Reason})");
                _output.WriteLine($"[L2-001-LIVE] IsEngineReady={liveCaps.IsEngineReady} | ColdDiscoveryMs={swCold.Elapsed.TotalMilliseconds:F2} | CacheHitUs={cacheHitUs:F2}");
                foreach (var diag in liveCaps.Diagnostics)
                    _output.WriteLine($"[L2-001-LIVE]   Diag: {diag}");

                Assert.Equal(1, ctrl.SdkDiscovery.ExecutedProbeCount);
                Assert.NotNull(liveCaps.HypervisorReport);
                Assert.NotNull(liveCaps.HostAdmission);
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}

