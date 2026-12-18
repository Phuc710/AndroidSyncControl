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
    public sealed class HardwareAccelerationVerifierTests
    {
        private readonly ITestOutputHelper _output;

        public HardwareAccelerationVerifierTests(ITestOutputHelper output)
        {
            _output = output;
        }

        private static (string SdkDir, string AvdHome, string RootIni) CreateFixture(string root)
        {
            string sdkDir = Path.Combine(root, "sdk");
            Directory.CreateDirectory(Path.Combine(sdkDir, "emulator"));
            File.WriteAllText(Path.Combine(sdkDir, "emulator", "emulator.exe"), "stub");
            Directory.CreateDirectory(Path.Combine(sdkDir, "platform-tools"));
            File.WriteAllText(Path.Combine(sdkDir, "platform-tools", "adb.exe"), "stub");
            string imgDir = Path.Combine(sdkDir, "system-images", "android-34", "google_apis", "x86_64");
            Directory.CreateDirectory(imgDir);
            File.WriteAllText(Path.Combine(imgDir, "system.img"), "stub");

            string avdHome = Path.Combine(root, "avd");
            string avdData = Path.Combine(avdHome, "TestAvd.avd");
            Directory.CreateDirectory(avdData);
            string rootIni = Path.Combine(avdHome, "TestAvd.ini");
            File.WriteAllText(rootIni, $"path={avdData}\ntarget=android-34\n");
            File.WriteAllText(Path.Combine(avdData, "config.ini"),
                "abi.type=x86_64\nhw.ramSize=4096\nhw.cpu.ncore=4\nimage.sysdir.1=system-images/android-34/google_apis/x86_64/\n");
            return (sdkDir, avdHome, rootIni);
        }

        private static Func<string, string, TimeSpan, CancellationToken, Task<ProcessExecutionResult>> MakeRunner(
            ProcessExecutionResult accelCheckResult)
        {
            return (exe, args, timeout, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                if (args.Contains("-accel-check")) return Task.FromResult(accelCheckResult);
                if (args.Contains("-version"))
                    return Task.FromResult(new ProcessExecutionResult(ProcessExecutionStatus.Success, 0, "Android emulator version 37.3.10.0\n", string.Empty));
                return Task.FromResult(new ProcessExecutionResult(ProcessExecutionStatus.Success, 0, "Android Debug Bridge version 1.0.41\n", string.Empty));
            };
        }

        [Fact]
        public async Task Acceleration_WhpxAvailable_FirmwareDisabled_LegacyAehd_UnknownAndUnsupportedArch()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l2_003_matrix_{Guid.NewGuid():N}");
            try
            {
                var (sdkDir, avdHome, _) = CreateFixture(tempDir);
                var basePolicy = new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = sdkDir, ConfiguredAvdHome = avdHome };
                var hvSvc = new HypervisorCapabilityService();

                // 1. WHPX Available
                var whpxRunner = MakeRunner(new ProcessExecutionResult(ProcessExecutionStatus.Success, 0, "accel:\n0\nWHPX (10.0.22631) is installed and usable.\naccel\n", string.Empty));
                using (var sdk = new AndroidSdkDiscoveryService(basePolicy, hvSvc, processRunnerOverride: whpxRunner))
                using (var v = new HardwareAccelerationVerifier(basePolicy, hvSvc, sdk, new AvdConfigurationService(sdk),
                    processRunnerOverride: whpxRunner,
                    hypervisorProbeOverride: _ => Task.FromResult(new HypervisorCapabilityReport(HypervisorBackend.Whpx, true, false, true, "WHPX active", WhpxApiDllPresent: true)),
                    hostArchitectureOverride: Architecture.X64))
                {
                    var r = await v.VerifyAsync();
                    Assert.True(r.IsAccelerationVerified);
                    Assert.Equal(HypervisorBackend.Whpx, r.EffectiveBackend);
                    Assert.Equal(AccelerationState.Available, r.WindowsWhpxFeatureState);
                    Assert.Equal(AccelerationState.Available, r.EmulatorBackendState);
                    Assert.True(r.WhpxReadiness.IsWhpxReady);
                    Assert.False(r.IsLegacyBackend);
                    Assert.False(r.HasConflictingProbeResults);
                }

                // 2. WHPX Unavailable + Firmware Virtualization Disabled
                var disabledRunner = MakeRunner(new ProcessExecutionResult(ProcessExecutionStatus.ProcessFailure, 1, "accel:\n1\nVT feature disabled in BIOS/UEFI\n", string.Empty));
                using (var sdk = new AndroidSdkDiscoveryService(basePolicy, hvSvc, processRunnerOverride: disabledRunner))
                using (var v = new HardwareAccelerationVerifier(basePolicy, hvSvc, sdk, new AvdConfigurationService(sdk),
                    processRunnerOverride: disabledRunner,
                    hypervisorProbeOverride: _ => Task.FromResult(new HypervisorCapabilityReport(HypervisorBackend.None, false, false, false, "Disabled", WhpxApiDllPresent: false)),
                    hostArchitectureOverride: Architecture.X64))
                {
                    var r = await v.VerifyAsync();
                    Assert.False(r.IsAccelerationVerified);
                    Assert.Equal(AccelerationState.Disabled, r.FirmwareVirtualizationState);
                    Assert.Equal(AccelerationState.Disabled, r.WindowsWhpxFeatureState);
                    Assert.False(r.WhpxReadiness.IsWhpxReady);
                    Assert.True(r.WhpxReadiness.RequiresRebootAfterEnable);
                    Assert.Contains("BIOS", r.WhpxReadiness.BlockerReason!, StringComparison.OrdinalIgnoreCase);
                }

                // 3. Legacy AEHD Available (allowed by default with warning, rejected when RequireWhpxOverLegacyAehd=true)
                var aehdRunner = MakeRunner(new ProcessExecutionResult(ProcessExecutionStatus.Success, 0, "accel:\n0\nAEHD (version 2.2) is installed and usable.\naccel\n", string.Empty));
                var aehdHv = new HypervisorCapabilityReport(HypervisorBackend.AehdLegacy, false, true, true, "AEHD legacy", WhpxApiDllPresent: false);
                using (var sdk = new AndroidSdkDiscoveryService(basePolicy, hvSvc, processRunnerOverride: aehdRunner))
                using (var v = new HardwareAccelerationVerifier(basePolicy, hvSvc, sdk, new AvdConfigurationService(sdk),
                    processRunnerOverride: aehdRunner,
                    hypervisorProbeOverride: _ => Task.FromResult(aehdHv),
                    hostArchitectureOverride: Architecture.X64))
                {
                    var r = await v.VerifyAsync();
                    Assert.True(r.IsAccelerationVerified);
                    Assert.True(r.IsLegacyBackend);
                    Assert.Equal(HypervisorBackend.AehdLegacy, r.EffectiveBackend);
                    Assert.Equal(AccelerationState.LegacyAvailable, r.EmulatorBackendState);
                    Assert.False(r.WhpxReadiness.IsWhpxReady);
                    Assert.NotEmpty(r.Warnings);
                }

                var strictWhpxPolicy = basePolicy with { RequireWhpxOverLegacyAehd = true };
                using (var sdk = new AndroidSdkDiscoveryService(strictWhpxPolicy, hvSvc, processRunnerOverride: aehdRunner))
                using (var v = new HardwareAccelerationVerifier(strictWhpxPolicy, hvSvc, sdk, new AvdConfigurationService(sdk),
                    processRunnerOverride: aehdRunner,
                    hypervisorProbeOverride: _ => Task.FromResult(aehdHv),
                    hostArchitectureOverride: Architecture.X64))
                {
                    var r = await v.VerifyAsync();
                    Assert.False(r.IsAccelerationVerified);
                    Assert.Contains(r.Errors, e => e.Contains("requires WHPX", StringComparison.OrdinalIgnoreCase));
                }

                // 4. Unknown emulator output format
                var unknownRunner = MakeRunner(new ProcessExecutionResult(ProcessExecutionStatus.Success, 0, "mystery-format-output-xyz", string.Empty));
                using (var sdk = new AndroidSdkDiscoveryService(basePolicy, hvSvc, processRunnerOverride: unknownRunner))
                using (var v = new HardwareAccelerationVerifier(basePolicy, hvSvc, sdk, new AvdConfigurationService(sdk),
                    processRunnerOverride: unknownRunner,
                    hypervisorProbeOverride: _ => Task.FromResult(aehdHv),
                    hostArchitectureOverride: Architecture.X64))
                {
                    var r = await v.VerifyAsync();
                    Assert.Equal(AccelerationState.Unknown, r.EmulatorBackendState);
                    Assert.Null(r.VerifiedEmulatorBackend);
                    Assert.Equal("mystery-format-output-xyz", r.SanitizedEmulatorOutput);
                }

                // 5. Unsupported CPU architecture
                using (var sdk = new AndroidSdkDiscoveryService(basePolicy, hvSvc, processRunnerOverride: whpxRunner, hostArchitectureOverride: Architecture.X86))
                using (var v = new HardwareAccelerationVerifier(basePolicy, hvSvc, sdk, new AvdConfigurationService(sdk),
                    processRunnerOverride: whpxRunner,
                    hypervisorProbeOverride: _ => Task.FromResult(aehdHv),
                    hostArchitectureOverride: Architecture.X86))
                {
                    var r = await v.VerifyAsync();
                    Assert.Equal(AccelerationState.Unsupported, r.CpuArchitectureState);
                    Assert.False(r.IsAccelerationVerified);
                }
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task Acceleration_TimeoutCancellationConflictsPolicyValidationConcurrencyAndPreFlightRamIndependence()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l2_003_edge_{Guid.NewGuid():N}");
            try
            {
                // 1. Invalid policy rejected
                Assert.Throws<ArgumentException>(() =>
                    new VirtualizationEnginePolicyConfig { RequireHardwareAcceleration = true, AllowSoftwareCpuFallback = true }.Validate());
                Assert.Throws<ArgumentOutOfRangeException>(() =>
                    new VirtualizationEnginePolicyConfig { AccelerationCacheTtl = TimeSpan.FromHours(5) }.Validate());

                var (sdkDir, avdHome, rootIni) = CreateFixture(tempDir);
                var policy = new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = sdkDir, ConfiguredAvdHome = avdHome };
                var hvSvc = new HypervisorCapabilityService();

                // 2. Timeout
                var timeoutRunner = MakeRunner(new ProcessExecutionResult(ProcessExecutionStatus.Timeout, null, string.Empty, string.Empty, "Timed out"));
                using (var sdk = new AndroidSdkDiscoveryService(policy, hvSvc, processRunnerOverride: timeoutRunner))
                using (var v = new HardwareAccelerationVerifier(policy, hvSvc, sdk, new AvdConfigurationService(sdk),
                    processRunnerOverride: timeoutRunner,
                    hypervisorProbeOverride: _ => Task.FromResult(new HypervisorCapabilityReport(HypervisorBackend.Whpx, true, false, true, "WHPX", WhpxApiDllPresent: true))))
                {
                    var r = await v.VerifyAsync();
                    Assert.Equal(ProcessExecutionStatus.Timeout, r.EmulatorProbeStatus);
                    Assert.False(r.IsAccelerationVerified);
                }

                // 3. Conflicting capability results (native says WHPX, emulator -accel-check fails)
                var conflictRunner = MakeRunner(new ProcessExecutionResult(ProcessExecutionStatus.ProcessFailure, 1, "accel:\n1\nHypervisor failed to open\n", string.Empty));
                using (var sdk = new AndroidSdkDiscoveryService(policy, hvSvc, processRunnerOverride: conflictRunner))
                using (var v = new HardwareAccelerationVerifier(policy, hvSvc, sdk, new AvdConfigurationService(sdk),
                    processRunnerOverride: conflictRunner,
                    hypervisorProbeOverride: _ => Task.FromResult(new HypervisorCapabilityReport(HypervisorBackend.Whpx, true, false, true, "WHPX", WhpxApiDllPresent: true))))
                {
                    var r = await v.VerifyAsync();
                    Assert.True(r.HasConflictingProbeResults);
                    Assert.Equal(HypervisorBackend.None, r.EffectiveBackend);
                    Assert.False(r.IsAccelerationVerified);
                }

                // 4. Cancellation + Single-flight concurrency (32 tasks -> 1 verification) + Cache Invalidation
                var whpxRunner = MakeRunner(new ProcessExecutionResult(ProcessExecutionStatus.Success, 0, "accel:\n0\nWHPX (10.0) usable.\n", string.Empty));
                using (var sdk = new AndroidSdkDiscoveryService(policy, hvSvc, processRunnerOverride: whpxRunner))
                using (var v = new HardwareAccelerationVerifier(policy, hvSvc, sdk, new AvdConfigurationService(sdk),
                    processRunnerOverride: async (e, a, t, ct) => { await Task.Delay(20, ct); return await whpxRunner(e, a, t, ct); },
                    hypervisorProbeOverride: _ => Task.FromResult(new HypervisorCapabilityReport(HypervisorBackend.Whpx, true, false, true, "WHPX", WhpxApiDllPresent: true))))
                {
                    using var cts = new CancellationTokenSource();
                    cts.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => v.VerifyAsync(ct: cts.Token));

                    var tasks = Enumerable.Range(0, 32).Select(_ => v.VerifyAsync()).ToArray();
                    var res = await Task.WhenAll(tasks);
                    Assert.Equal(1, v.ExecutedVerificationCount);
                    Assert.All(res, item => Assert.Same(res[0], item));

                    v.InvalidateCache();
                    var r2 = await v.VerifyAsync();
                    Assert.Equal(2, v.ExecutedVerificationCount);
                    Assert.NotSame(res[0], r2);
                }

                // 5. Pre-flight: Valid WHPX acceleration with INSUFFICIENT RAM -> AccelerationVerified=True, HostResourcesSufficient=False, CanLaunchNow=False
                var lowRamHost = new HostHardwareSnapshot(
                    "Windows 11", "X64", 12,
                    7L * 1024 * 1024 * 1024, 500L * 1024 * 1024,
                    new List<HostGpuAdapter> { new("NVIDIA RTX 3050", "31.0", 4L * 1024 * 1024 * 1024, true, GpuClass.Discrete, true) },
                    new HostDiskInfo("C:\\", 500L * 1024 * 1024 * 1024, 100L * 1024 * 1024 * 1024),
                    DateTimeOffset.UtcNow,
                    new HostMemoryInfo(true, 7L * 1024 * 1024 * 1024, 500L * 1024 * 1024, 93),
                    new HostCpuInfo("X64", 6, 12, true));
                var whpxHv = new HypervisorCapabilityReport(HypervisorBackend.Whpx, true, false, true, "WHPX active", WhpxApiDllPresent: true);

                using var ctrl = new HostInfrastructureController(
                    Path.Combine(tempDir, "host.json"), tempDir,
                    hardwareProbeOverride: _ => Task.FromResult(lowRamHost),
                    hypervisorProbeOverride: _ => Task.FromResult(whpxHv));
                await ctrl.InitializeAsync();

                using var sdkPre = new AndroidSdkDiscoveryService(policy, hvSvc, ctrl, processRunnerOverride: whpxRunner);
                var avdPre = new AvdConfigurationService(sdkPre, ctrl);
                using var verifierPre = new HardwareAccelerationVerifier(policy, hvSvc, sdkPre, avdPre,
                    processRunnerOverride: whpxRunner,
                    hypervisorProbeOverride: _ => Task.FromResult(whpxHv));

                var preFlight = await verifierPre.EvaluatePreFlightAsync(rootIni);
                Assert.True(preFlight.AccelerationVerified);
                Assert.True(preFlight.ArchitectureCompatible);
                Assert.True(preFlight.ConfigurationValid);
                Assert.False(preFlight.HostResourcesSufficient);
                Assert.True(preFlight.RuntimeCurrentlyBlocked);
                Assert.False(preFlight.CanLaunchNow);
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task HardwareAcceleration_LiveHostVerificationAndBenchmark()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l2_003_live_{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(tempDir);
                using var ctrl = new HostInfrastructureController(Path.Combine(tempDir, "host-l203.json"), tempDir);
                var hostSnap = await ctrl.InitializeAsync();

                var swCold = Stopwatch.StartNew();
                var report = await ctrl.AccelerationVerifier.VerifyAsync(forceRefresh: true);
                swCold.Stop();

                for (int i = 0; i < 10; i++) await ctrl.AccelerationVerifier.VerifyAsync(forceRefresh: false);
                var swCache = Stopwatch.StartNew();
                for (int i = 0; i < 1000; i++) await ctrl.AccelerationVerifier.VerifyAsync(forceRefresh: false);
                swCache.Stop();
                double cacheHitUs = (swCache.Elapsed.TotalMilliseconds * 1000.0) / 1000.0;

                _output.WriteLine($"[L2-003-LIVE] Arch={report.CpuArchitectureState}({report.HostArchitecture}) | FW={report.FirmwareVirtualizationState} | WhpxFeature={report.WindowsWhpxFeatureState} | HvRuntime={report.HypervisorRuntimeState} | EmuBackend={report.EmulatorBackendState}");
                _output.WriteLine($"[L2-003-LIVE] Preferred={report.PreferredBackend} | Detected={report.DetectedBackend} | VerifiedEmu={report.VerifiedEmulatorBackend} | Effective={report.EffectiveBackend} | Legacy={report.IsLegacyBackend} | Verified={report.IsAccelerationVerified} | Conflict={report.HasConflictingProbeResults}");
                _output.WriteLine($"[L2-003-LIVE] EmuVer={report.EmulatorVersion} | ExitCode={report.EmulatorAccelExitCode} | RawOut={report.SanitizedEmulatorOutput}");
                _output.WriteLine($"[L2-003-LIVE] WhpxReady={report.WhpxReadiness.IsWhpxReady} | Blocker={report.WhpxReadiness.BlockerReason}");
                _output.WriteLine($"[L2-003-LIVE] HostRAM={hostSnap.Hardware?.MemoryInfo.AvailablePhysicalBytes / (1024 * 1024)}/{hostSnap.Hardware?.MemoryInfo.TotalPhysicalBytes / (1024 * 1024)}MB | Admission={hostSnap.LastResourceAdmission?.Admission} ({hostSnap.LastResourceAdmission?.DecisionReason})");
                _output.WriteLine($"[L2-003-LIVE] ColdVerifyMs={swCold.Elapsed.TotalMilliseconds:F2} | CacheHitUs={cacheHitUs:F2}");

                Assert.Equal(1, ctrl.AccelerationVerifier.ExecutedVerificationCount);
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}

