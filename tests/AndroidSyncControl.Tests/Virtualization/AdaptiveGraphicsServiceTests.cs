using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Host.Discovery;
using AndroidSyncControl.Infrastructure.Host.Monitoring;
using AndroidSyncControl.Infrastructure.Host.Virtualization;
using AndroidSyncControl.Infrastructure.Virtualization;
using Xunit;
using Xunit.Abstractions;

namespace AndroidSyncControl.Tests.Virtualization
{
    public sealed class AdaptiveGraphicsServiceTests
    {
        private readonly ITestOutputHelper _output;

        public AdaptiveGraphicsServiceTests(ITestOutputHelper output)
        {
            _output = output;
        }

        private static HostHardwareSnapshot MakeHost(IReadOnlyList<HostGpuAdapter> gpus, long totalGb = 16, long availMb = 10240)
        {
            long totalBytes = totalGb * 1024L * 1024L * 1024L;
            long availBytes = availMb * 1024L * 1024L;
            return new HostHardwareSnapshot(
                "Windows 11", "X64", 12, totalBytes, availBytes, gpus,
                new HostDiskInfo("C:\\", 500L * 1024 * 1024 * 1024, 100L * 1024 * 1024 * 1024),
                DateTimeOffset.UtcNow,
                new HostMemoryInfo(true, totalBytes, availBytes, (uint)Math.Clamp((1.0 - (double)availBytes / totalBytes) * 100, 0, 100)),
                new HostCpuInfo("X64", 6, 12, true));
        }

        private static readonly HostGraphicsApiSupport AllApis = new(true, true, true);

        [Fact]
        public async Task Graphics_IntegratedDiscreteMultiAdapterSoftwareUnknownAndMissingDriver()
        {
            var policy = new VirtualizationEnginePolicyConfig();

            // 1. Integrated GPU on high-memory-pressure host -> angle_indirect + SharedMemoryPressureRisk=True
            var igpu = new HostGpuAdapter("Integrated APU", "31.0.1", 512L * 1024 * 1024, false, GpuClass.Integrated, true,
                SharedSystemMemoryBytes: 3800L * 1024 * 1024, VendorId: 0x1002, DeviceId: 0x1638, IsSoftwareAdapter: false, IsDxgiVerified: true);
            using (var svc = new AdaptiveGraphicsService(policy,
                hardwareOverride: _ => Task.FromResult(MakeHost(new[] { igpu }, totalGb: 8, availMb: 700)),
                apiProbeOverride: () => AllApis))
            {
                var r = await svc.DiscoverCapabilitiesAsync();
                Assert.Equal(GraphicsBackendState.Available, r.OverallGraphicsState);
                Assert.True(r.HasIntegratedGpu);
                Assert.False(r.HasDiscreteGpu);
                Assert.Equal("angle_indirect", r.RecommendedBackend);
                Assert.True(r.SharedMemoryPressureRisk);
            }

            // 2. Multiple adapters (Integrated + Discrete + Software) -> selects Discrete as primary, backend = host
            var dgpu = new HostGpuAdapter("Discrete GPU", "32.0.15", 4096L * 1024 * 1024, true, GpuClass.Discrete, true,
                SharedSystemMemoryBytes: 3800L * 1024 * 1024, VendorId: 0x10DE, DeviceId: 0x25A2, IsSoftwareAdapter: false, IsDxgiVerified: true);
            var swGpu = new HostGpuAdapter("Microsoft Basic Render Driver", "", 0, false, GpuClass.VirtualOrSoftware, true,
                SharedSystemMemoryBytes: 3800L * 1024 * 1024, VendorId: 0x1414, DeviceId: 0x008C, IsSoftwareAdapter: true, IsDxgiVerified: true);
            using (var svc = new AdaptiveGraphicsService(policy,
                hardwareOverride: _ => Task.FromResult(MakeHost(new[] { igpu, dgpu, swGpu })),
                apiProbeOverride: () => AllApis))
            {
                var r = await svc.DiscoverCapabilitiesAsync();
                Assert.Equal(GraphicsBackendState.Available, r.OverallGraphicsState);
                Assert.Equal(3, r.Adapters.Count);
                Assert.Equal("Discrete GPU", r.PrimaryHardwareAdapter!.Name);
                Assert.True(r.HasDiscreteGpu);
                Assert.True(r.HasIntegratedGpu);
                Assert.False(r.HasOnlySoftwareAdapters);
                Assert.Equal("host", r.RecommendedBackend);
                Assert.False(r.SharedMemoryPressureRisk);
            }

            // 3. Software-only adapter: Unsupported by default, SoftwareFallbackOnly when policy explicitly allows
            using (var svcStrict = new AdaptiveGraphicsService(policy with { AllowSoftwareGraphicsFallback = false },
                hardwareOverride: _ => Task.FromResult(MakeHost(new[] { swGpu })),
                apiProbeOverride: () => AllApis))
            {
                var r = await svcStrict.DiscoverCapabilitiesAsync();
                Assert.Equal(GraphicsBackendState.Unsupported, r.OverallGraphicsState);
                Assert.True(r.HasOnlySoftwareAdapters);
            }

            using (var svcAllow = new AdaptiveGraphicsService(policy with { AllowSoftwareGraphicsFallback = true },
                hardwareOverride: _ => Task.FromResult(MakeHost(new[] { swGpu })),
                apiProbeOverride: () => AllApis))
            {
                var r = await svcAllow.DiscoverCapabilitiesAsync();
                Assert.Equal(GraphicsBackendState.SoftwareFallbackOnly, r.OverallGraphicsState);
            }

            // 4. Unknown GPU (0 adapters)
            using (var svcUnknown = new AdaptiveGraphicsService(policy,
                hardwareOverride: _ => Task.FromResult(MakeHost(Array.Empty<HostGpuAdapter>())),
                apiProbeOverride: () => AllApis))
            {
                var r = await svcUnknown.DiscoverCapabilitiesAsync();
                Assert.Equal(GraphicsBackendState.Unknown, r.OverallGraphicsState);
            }

            // 5. Driver capability unavailable (not DXGI verified & empty DriverVersion)
            var noDrvGpu = new HostGpuAdapter("Unverified GPU", "", 4096L * 1024 * 1024, true, GpuClass.Discrete, false, IsDxgiVerified: false);
            using (var svcNoDrv = new AdaptiveGraphicsService(policy,
                hardwareOverride: _ => Task.FromResult(MakeHost(new[] { noDrvGpu })),
                apiProbeOverride: () => AllApis))
            {
                var r = await svcNoDrv.DiscoverCapabilitiesAsync();
                Assert.False(r.DriverAvailable);
                Assert.Equal(GraphicsBackendState.Unavailable, r.OverallGraphicsState);
            }
        }

        [Fact]
        public async Task Graphics_UnsupportedBackendIndependentRamAdmissionConcurrencyCacheCancellationAndMissingTelemetry()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l2_005_avd_{Guid.NewGuid():N}");
            try
            {
                string sdkDir = Path.Combine(tempDir, "sdk");
                Directory.CreateDirectory(Path.Combine(sdkDir, "emulator"));
                File.WriteAllText(Path.Combine(sdkDir, "emulator", "emulator.exe"), "stub");
                Directory.CreateDirectory(Path.Combine(sdkDir, "platform-tools"));
                File.WriteAllText(Path.Combine(sdkDir, "platform-tools", "adb.exe"), "stub");
                string imgDir = Path.Combine(sdkDir, "system-images", "android-34", "google_apis", "x86_64");
                Directory.CreateDirectory(imgDir);
                File.WriteAllText(Path.Combine(imgDir, "system.img"), "stub");

                string avdHome = Path.Combine(tempDir, "avd");
                string avdGoodData = Path.Combine(avdHome, "GoodGpuAvd.avd");
                string avdBadData = Path.Combine(avdHome, "BadGpuAvd.avd");
                Directory.CreateDirectory(avdGoodData);
                Directory.CreateDirectory(avdBadData);

                string goodIni = Path.Combine(avdHome, "GoodGpuAvd.ini");
                string badIni = Path.Combine(avdHome, "BadGpuAvd.ini");
                File.WriteAllText(goodIni, $"path={avdGoodData}\ntarget=android-34\n");
                File.WriteAllText(badIni, $"path={avdBadData}\ntarget=android-34\n");

                string goodCfgPath = Path.Combine(avdGoodData, "config.ini");
                File.WriteAllText(goodCfgPath, "abi.type=x86_64\nhw.ramSize=4096\nhw.cpu.ncore=4\nhw.gpu.enabled=yes\nhw.gpu.mode=host\nimage.sysdir.1=system-images/android-34/google_apis/x86_64/\n");
                File.WriteAllText(Path.Combine(avdBadData, "config.ini"), "abi.type=x86_64\nhw.ramSize=4096\nhw.cpu.ncore=4\nhw.gpu.enabled=yes\nhw.gpu.mode=obsolete_legacy_gl\nimage.sysdir.1=system-images/android-34/google_apis/x86_64/\n");
                string origSha = AvdConfigurationService.ParseIniFileSafe(goodCfgPath).FileSha256!;

                // Discrete GPU + Low RAM (500 MB free)
                var dgpu = new HostGpuAdapter("Discrete GPU", "32.0.15", 4096L * 1024 * 1024, true, GpuClass.Discrete, true, VendorId: 0x10DE, IsDxgiVerified: true);
                var lowRamHost = MakeHost(new[] { dgpu }, totalGb: 8, availMb: 500);
                var whpx = new HypervisorCapabilityReport(HypervisorBackend.Whpx, true, false, true, "WHPX active", WhpxApiDllPresent: true);

                using var ctrl = new HostInfrastructureController(
                    Path.Combine(tempDir, "host.json"), tempDir,
                    hardwareProbeOverride: _ => Task.FromResult(lowRamHost),
                    hypervisorProbeOverride: _ => Task.FromResult(whpx));
                await ctrl.InitializeAsync();

                var policy = new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = sdkDir, ConfiguredAvdHome = avdHome };
                using var sdk = new AndroidSdkDiscoveryService(policy, hostController: ctrl,
                    processRunnerOverride: (_, a, _, _) => Task.FromResult(new ProcessExecutionResult(ProcessExecutionStatus.Success, 0, "Android emulator version 37.3.10.0\n", string.Empty)));
                var avdCfg = new AvdConfigurationService(sdk, ctrl);
                using var gfx = new AdaptiveGraphicsService(policy, ctrl.Config.ResourcePolicy, ctrl, avdCfg, apiProbeOverride: () => AllApis);

                // 1. Cancellation propagates cleanly
                using (var cts = new CancellationTokenSource())
                {
                    cts.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => gfx.DiscoverCapabilitiesAsync(ct: cts.Token));
                }

                // 2. Concurrent discovery (32 parallel tasks -> single probe) + Cache invalidation
                var concTasks = Enumerable.Range(0, 32).Select(_ => gfx.DiscoverCapabilitiesAsync()).ToArray();
                var concRes = await Task.WhenAll(concTasks);
                Assert.Equal(1, gfx.ExecutedDiscoveryCount);
                Assert.All(concRes, c => Assert.Same(concRes[0], c));

                // 3. Missing telemetry values MUST remain Unavailable (never fake 0 / fake FPS)
                var tel = concRes[0].Telemetry;
                Assert.Equal(MetricAvailability.Unavailable, tel.UtilizationAvailability);
                Assert.Null(tel.GpuUtilizationPercent);
                Assert.Equal(MetricAvailability.Unavailable, tel.DedicatedVramAvailability);
                Assert.Null(tel.DedicatedVramUsedMb);
                Assert.Equal(MetricAvailability.Unavailable, tel.FrameTimeAvailability);
                Assert.Null(tel.FrameTimeMs);

                gfx.InvalidateCache();
                await gfx.DiscoverCapabilitiesAsync();
                Assert.Equal(2, gfx.ExecutedDiscoveryCount);

                // 4. Independent GPU compatibility (True) even while Host RAM admission is Rejected (False); config.ini untouched
                var goodCompat = await gfx.EvaluateAvdCompatibilityAsync(goodIni);
                Assert.True(goodCompat.IsGpuCompatible);
                Assert.Equal("host", goodCompat.VerifiedCompatibleBackend);
                Assert.False(goodCompat.IsHostMemoryAdmissionApproved);
                Assert.Equal(origSha, AvdConfigurationService.ParseIniFileSafe(goodCfgPath).FileSha256);

                // 5. Unsupported AVD graphics backend rejected clearly
                var badCompat = await gfx.EvaluateAvdCompatibilityAsync(badIni);
                Assert.False(badCompat.IsGpuCompatible);
                Assert.Equal(GraphicsBackendState.Unsupported, badCompat.ConfiguredBackendState);
                Assert.NotEmpty(badCompat.Errors);
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task AdaptiveGraphics_LiveDxgiDiscoveryAndBenchmark()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l2_005_live_{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(tempDir);

                // 1. Direct DXGI vs Registry timing comparison
                var swReg = Stopwatch.StartNew();
                var regAdapters = HostHardwareDiscovery.QueryGpuAdaptersFromRegistry();
                swReg.Stop();

                var swDxgi = Stopwatch.StartNew();
                var dxgiAdapters = HostHardwareDiscovery.QueryGpuAdaptersFromDxgi(regAdapters);
                swDxgi.Stop();

                // 2. Cold & cached AdaptiveGraphicsService discovery + managed allocation measurement
                using var ctrl = new HostInfrastructureController(Path.Combine(tempDir, "host-l205.json"), tempDir);
                await ctrl.InitializeAsync();

                var swCold = Stopwatch.StartNew();
                var cap = await ctrl.GraphicsService.DiscoverCapabilitiesAsync(forceRefresh: true);
                swCold.Stop();

                // Warm-up + 1000 cached queries (same thread for exact managed allocation)
                for (int i = 0; i < 10; i++) await ctrl.GraphicsService.DiscoverCapabilitiesAsync(forceRefresh: false);
                long allocStart = GC.GetAllocatedBytesForCurrentThread();
                var swCache = Stopwatch.StartNew();
                for (int i = 0; i < 1000; i++) await ctrl.GraphicsService.DiscoverCapabilitiesAsync(forceRefresh: false);
                swCache.Stop();
                long allocPerCachedCall = (GC.GetAllocatedBytesForCurrentThread() - allocStart) / 1000;
                double cacheHitUs = (swCache.Elapsed.TotalMilliseconds * 1000.0) / 1000.0;

                // 3. Concurrent query behavior (32 parallel tasks)
                ctrl.GraphicsService.InvalidateCache();
                var swConc = Stopwatch.StartNew();
                var concRes = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => ctrl.GraphicsService.DiscoverCapabilitiesAsync()));
                swConc.Stop();

                _output.WriteLine($"[L2-005-LIVE] RegistryMs={swReg.Elapsed.TotalMilliseconds:F2} (Count={regAdapters.Count}) | DxgiMs={swDxgi.Elapsed.TotalMilliseconds:F2} (Count={dxgiAdapters.Count})");
                _output.WriteLine($"[L2-005-LIVE] Overall={cap.OverallGraphicsState} | Recommended={cap.RecommendedBackend} | Primary={cap.PrimaryHardwareAdapter?.Name} | DriverAvail={cap.DriverAvailable} | SharedMemRisk={cap.SharedMemoryPressureRisk}");
                _output.WriteLine($"[L2-005-LIVE] HostAPIs: DXGI={cap.SupportedHostApis.DxgiAvailable}, OpenGL={cap.SupportedHostApis.OpenGlAvailable}, VulkanLoader={cap.SupportedHostApis.VulkanLoaderAvailable}");
                _output.WriteLine($"[L2-005-LIVE] SupportedBackends=[{string.Join(", ", cap.SupportedEmulatorBackends)}]");
                foreach (var a in cap.Adapters)
                    _output.WriteLine($"[L2-005-LIVE]   GPU: '{a.Name}' Class={a.Classification} Vendor=0x{a.VendorId:X4} Dev=0x{a.DeviceId:X4} DedVRAM={a.AdapterRamBytes / (1024 * 1024)}MB SharedMem={a.SharedSystemMemoryBytes / (1024 * 1024)}MB Drv='{a.DriverVersion}' SW={a.IsSoftwareAdapter} DXGI={a.IsDxgiVerified}");
                _output.WriteLine($"[L2-005-LIVE] Telemetry: Util={cap.Telemetry.UtilizationAvailability} VRAM={cap.Telemetry.DedicatedVramAvailability} FrameTime={cap.Telemetry.FrameTimeAvailability}");
                _output.WriteLine($"[L2-005-LIVE] ColdDiscoverMs={swCold.Elapsed.TotalMilliseconds:F2} | CacheHitUs={cacheHitUs:F2} | AllocPerCachedCall={allocPerCachedCall}B | Concurrent32Ms={swConc.Elapsed.TotalMilliseconds:F2}");

                Assert.NotEmpty(dxgiAdapters);
                Assert.True(cap.SupportedHostApis.DxgiAvailable);
                Assert.Equal(GraphicsBackendState.Available, cap.OverallGraphicsState);
                Assert.All(concRes, r => Assert.Same(concRes[0], r));
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}

