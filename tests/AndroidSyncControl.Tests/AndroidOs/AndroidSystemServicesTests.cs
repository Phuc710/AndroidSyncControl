using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.AndroidOs;
using AndroidSyncControl.Infrastructure.AndroidOs.Packages;
using AndroidSyncControl.Infrastructure.AndroidOs.SystemImage;
using AndroidSyncControl.Infrastructure.AndroidOs.SystemServices;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Host.Discovery;
using AndroidSyncControl.Infrastructure.Host.Resources;
using AndroidSyncControl.Infrastructure.Host.Storage;
using AndroidSyncControl.Infrastructure.Host.Virtualization;
using AndroidSyncControl.Infrastructure.Kernel;
using AndroidSyncControl.Infrastructure.Virtualization;
using Xunit;
using Xunit.Abstractions;

namespace AndroidSyncControl.Tests.AndroidOs
{
    /// <summary>
    /// Comprehensive verification &amp; Release benchmark suite for L4-005 Android System Services Engineering.
    /// Reuses project-owned AndroidBinderFixture &amp; AndroidMemoryFixture and keeps Live Guest Runtime strictly NotTested/BLOCKED.
    /// </summary>
    [Collection("PerformanceBenchmarks")]
    public sealed class AndroidSystemServicesTests
    {
        private readonly ITestOutputHelper _output;

        public AndroidSystemServicesTests(ITestOutputHelper output) => _output = output;

        private static string? FindRepoRoot()
        {
            var dir = new DirectoryInfo(Directory.GetCurrentDirectory());
            while (dir is not null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "AndroidSyncControl.sln")))
                    return dir.FullName;
                dir = dir.Parent;
            }
            return null;
        }

        private static (AndroidSystemServicesService Service, IDisposable Cleanup) CreateStack(
            string tempRoot,
            HostInfrastructureController? hostCtrl = null)
        {
            string sdkDir = Path.Combine(tempRoot, "sdk");
            Directory.CreateDirectory(Path.Combine(sdkDir, "emulator"));
            File.WriteAllText(Path.Combine(sdkDir, "emulator", "emulator.exe"), "stub");
            Directory.CreateDirectory(Path.Combine(sdkDir, "platform-tools"));
            File.WriteAllText(Path.Combine(sdkDir, "platform-tools", "adb.exe"), "stub");

            var storage = new SnapshotIntegrityManager(new StoragePolicyConfig());
            var hv = new HypervisorCapabilityService();
            var sdk = new AndroidSdkDiscoveryService(new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = sdkDir }, hv, hostCtrl);
            var kernel = new KernelImageVerificationService(storage, sdk, hostCtrl);
            var drv = new DeviceDriverCompatibilityService(kernel, sdk, null, hostCtrl);
            var binder = new BinderIpcValidationService(drv, sdk, hostCtrl);
            var avd = new AvdConfigurationService(sdk, hostCtrl);
            var guestMem = new GuestMemoryValidationService(hostCtrl ?? CreateFallbackController(tempRoot), avd, kernel);
            var fs = new GuestFilesystemCompatibilityService(storage, drv, sdk, hostCtrl);
            var sysImg = new SystemImageCompatibilityService(sdk, kernel, drv, fs, hostCtrl);
            var apkInv = new ApkInventoryService(null, hostCtrl);
            var svc = new AndroidSystemServicesService(binder, guestMem, sysImg, apkInv, hostCtrl);

            return (svc, new CompositeDisposable(svc, apkInv, sysImg, fs, guestMem, binder, drv, kernel, sdk));
        }

        private static HostInfrastructureController CreateFallbackController(string tempRoot)
        {
            string cfg = Path.Combine(tempRoot, "fallback-host.json");
            string store = Path.Combine(tempRoot, "fallback-store");
            Directory.CreateDirectory(store);
            var healthySnap = new HostHardwareSnapshot(
                "Windows 11", "X64", 8, 16L * 1024 * 1024 * 1024, 10L * 1024 * 1024 * 1024,
                Array.Empty<HostGpuAdapter>(), new HostDiskInfo("C:\\", 256L * 1024 * 1024 * 1024, 64L * 1024 * 1024 * 1024),
                DateTimeOffset.UtcNow, new HostMemoryInfo(true, 16L * 1024 * 1024 * 1024, 10L * 1024 * 1024 * 1024, 37));
            var ctrl = new HostInfrastructureController(
                cfg, store,
                hardwareProbeOverride: _ => Task.FromResult(healthySnap),
                hypervisorProbeOverride: _ => Task.FromResult(new HypervisorCapabilityReport(HypervisorBackend.Whpx, true, false, true, "WHPX")));
            ctrl.InitializeAsync().GetAwaiter().GetResult();
            return ctrl;
        }

        private sealed class CompositeDisposable : IDisposable
        {
            private readonly IDisposable[] _items;
            public CompositeDisposable(params IDisposable[] items) => _items = items;
            public void Dispose() { foreach (var d in _items) { try { d.Dispose(); } catch { } } }
        }

        [Fact]
        public async Task SystemServices_ProjectOwnedFixtures_StaticVerification_AndPermissionIsolation()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l4_005_fix_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                string imgDir = AndroidBootArchitectureTests.CreateSyntheticBootImageDir(Path.Combine(temp, "img_ok"));
                string repoRoot = FindRepoRoot()!;
                string binderManifest = Path.Combine(repoRoot, "tests", "AndroidBinderFixture", "AndroidManifest.xml");
                string binderAidl = Path.Combine(repoRoot, "tests", "AndroidBinderFixture", "aidl", "com", "androidsynccontrol", "qa", "binder", "IAuthorizedDiagnosticsService.aidl");
                string memManifest = Path.Combine(repoRoot, "tests", "AndroidMemoryFixture", "AndroidManifest.xml");

                using var hostCtrl = CreateFallbackController(temp);
                var (svc, cleanup) = CreateStack(temp, hostCtrl);
                using (cleanup)
                {
                    // 1. Valid project-owned Binder fixture -> ReadyStatic + Runtime=NotTested + PermissionIsolationEnforced=true
                    var repBinder = await svc.EvaluateAsync(
                        imgDir,
                        fixtureManifestPath: binderManifest,
                        aidlContractPath: binderAidl,
                        targetServiceName: "com.androidsynccontrol.qa.binder.AuthorizedBinderService");

                    Assert.Equal(SystemServiceStatus.ReadyStatic, repBinder.OverallStaticStatus);
                    Assert.Equal(DeviceCapabilityState.NotTested, repBinder.RuntimeVerificationState);
                    Assert.True(repBinder.PermissionIsolationEnforced);
                    Assert.True(repBinder.LifecycleVerification.ManifestIsolated);
                    Assert.Equal(6, repBinder.NodeEvaluations.Count);
                    Assert.Equal(6, repBinder.RecomputedNodes.Count);
                    Assert.Empty(repBinder.ReusedNodes);

                    // 2. Valid project-owned Memory fixture
                    var repMem = await svc.EvaluateAsync(imgDir, fixtureManifestPath: memManifest);
                    Assert.Equal(SystemServiceStatus.ReadyStatic, repMem.OverallStaticStatus);
                    Assert.True(repMem.LifecycleVerification.ManifestIsolated);

                    // 3. Unauthorized third-party service target MUST be Blocked with PermissionDenied!
                    var repBlocked = await svc.EvaluateAsync(
                        imgDir,
                        fixtureManifestPath: binderManifest,
                        aidlContractPath: binderAidl,
                        targetServiceName: "com.thirdparty.unauthorized.Service");

                    Assert.Equal(SystemServiceStatus.Blocked, repBlocked.OverallStaticStatus);
                    Assert.False(repBlocked.PermissionIsolationEnforced);
                    Assert.Equal(ServiceFailureCategory.PermissionDenied, repBlocked.PrimaryFailureCategory);

                    // 4. Unauthorized third-party manifest MUST be Blocked!
                    string badManifest = Path.Combine(temp, "bad_manifest.xml");
                    File.WriteAllText(badManifest, "<manifest xmlns:android=\"http://schemas.android.com/apk/res/android\" package=\"com.thirdparty.evil\"><application android:allowBackup=\"true\"><service android:name=\".S\" android:exported=\"true\"/></application></manifest>");
                    var repBadMan = await svc.EvaluateAsync(imgDir, fixtureManifestPath: badManifest);
                    Assert.Equal(SystemServiceStatus.Blocked, repBadMan.OverallStaticStatus);
                }
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }

        [Fact]
        public void SystemServices_FailureClassification_BoundedRing_AndLifecycleTracking()
        {
            Assert.Equal(ServiceFailureCategory.AnrTimeout, FrameworkServiceDiagnostics.ClassifyFailure(null, "ANR in com.androidsynccontrol.qa.binder"));
            Assert.Equal(ServiceFailureCategory.BinderDeadObject, FrameworkServiceDiagnostics.ClassifyFailure(null, "android.os.DeadObjectException on transact"));
            Assert.Equal(ServiceFailureCategory.PermissionDenied, FrameworkServiceDiagnostics.ClassifyFailure(null, "java.lang.SecurityException: Permission denied"));
            Assert.Equal(ServiceFailureCategory.LmkTerminated, FrameworkServiceDiagnostics.ClassifyFailure(137, "Process killed by lowmemorykiller"));
            Assert.Equal(ServiceFailureCategory.PackageVerificationFailed, FrameworkServiceDiagnostics.ClassifyFailure(null, "INSTALL_FAILED_VERIFICATION_FAILURE"));
            Assert.Equal(ServiceFailureCategory.StartupTimeout, FrameworkServiceDiagnostics.ClassifyFailure(null, "Service bind timed out after 5000 ms"));
            Assert.Equal(ServiceFailureCategory.UnhandledCrash, FrameworkServiceDiagnostics.ClassifyFailure(1, "Native SIGSEGV"));

            // Bounded event ring (capacity=16, push 100 lifecycle events -> 16 retained, 0 B alloc)
            var diag = new FrameworkServiceDiagnostics(capacity: 16);
            diag.RecordEvent(new ServiceDiagnosticEvent(10, "ActivityManager", ServiceFailureCategory.None, AppLifecycleStage.Created, "onCreate"));

            long alloc0 = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 100; i++)
            {
                var ev = new ServiceDiagnosticEvent(20 + i, "ActivityManager", ServiceFailureCategory.None, AppLifecycleStage.TrimMemory, "onTrimMemory");
                diag.RecordEvent(in ev);
            }
            long allocDelta = GC.GetAllocatedBytesForCurrentThread() - alloc0;

            diag.RecordEvent(new ServiceDiagnosticEvent(200, "ActivityManager", ServiceFailureCategory.None, AppLifecycleStage.Destroyed, "onDestroy"));

            Assert.Equal(0, allocDelta);
            Assert.Equal(16, diag.GetBoundedEventsSnapshot().Count);
            var stats = diag.GetLifecycleStats();
            Assert.True(stats.HasObserved);
            Assert.Equal(102, stats.Count);
            Assert.Equal(AppLifecycleStage.Destroyed, stats.LatestStage);
        }

        [Fact]
        public async Task SystemServices_IncrementalInvalidation_Concurrency_Backpressure_AndDiagnosticsIntegration()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l4_005_inc_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                string imgDir = AndroidBootArchitectureTests.CreateSyntheticBootImageDir(Path.Combine(temp, "img_inc"));
                string repoRoot = FindRepoRoot()!;
                string binderManifest = Path.Combine(repoRoot, "tests", "AndroidBinderFixture", "AndroidManifest.xml");
                string tempManifest = Path.Combine(temp, "AndroidManifest.xml");
                File.Copy(binderManifest, tempManifest);

                string cfgPath = Path.Combine(temp, "host-cfg.json");
                string storeDir = Path.Combine(temp, "storage");
                Directory.CreateDirectory(storeDir);
                var critSnap = new HostHardwareSnapshot(
                    "Windows 11", "X64", 8, 8L * 1024 * 1024 * 1024, 350L * 1024 * 1024,
                    Array.Empty<HostGpuAdapter>(), new HostDiskInfo("C:\\", 256L * 1024 * 1024 * 1024, 64L * 1024 * 1024 * 1024),
                    DateTimeOffset.UtcNow, new HostMemoryInfo(true, 8L * 1024 * 1024 * 1024, 350L * 1024 * 1024, 96));

                using var ctrl = new HostInfrastructureController(
                    cfgPath, storeDir,
                    hardwareProbeOverride: _ => Task.FromResult(critSnap),
                    hypervisorProbeOverride: _ => Task.FromResult(new HypervisorCapabilityReport(HypervisorBackend.None, false, false, false, "None")));
                await ctrl.InitializeAsync();

                // Background deferral under Critical memory pressure
                var bgRep = await ctrl.SystemServices.EvaluateAsync(imgDir, fixtureManifestPath: tempManifest, isBackgroundOperation: true);
                Assert.True(bgRep.BackgroundWorkDeferred);
                Assert.Equal(SystemServiceStatus.NotTested, bgRep.OverallStaticStatus);

                // Foreground check: Critical Host RAM blocks FrameworkMemoryManagement while Runtime remains NotTested
                var fgRep = await ctrl.SystemServices.EvaluateAsync(imgDir, fixtureManifestPath: tempManifest);
                Assert.Equal(SystemServiceStatus.Blocked, fgRep.OverallStaticStatus);
                Assert.Equal(DeviceCapabilityState.NotTested, fgRep.RuntimeVerificationState);

                // Concurrent warm requests (16x) coalesce cleanly
                var conc = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => ctrl.SystemServices.EvaluateAsync(imgDir, fixtureManifestPath: tempManifest)));
                Assert.All(conc, r => Assert.Empty(r.RecomputedNodes));

                // Incremental invalidation: touch ONLY tempManifest -> recomputes ActivityManagerLifecycle, FrameworkMemoryManagement, PermissionIsolationBoundary, SystemServicesReadiness (4), reuses BinderIpcFoundation & PackageManagerService (2)!
                File.SetLastWriteTimeUtc(tempManifest, File.GetLastWriteTimeUtc(tempManifest).AddSeconds(5));
                var inc = await ctrl.SystemServices.EvaluateAsync(imgDir, fixtureManifestPath: tempManifest);
                Assert.Contains(SystemServiceNodeId.BinderIpcFoundation, inc.ReusedNodes);
                Assert.Contains(SystemServiceNodeId.PackageManagerService, inc.ReusedNodes);
                Assert.Contains(SystemServiceNodeId.ActivityManagerLifecycle, inc.RecomputedNodes);

                // Cancellation
                using var cts = new CancellationTokenSource();
                cts.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ctrl.SystemServices.EvaluateAsync(imgDir, ct: cts.Token));

                // RuntimeDiagnosticService integration exposes SystemServicesReadiness
                var diag = await ctrl.DiagnosticsEngine.RunDiagnosticsAsync();
                Assert.NotEqual(ReadinessState.Ready, diag.SystemServicesReadiness);
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }

        [Fact]
        public async Task SystemServices_ReleaseBenchmark_Latency_Allocation_Cpu_AndLiveReadOnlySdk()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l4_005_bench_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                string imgDir = AndroidBootArchitectureTests.CreateSyntheticBootImageDir(Path.Combine(temp, "img_b"));
                string repoRoot = FindRepoRoot()!;
                string binderManifest = Path.Combine(repoRoot, "tests", "AndroidBinderFixture", "AndroidManifest.xml");
                string binderAidl = Path.Combine(repoRoot, "tests", "AndroidBinderFixture", "aidl", "com", "androidsynccontrol", "qa", "binder", "IAuthorizedDiagnosticsService.aidl");

                using var proc = Process.GetCurrentProcess();
                proc.Refresh();
                TimeSpan cpu0 = proc.TotalProcessorTime;
                var wall = Stopwatch.StartNew();

                using var hostCtrl = CreateFallbackController(temp);
                var (svc, cleanup) = CreateStack(temp, hostCtrl);
                using (cleanup)
                {
                    // Warm-up + Cold benchmark
                    var swCold = Stopwatch.StartNew();
                    var cold = await svc.EvaluateAsync(imgDir, binderManifest, binderAidl, forceRefresh: true);
                    swCold.Stop();
                    Assert.Equal(SystemServiceStatus.ReadyStatic, cold.OverallStaticStatus);

                    // Warm cache hit benchmark (30 iterations)
                    long a0 = GC.GetTotalAllocatedBytes(precise: true);
                    var swWarm = Stopwatch.StartNew();
                    for (int i = 0; i < 30; i++)
                    {
                        var w = await svc.EvaluateAsync(imgDir, binderManifest, binderAidl);
                        Assert.Empty(w.RecomputedNodes);
                    }
                    swWarm.Stop();
                    double warmMs = swWarm.Elapsed.TotalMilliseconds / 30.0;
                    long warmAlloc = (GC.GetTotalAllocatedBytes(precise: true) - a0) / 30;

                    wall.Stop();
                    proc.Refresh();
                    double cpuPct = (proc.TotalProcessorTime - cpu0).TotalMilliseconds / Math.Max(1.0, wall.Elapsed.TotalMilliseconds * Environment.ProcessorCount) * 100.0;
                    double wsMb = proc.WorkingSet64 / (1024.0 * 1024.0);

                    _output.WriteLine($"[L4-005 BENCH] Cold={swCold.Elapsed.TotalMilliseconds:F2} ms | Warm={warmMs:F4} ms/call (Alloc={warmAlloc:N0} B/call) | WorkingSet={wsMb:F1} MB | CpuOverhead={cpuPct:F2}%");
                }
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }
    }
}

