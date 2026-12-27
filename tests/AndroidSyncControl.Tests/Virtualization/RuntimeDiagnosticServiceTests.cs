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
    public sealed class RuntimeDiagnosticServiceTests
    {
        private readonly ITestOutputHelper _output;

        public RuntimeDiagnosticServiceTests(ITestOutputHelper output)
        {
            _output = output;
        }

        private static HostHardwareSnapshot MakeHost(long totalGb = 16, long availMb = 10240, IReadOnlyList<HostGpuAdapter>? gpus = null)
        {
            long totalBytes = totalGb * 1024L * 1024L * 1024L;
            long availBytes = availMb * 1024L * 1024L;
            return new HostHardwareSnapshot(
                "Windows 11", "X64", 12, totalBytes, availBytes,
                gpus ?? new List<HostGpuAdapter>
                {
                    new("Discrete Test GPU", "32.0.15", 4096L * 1024 * 1024, true, GpuClass.Discrete, true, VendorId: 0x10DE, IsDxgiVerified: true),
                },
                new HostDiskInfo("C:\\", 500L * 1024 * 1024 * 1024, 100L * 1024 * 1024 * 1024),
                DateTimeOffset.UtcNow,
                new HostMemoryInfo(true, totalBytes, availBytes, (uint)Math.Clamp((1.0 - (double)availBytes / totalBytes) * 100, 0, 100)),
                new HostCpuInfo("X64", 6, 12, true));
        }

        private static (string SdkDir, string AvdHome, string RootIni, string AvdData) CreateFixture(
            string root, bool withSysImg = true, string gpuMode = "host", bool withBadDisk = false)
        {
            string sdkDir = Path.Combine(root, "sdk");
            Directory.CreateDirectory(Path.Combine(sdkDir, "emulator"));
            File.WriteAllText(Path.Combine(sdkDir, "emulator", "emulator.exe"), "stub");
            Directory.CreateDirectory(Path.Combine(sdkDir, "platform-tools"));
            File.WriteAllText(Path.Combine(sdkDir, "platform-tools", "adb.exe"), "stub");

            if (withSysImg)
            {
                string imgDir = Path.Combine(sdkDir, "system-images", "android-34", "google_apis", "x86_64");
                Directory.CreateDirectory(imgDir);
                byte[] ext4 = new byte[4096];
                ext4[1080] = 0x53; ext4[1081] = 0xEF;
                File.WriteAllBytes(Path.Combine(imgDir, "system.img"), ext4);
            }

            string avdHome = Path.Combine(root, "avd");
            string avdData = Path.Combine(avdHome, "DiagAvd.avd");
            Directory.CreateDirectory(avdData);
            string rootIni = Path.Combine(avdHome, "DiagAvd.ini");
            File.WriteAllText(rootIni, $"path={avdData}\ntarget=android-34\n");
            File.WriteAllText(Path.Combine(avdData, "config.ini"),
                $"abi.type=x86_64\nhw.ramSize=4096\nhw.cpu.ncore=4\nhw.gpu.enabled=yes\nhw.gpu.mode={gpuMode}\nimage.sysdir.1=system-images/android-34/google_apis/x86_64/\n");

            if (withBadDisk)
                File.WriteAllBytes(Path.Combine(avdData, "corrupt.vmdk"), new byte[128]);

            return (sdkDir, avdHome, rootIni, avdData);
        }

        private static Func<string, string, TimeSpan, CancellationToken, Task<ProcessExecutionResult>> MakeRunner(
            ProcessExecutionResult? accelResult = null, int delayMs = 0)
        {
            return async (exe, args, timeout, ct) =>
            {
                if (delayMs > 0) await Task.Delay(delayMs, ct);
                ct.ThrowIfCancellationRequested();
                if (args.Contains("-accel-check"))
                    return accelResult ?? new ProcessExecutionResult(ProcessExecutionStatus.Success, 0, "accel:\n0\nWHPX usable\n", string.Empty);
                if (args.Contains("-version"))
                    return new ProcessExecutionResult(ProcessExecutionStatus.Success, 0, "Android emulator version 37.3.10.0\n", string.Empty);
                return new ProcessExecutionResult(ProcessExecutionStatus.Success, 0, "Android Debug Bridge version 1.0.41\n", string.Empty);
            };
        }

        private static async Task<(HostInfrastructureController Ctrl, RuntimeDiagnosticService Diag, IDisposable Cleanup)> BuildStackAsync(
            string dir,
            VirtualizationEnginePolicyConfig policy,
            HostHardwareSnapshot host,
            HypervisorCapabilityReport hv,
            Func<string, string, TimeSpan, CancellationToken, Task<ProcessExecutionResult>> runner,
            Architecture arch = Architecture.X64,
            TimeSpan? cacheTtl = null)
        {
            Directory.CreateDirectory(dir);
            var ctrl = new HostInfrastructureController(
                Path.Combine(dir, "host.json"), dir,
                hardwareProbeOverride: _ => Task.FromResult(host),
                hypervisorProbeOverride: _ => Task.FromResult(hv));
            await ctrl.InitializeAsync();

            var hvSvc = new HypervisorCapabilityService();
            var sdk = new AndroidSdkDiscoveryService(policy, hvSvc, ctrl, processRunnerOverride: runner, hostArchitectureOverride: arch);
            var avd = new AvdConfigurationService(sdk, ctrl);
            var accel = new HardwareAccelerationVerifier(policy, hvSvc, sdk, avd,
                processRunnerOverride: runner, hypervisorProbeOverride: _ => Task.FromResult(hv), hostArchitectureOverride: arch);
            var storage = new VirtualStorageService(ctrl.StorageManager, sdk, avd, ctrl);
            var gfx = new AdaptiveGraphicsService(policy, ctrl.Config.ResourcePolicy, ctrl, avd, apiProbeOverride: () => new HostGraphicsApiSupport(true, true, true));
            var diag = new RuntimeDiagnosticService(ctrl, sdk, avd, accel, storage, gfx, cacheTtl: cacheTtl);

            return (ctrl, diag, new CompositeDisposable(diag, gfx, storage, accel, sdk, ctrl));
        }

        private sealed class CompositeDisposable : IDisposable
        {
            private readonly IDisposable[] _items;
            public CompositeDisposable(params IDisposable[] items) => _items = items;
            public void Dispose() { foreach (var i in _items) i.Dispose(); }
        }

        [Fact]
        public async Task Diagnostics_ClassifiesSdkMissingImageUnsupportedArchHypervisorConflictMemoryStorageAndGraphics()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l2_006_matrix_{Guid.NewGuid():N}");
            try
            {
                var whpx = new HypervisorCapabilityReport(HypervisorBackend.Whpx, true, false, true, "WHPX active", WhpxApiDllPresent: true);
                var noHv = new HypervisorCapabilityReport(HypervisorBackend.None, false, false, true, "WHPX disabled", WhpxApiDllPresent: false);
                var goodHost = MakeHost(16, 10240);
                var lowRamHost = MakeHost(8, 500);

                // 1. Multiple simultaneous blockers: invalid SDK + low RAM + hypervisor unavailable
                var badSdkPolicy = new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = Path.Combine(tempDir, "missing_sdk") };
                using (var s = (await BuildStackAsync(Path.Combine(tempDir, "c1"), badSdkPolicy, lowRamHost, noHv, MakeRunner())).Cleanup)
                {
                    var (_, diag, _) = await BuildStackAsync(Path.Combine(tempDir, "c1b"), badSdkPolicy, lowRamHost, noHv, MakeRunner());
                    var rep = await diag.RunDiagnosticsAsync();
                    Assert.Equal(ReadinessState.Blocked, rep.OverallReadiness);
                    Assert.Equal(ReadinessState.Blocked, rep.SdkReadiness);
                    Assert.Equal(ReadinessState.Blocked, rep.HardwareAccelerationReadiness);
                    Assert.Equal(ReadinessState.Blocked, rep.MemoryAdmissionReadiness);
                    Assert.True(rep.LowMemoryLightModeActive);
                    Assert.NotNull(rep.PrimaryBlocker);
                    Assert.Contains(rep.Findings, f => f.Category == RootCauseCategory.InvalidEnvironmentConfiguration);
                    Assert.Contains(rep.Findings, f => f.Category == RootCauseCategory.InsufficientMemory);
                    Assert.Contains(rep.Findings, f => f.Category == RootCauseCategory.HardwareVirtualization);
                    diag.Dispose();
                }

                // 2. Missing system image + unsupported architecture
                var f2 = CreateFixture(Path.Combine(tempDir, "c2"), withSysImg: false);
                var p2 = new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = f2.SdkDir, ConfiguredAvdHome = f2.AvdHome };
                var stack2 = await BuildStackAsync(Path.Combine(tempDir, "c2_run"), p2, goodHost, whpx, MakeRunner(), Architecture.X86);
                using (stack2.Cleanup)
                {
                    var rep = await stack2.Diag.RunDiagnosticsAsync(f2.RootIni);
                    Assert.Equal(ReadinessState.Unsupported, rep.OverallReadiness);
                    Assert.Equal(ReadinessState.Unsupported, rep.SystemImageReadiness);
                    Assert.Contains(rep.Findings, f => f.ErrorCode == "L2_ARCH_UNSUPPORTED");
                }

                // 3. Conflicting probe results (native WHPX vs failed emulator -accel-check)
                var f3 = CreateFixture(Path.Combine(tempDir, "c3"), withSysImg: true);
                var p3 = new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = f3.SdkDir, ConfiguredAvdHome = f3.AvdHome };
                var conflictRunner = MakeRunner(new ProcessExecutionResult(ProcessExecutionStatus.ProcessFailure, 1, "accel:\n1\nHypervisor conflict\n", string.Empty));
                var stack3 = await BuildStackAsync(Path.Combine(tempDir, "c3_run"), p3, goodHost, whpx, conflictRunner);
                using (stack3.Cleanup)
                {
                    var rep = await stack3.Diag.RunDiagnosticsAsync(f3.RootIni);
                    Assert.Equal(ReadinessState.Blocked, rep.HardwareAccelerationReadiness);
                    Assert.Contains(rep.Findings, f => f.Category == RootCauseCategory.ConflictingProbe && f.ErrorCode == "L2_ACCEL_CONFLICT");
                }

                // 4. Unsupported graphics backend + storage failure (.vmdk)
                var f4 = CreateFixture(Path.Combine(tempDir, "c4"), withSysImg: true, gpuMode: "obsolete_gl", withBadDisk: true);
                var p4 = new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = f4.SdkDir, ConfiguredAvdHome = f4.AvdHome };
                var stack4 = await BuildStackAsync(Path.Combine(tempDir, "c4_run"), p4, goodHost, whpx, MakeRunner());
                using (stack4.Cleanup)
                {
                    var rep = await stack4.Diag.RunDiagnosticsAsync(f4.RootIni);
                    Assert.Equal(ReadinessState.Unsupported, rep.GraphicsCompatibilityReadiness);
                    Assert.Equal(ReadinessState.Unsupported, rep.StorageAdmissionReadiness);
                    Assert.Contains(rep.Findings, f => f.Category == RootCauseCategory.UnsupportedBackend);
                    Assert.Contains(rep.Findings, f => f.ErrorCode == "L2_AVD_STORAGE_ERROR");
                }
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task Diagnostics_HandlesCancellationTimeoutStaleCacheConcurrencyAndRedactedExport()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l2_006_edge_{Guid.NewGuid():N}");
            try
            {
                var f = CreateFixture(tempDir);
                var policy = new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = f.SdkDir, ConfiguredAvdHome = f.AvdHome };
                var whpx = new HypervisorCapabilityReport(HypervisorBackend.Whpx, true, false, true, "WHPX active", WhpxApiDllPresent: true);
                var goodHost = MakeHost(16, 10240);

                // 1. Timeout handling
                var slowStack = await BuildStackAsync(Path.Combine(tempDir, "slow"), policy, goodHost, whpx, MakeRunner(delayMs: 500));
                using (slowStack.Cleanup)
                {
                    var timeoutRep = await slowStack.Diag.RunDiagnosticsAsync(f.RootIni, overallTimeout: TimeSpan.FromMilliseconds(40));
                    Assert.Equal(ReadinessState.Unknown, timeoutRep.OverallReadiness);
                    Assert.Equal(RootCauseCategory.Timeout, timeoutRep.PrimaryBlocker!.Category);
                }

                // 2. Cancellation + Single-flight concurrency (32 requests -> 1 execution) + Stale cache TTL expiration
                var fastStack = await BuildStackAsync(Path.Combine(tempDir, "fast"), policy, goodHost, whpx, MakeRunner(delayMs: 15), cacheTtl: TimeSpan.FromMilliseconds(80));
                using (fastStack.Cleanup)
                {
                    using (var cts = new CancellationTokenSource())
                    {
                        cts.Cancel();
                        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fastStack.Diag.RunDiagnosticsAsync(f.RootIni, ct: cts.Token));
                    }

                    var tasks = Enumerable.Range(0, 32).Select(_ => fastStack.Diag.RunDiagnosticsAsync(f.RootIni)).ToArray();
                    var res = await Task.WhenAll(tasks);
                    Assert.Equal(1, fastStack.Diag.ExecutedDiagnosticCount);
                    Assert.All(res, r => Assert.Same(res[0], r));
                    Assert.Equal(ReadinessState.Ready, res[0].OverallReadiness);
                    Assert.Equal(RuntimeObservationState.NotStarted, res[0].RuntimeObservation);

                    // Wait for stale cache TTL to expire -> re-executes cleanly
                    await Task.Delay(110);
                    var refreshed = await fastStack.Diag.RunDiagnosticsAsync(f.RootIni);
                    Assert.Equal(2, fastStack.Diag.ExecutedDiagnosticCount);
                    Assert.NotSame(res[0], refreshed);

                    // 3. Redacted export strips user home path & secret tokens
                    string userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                    string sampleText = $"Path={userHome}\\secret_dir token=super_secret_123 password=abc";
                    string redacted = RuntimeDiagnosticService.RedactSensitiveText(sampleText);
                    Assert.DoesNotContain(userHome, redacted, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain("super_secret_123", redacted);
                    Assert.Contains("<USER_HOME>", redacted);
                    Assert.Contains("<REDACTED>", redacted);

                    string json = fastStack.Diag.ExportRedactedDiagnosticJson(refreshed);
                    Assert.Contains("\"OverallReadiness\"", json);
                    Assert.DoesNotContain(userHome, json, StringComparison.OrdinalIgnoreCase);
                }
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task RuntimeDiagnostics_LiveHostAndBenchmark()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l2_006_live_{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(tempDir);
                using var ctrl = new HostInfrastructureController(Path.Combine(tempDir, "host-l206.json"), tempDir);
                await ctrl.InitializeAsync();

                var swCold = Stopwatch.StartNew();
                var report = await ctrl.DiagnosticsEngine.RunDiagnosticsAsync(forceRefresh: true);
                swCold.Stop();

                // Warm-up + 1000 cached calls (same thread for exact allocation)
                for (int i = 0; i < 10; i++) await ctrl.DiagnosticsEngine.RunDiagnosticsAsync(forceRefresh: false);
                long allocStart = GC.GetAllocatedBytesForCurrentThread();
                var swCache = Stopwatch.StartNew();
                for (int i = 0; i < 1000; i++) await ctrl.DiagnosticsEngine.RunDiagnosticsAsync(forceRefresh: false);
                swCache.Stop();
                long allocPerCachedCall = (GC.GetAllocatedBytesForCurrentThread() - allocStart) / 1000;
                double cacheHitUs = (swCache.Elapsed.TotalMilliseconds * 1000.0) / 1000.0;

                // 32 concurrent diagnostic requests
                ctrl.DiagnosticsEngine.InvalidateCache();
                var swConc = Stopwatch.StartNew();
                var concRes = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => ctrl.DiagnosticsEngine.RunDiagnosticsAsync()));
                swConc.Stop();

                _output.WriteLine($"[L2-006-LIVE] Overall={report.OverallReadiness} | RuntimeObs={report.RuntimeObservation} | LightMode={report.LowMemoryLightModeActive}");
                _output.WriteLine($"[L2-006-LIVE] Axes: Cfg={report.ConfigurationIntegrityReadiness} SDK={report.SdkReadiness} Img={report.SystemImageReadiness} AVD={report.AvdConfigurationReadiness} HV={report.HardwareAccelerationReadiness} Mem={report.MemoryAdmissionReadiness} CPU={report.CpuAdmissionReadiness} Stor={report.StorageAdmissionReadiness} GFX={report.GraphicsCompatibilityReadiness}");
                _output.WriteLine($"[L2-006-LIVE] PrimaryBlocker={report.PrimaryBlocker?.ErrorCode} ({report.PrimaryBlocker?.Category}) -> {report.PrimaryBlocker?.Evidence}");
                _output.WriteLine($"[L2-006-LIVE] UILine={report.UiSummaryLine}");
                foreach (var f in report.Findings)
                    _output.WriteLine($"[L2-006-LIVE]   Finding [{f.Severity}] {f.ErrorCode} ({f.Category}/{f.Component}): {f.Evidence}");
                _output.WriteLine($"[L2-006-BENCH] ColdDiagMs={swCold.Elapsed.TotalMilliseconds:F2} | CacheHitUs={cacheHitUs:F2} | AllocPerCachedCall={allocPerCachedCall}B | Concurrent32Ms={swConc.Elapsed.TotalMilliseconds:F2} | L1DiagLogCount={ctrl.Diagnostics.Count}");

                Assert.All(concRes, r => Assert.Same(concRes[0], r));
                Assert.False(string.IsNullOrWhiteSpace(report.UiSummaryLine));
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}

