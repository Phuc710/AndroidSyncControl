using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.AndroidOs.Boot;
using AndroidSyncControl.Infrastructure.AndroidOs.Configuration;
using AndroidSyncControl.Infrastructure.AndroidOs.Packages;
using AndroidSyncControl.Infrastructure.AndroidOs.Performance;
using AndroidSyncControl.Infrastructure.AndroidOs.SystemServices;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Host.Configuration;
using AndroidSyncControl.Infrastructure.Host.Discovery;
using AndroidSyncControl.Infrastructure.Host.Monitoring;
using AndroidSyncControl.Infrastructure.Host.Processes;
using AndroidSyncControl.Infrastructure.Host.Resources;
using AndroidSyncControl.Infrastructure.Host.Storage;
using AndroidSyncControl.Infrastructure.Host.Virtualization;
using AndroidSyncControl.Infrastructure.Kernel;
using AndroidSyncControl.Infrastructure.Virtualization;
using Xunit;

namespace AndroidSyncControl.Tests.AndroidOs
{
    /// <summary>
    /// Full 20-scenario Unified Runtime Integration Test Matrix for TASK-L4-007.
    /// Verifies end-to-end orchestration across L1 HostInfrastructureController, L2 RuntimeDiagnosticService,
    /// L3 Kernel/Binder/Memory services, and L4 Build/SystemImage/Boot/Packages/Config/SystemServices/Performance.
    /// </summary>
    public sealed class UnifiedRuntimeIntegrationTests
    {
        private static HostHardwareSnapshot MakeHardware(long totalGb = 16, long availMb = 10_240, string arch = "X64")
            => new(
                "Windows 11", arch, 8, totalGb * 1024L * 1024L * 1024L, availMb * 1024L * 1024L,
                new[] { new HostGpuAdapter("Test GPU", "31.0", 2L * 1024 * 1024 * 1024, true, GpuClass.Discrete, true) },
                new HostDiskInfo("C:\\", 256L * 1024 * 1024 * 1024, 64L * 1024 * 1024 * 1024),
                DateTimeOffset.UtcNow,
                new HostMemoryInfo(true, totalGb * 1024L * 1024L * 1024L, availMb * 1024L * 1024L,
                    (uint)Math.Clamp(100 - (availMb * 100 / (totalGb * 1024)), 0, 100)));

        private static string CreateValidSdk(string root, bool withSystemImage = true)
        {
            string sdk = Path.Combine(root, "sdk");
            Directory.CreateDirectory(Path.Combine(sdk, "emulator"));
            File.WriteAllText(Path.Combine(sdk, "emulator", "emulator.exe"), "stub");
            Directory.CreateDirectory(Path.Combine(sdk, "platform-tools"));
            File.WriteAllText(Path.Combine(sdk, "platform-tools", "adb.exe"), "stub");
            if (withSystemImage)
            {
                AndroidBootArchitectureTests.CreateSyntheticBootImageDir(
                    Path.Combine(sdk, "system-images", "android-33", "google_apis", "x86_64"));
            }
            return sdk;
        }

        [Fact]
        public async Task Case01_02_03_04_05_06_07_Config_Sdk_SysImg_Arch_Apk_Ram_Graphics()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l4_007_m1_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                string sdkDir = CreateValidSdk(temp, withSystemImage: true);
                string cfgPath = Path.Combine(temp, "host.json");
                string storeDir = Path.Combine(temp, "store");
                Directory.CreateDirectory(storeDir);

                // Case 01: Valid development configuration & end-to-end static pipeline
                using (var ctrl = new HostInfrastructureController(cfgPath, storeDir,
                    hardwareProbeOverride: _ => Task.FromResult(MakeHardware(16, 10_240)),
                    hypervisorProbeOverride: _ => Task.FromResult(new HypervisorCapabilityReport(HypervisorBackend.Whpx, true, false, true, "WHPX"))))
                {
                    var initSnap = await ctrl.InitializeAsync();
                    Assert.Equal(HostInitializationState.Ready, initSnap.InitState);

                    var cfg = ctrl.Config with
                    {
                        VirtualizationPolicy = ctrl.Config.VirtualizationPolicy with { ConfiguredSdkPath = sdkDir }
                    };
                    using var isolatedCfgSvc = new SystemConfigurationService(
                        new AtomicConfigStore<HostInfrastructureConfig>(cfgPath, 1), ctrl, envReaderOverride: _ => null);
                    var commit = await isolatedCfgSvc.TryCommitConfigurationAsync(cfg);
                    Assert.True(commit.Committed, commit.Message);

                    var cfgRep = await isolatedCfgSvc.ValidateConfigurationAsync(configOverride: cfg);
                    Assert.Equal(ConfigurationValidationStatus.Valid, cfgRep.OverallStaticStatus);

                    // Case 05: Incompatible APK fixture (arm64-only against x86_64 API 33 baseline)
                    string sysImgPath = Path.Combine(sdkDir, "system-images", "android-33", "google_apis", "x86_64");
                    var imgRep = await ctrl.SystemImageValidator.EvaluateSystemImageAsync(sysImgPath);
                    string apkDir = Path.Combine(temp, "apks");
                    Directory.CreateDirectory(apkDir);
                    string arm64Xapk = Path.Combine(apkDir, "arm64_only.xapk");
                    using (var z = ZipFile.Open(arm64Xapk, ZipArchiveMode.Create))
                    {
                        using (var mw = new StreamWriter(z.CreateEntry("manifest.json").Open()))
                            mw.Write("""{"package_name":"com.androidsynccontrol.qa.arm64","version_name":"1.0","version_code":1,"min_sdk_version":24,"split_apks":[{"file":"base.apk"},{"file":"split_config.arm64_v8a.apk"}]}""");
                        z.CreateEntry("base.apk").Open().Dispose();
                        z.CreateEntry("split_config.arm64_v8a.apk").Open().Dispose();
                    }
                    var apkRep = await ctrl.ApkInventory.ScanDirectoryAsync(apkDir, imgRep);
                    Assert.Equal(ApkCompatibilityStatus.IncompatibleAbi, apkRep.CompatibilityAssessments.Single().Status);
                }

                // Case 02 & 07: Invalid SDK path & Invalid graphics policy
                var store = new AtomicConfigStore<HostInfrastructureConfig>(Path.Combine(temp, "bad-cfg.json"), 1);
                using (var cfgSvc = new SystemConfigurationService(store, envReaderOverride: _ => null))
                {
                    var badSdkCfg = new HostInfrastructureConfig
                    {
                        VirtualizationPolicy = new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = Path.Combine(temp, "missing_sdk") }
                    };
                    var sdkRes = await cfgSvc.ValidateConfigurationAsync(configOverride: badSdkCfg);
                    Assert.Equal(ConfigurationValidationStatus.Invalid, sdkRes.OverallStaticStatus);
                    Assert.Contains(sdkRes.Findings, f => f.RuleCode == "L4_CFG_SDK_MISSING_DIR");

                    var badGfxCfg = new HostInfrastructureConfig
                    {
                        ResourcePolicy = new ResourcePolicyConfig { PreferredDiscreteGpuBackend = "swiftshader_indirect" },
                        VirtualizationPolicy = new VirtualizationEnginePolicyConfig { AllowSoftwareGraphicsFallback = false }
                    };
                    var gfxRes = await cfgSvc.ValidateConfigurationAsync(configOverride: badGfxCfg);
                    Assert.Equal(ConfigurationValidationStatus.Conflicting, gfxRes.OverallStaticStatus);
                    Assert.Contains(gfxRes.Findings, f => f.RuleCode == "L4_CFG_GFX_SW_CONFLICT");
                }

                // Case 03: Missing system image
                string emptySdk = CreateValidSdk(Path.Combine(temp, "noimg"), withSystemImage: false);
                using (var sdkSvc = new AndroidSdkDiscoveryService(new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = emptySdk }))
                {
                    var caps = await sdkSvc.DiscoverAsync(forceRefresh: true);
                    Assert.Equal(CapabilityState.Unavailable, caps.SystemImagesState);
                }

                // Case 04: Unsupported architecture (32-bit X86 host)
                using (var ctrlX86 = new HostInfrastructureController(Path.Combine(temp, "x86.json"), storeDir,
                    hardwareProbeOverride: _ => Task.FromResult(MakeHardware(16, 8192, arch: "X86")),
                    hypervisorProbeOverride: _ => Task.FromResult(new HypervisorCapabilityReport(HypervisorBackend.None, false, false, false, "None"))))
                {
                    await ctrlX86.InitializeAsync();
                    var diag = await ctrlX86.DiagnosticsEngine.RunDiagnosticsAsync();
                    Assert.NotEqual(ReadinessState.Ready, diag.OverallReadiness);
                }

                // Case 06: Insufficient host RAM (350 MB free)
                using (var ctrlLow = new HostInfrastructureController(Path.Combine(temp, "low.json"), storeDir,
                    hardwareProbeOverride: _ => Task.FromResult(MakeHardware(8, 350)),
                    hypervisorProbeOverride: _ => Task.FromResult(new HypervisorCapabilityReport(HypervisorBackend.Whpx, true, false, true, "WHPX"))))
                {
                    var lowSnap = await ctrlLow.InitializeAsync();
                    Assert.Equal(AdmissionDecision.Rejected, lowSnap.LastResourceAdmission?.Admission);
                }
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }

        [Fact]
        public async Task Case08_09_10_11_12_13_14_Cancel_RepeatInit_Concurrency_GenInv_StaleSession_Exit_PartialFail()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l4_007_m2_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                string storeDir = Path.Combine(temp, "store");
                Directory.CreateDirectory(storeDir);

                // Case 08: Initialization cancellation propagates OperationCanceledException
                using (var ctrl = new HostInfrastructureController(Path.Combine(temp, "c8.json"), storeDir))
                {
                    using var cts = new CancellationTokenSource();
                    cts.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ctrl.InitializeAsync(cts.Token));
                }

                // Case 09 & 10 & 11: Repeated initialization, 16 concurrent diagnostics, config generation invalidation
                using (var ctrl = new HostInfrastructureController(Path.Combine(temp, "c9.json"), storeDir,
                    hardwareProbeOverride: _ => Task.FromResult(MakeHardware(16, 10_240)),
                    hypervisorProbeOverride: _ => Task.FromResult(new HypervisorCapabilityReport(HypervisorBackend.Whpx, true, false, true, "WHPX"))))
                {
                    var s1 = await ctrl.InitializeAsync();
                    var s2 = await ctrl.InitializeAsync();
                    Assert.Equal(s1.InitState, s2.InitState);

                    var diagTasks = Enumerable.Range(0, 16).Select(_ => ctrl.DiagnosticsEngine.RunDiagnosticsAsync()).ToArray();
                    var diagAll = await Task.WhenAll(diagTasks);
                    Assert.All(diagAll, d => Assert.NotNull(d));
                    Assert.Equal(1, ctrl.DiagnosticsEngine.ExecutedDiagnosticCount);

                    long g0 = ctrl.SystemConfiguration.CurrentGeneration;
                    var r0 = await ctrl.SystemConfiguration.ValidateConfigurationAsync();
                    long g1 = ctrl.SystemConfiguration.NotifyConfigurationMutated();
                    var r1 = await ctrl.SystemConfiguration.ValidateConfigurationAsync();
                    Assert.True(g1 > g0);
                    Assert.Equal(g1, r1.ConfigurationGeneration);
                }

                // Case 12 & 13: Stale runtime session evidence rejected & Process unexpected exit
                var reducer = new BootTimelineReducer(32);
                reducer.StartSession(1, BootMode.ColdBoot, 1000);
                reducer.IngestEvent(new BootTimelineEvent(1, 1100, BootMilestoneId.EmulatorProcessStarted, "proc"));
                reducer.IngestEvent(new BootTimelineEvent(1, 5000, BootMilestoneId.FrameworkReadiness, "fw"));
                reducer.IngestEvent(new BootTimelineEvent(1, 6000, BootMilestoneId.AndroidBootCompletion, "sysprop"));
                Assert.Equal(BootVerificationStatus.Passed, reducer.GetSnapshot().BootCompletion);

                reducer.StartSession(2, BootMode.ColdBoot, 10_000);
                Assert.Equal(BootEventIngestOutcome.RejectedOldSession,
                    reducer.IngestEvent(new BootTimelineEvent(1, 10_200, BootMilestoneId.AndroidBootCompletion, "stale")));
                reducer.IngestEvent(new BootTimelineEvent(2, 10_300, BootMilestoneId.EmulatorProcessStarted, "proc", IsProcessExit: true, ExitCode: -1));
                Assert.Equal(BootFailureClassification.ProcessUnexpectedExit, reducer.GetSnapshot().FailureClassification);

                // Case 14: Partial initialization failure (corrupted primary config + no valid backup)
                string badCfg = Path.Combine(temp, "corrupt.json");
                File.WriteAllText(badCfg, "{ NOT_VALID_JSON !!!");
                using (var ctrlBad = new HostInfrastructureController(badCfg, storeDir))
                {
                    var failSnap = await ctrlBad.InitializeAsync();
                    Assert.Equal(HostInitializationState.Failed, failSnap.InitState);
                }
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }

        [Fact]
        public async Task Case15_16_17_18_19_20_Shutdown_RepeatDispose_Cleanup_Pressure_Overflow_UiLifecycle()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l4_007_m3_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                string storeDir = Path.Combine(temp, "store");
                Directory.CreateDirectory(storeDir);

                double usedPct = 60.0;
                HostHardwareSnapshot DynamicProbe(CancellationToken _)
                {
                    long total = 16L * 1024 * 1024 * 1024;
                    long avail = (long)(total * (1.0 - usedPct / 100.0));
                    return MakeHardware(16, avail / (1024 * 1024));
                }

                // Case 15, 16, 17, 18, 19, 20
                var ctrl = new HostInfrastructureController(Path.Combine(temp, "c15.json"), storeDir,
                    hardwareProbeOverride: c => Task.FromResult(DynamicProbe(c)),
                    hypervisorProbeOverride: _ => Task.FromResult(new HypervisorCapabilityReport(HypervisorBackend.Whpx, true, false, true, "WHPX")));

                var notifications = new List<HostInfrastructureStatusSnapshot>();
                ctrl.StatusChanged += snap => { lock (notifications) notifications.Add(snap); };
                await ctrl.InitializeAsync();

                // Case 18: Memory pressure transition via unified L1/L4 canonical hysteresis
                Assert.Equal(MemoryPressureLevel.Normal, ctrl.FrameworkPerformance.MemoryEvaluator.UpdateWithHysteresis(60.0));
                Assert.Equal(MemoryPressureLevel.High, ctrl.FrameworkPerformance.MemoryEvaluator.UpdateWithHysteresis(86.0));
                Assert.Equal(MemoryPressureLevel.High, ctrl.FrameworkPerformance.MemoryEvaluator.UpdateWithHysteresis(83.0)); // hysteresis holds
                Assert.Equal(MemoryPressureLevel.Moderate, ctrl.FrameworkPerformance.MemoryEvaluator.UpdateWithHysteresis(80.0));

                // Case 19: Bounded telemetry overflow (push 1,000 samples into 512-cap HostMetricsRingBuffer & 256-cap FrameTimingAnalyzer)
                for (int i = 0; i < 1000; i++)
                {
                    ctrl.Metrics.Record(new HostMetricSample(DateTimeOffset.UtcNow, 15.0, 4000, 12000, 14.0, 0));
                    ctrl.FrameworkPerformance.FrameAnalyzer.RecordFrame(new FrameSample(i, 14.0));
                }
                Assert.Equal(ctrl.Metrics.Capacity, ctrl.Metrics.Count);
                Assert.Equal(ctrl.FrameworkPerformance.FrameAnalyzer.Capacity, ctrl.FrameworkPerformance.FrameAnalyzer.GetSnapshot().ValidSampleCount);

                // Case 17: Ownership-safe cleanup via canonical StartInstanceAsync -> StopInstanceAsync
                var psi = new ProcessStartInfo("cmd.exe", "/c ping -n 10 127.0.0.1 >nul") { CreateNoWindow = true, UseShellExecute = false };
                var (handle, adm) = await ctrl.StartInstanceAsync(
                    "qa-owned-1", storeDir, psi, (_, _) => Task.FromResult(true),
                    new GuestResourceRequest(), additionalStorageBytes: 0, requireHypervisor: true);
                Assert.True(adm.Allowed);
                Assert.NotNull(handle);
                Assert.True(await ctrl.StopInstanceAsync("qa-owned-1"));

                // Case 15: Shutdown during active diagnostics
                ctrl.StartMonitoring();
                var diagTask = ctrl.DiagnosticsEngine.RunDiagnosticsAsync();
                await ctrl.StopMonitoringAsync();
                await diagTask;

                // Case 20: UI notification lifecycle delivered without subscriber exception leaking
                Assert.NotEmpty(notifications);

                // Case 16: Repeated disposal is idempotent and throws ObjectDisposedException on subsequent calls
                ctrl.Dispose();
                ctrl.Dispose();
                await Assert.ThrowsAsync<ObjectDisposedException>(() => ctrl.InitializeAsync());
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }
    }
}
