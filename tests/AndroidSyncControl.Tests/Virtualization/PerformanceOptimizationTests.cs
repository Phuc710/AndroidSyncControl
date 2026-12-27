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
using AndroidSyncControl.Infrastructure.Host.Resources;
using AndroidSyncControl.Infrastructure.Host.Storage;
using AndroidSyncControl.Infrastructure.Host.Virtualization;
using AndroidSyncControl.Infrastructure.Virtualization;
using Xunit;
using Xunit.Abstractions;

namespace AndroidSyncControl.Tests.Virtualization
{
    [Collection("PerformanceBenchmarks")]
    public sealed class PerformanceOptimizationTests
    {
        private readonly ITestOutputHelper _output;

        public PerformanceOptimizationTests(ITestOutputHelper output)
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
                    new("AMD Radeon (TM) Graphics", "30.0.14", 512L * 1024 * 1024, false, GpuClass.Integrated, true,
                        SharedSystemMemoryBytes: 3766L * 1024 * 1024, VendorId: 0x1002, IsDxgiVerified: true),
                },
                new HostDiskInfo("C:\\", 500L * 1024 * 1024 * 1024, 100L * 1024 * 1024 * 1024),
                DateTimeOffset.UtcNow,
                new HostMemoryInfo(true, totalBytes, availBytes, (uint)Math.Clamp((1.0 - (double)availBytes / totalBytes) * 100, 0, 100)),
                new HostCpuInfo("X64", 6, 12, true));
        }

        [Fact]
        public async Task L2007_ResourceAdmissionFreshness_NeverUsesStaleCachedRamOnLaunch()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l2_007_fresh_{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(tempDir);
                HostHardwareSnapshot liveHost = MakeHost(totalGb: 16, availMb: 10240);
                var whpx = new HypervisorCapabilityReport(HypervisorBackend.Whpx, true, false, true, "WHPX active", WhpxApiDllPresent: true);

                using var ctrl = new HostInfrastructureController(
                    Path.Combine(tempDir, "host.json"), tempDir,
                    hardwareProbeOverride: _ => Task.FromResult(liveHost),
                    hypervisorProbeOverride: _ => Task.FromResult(whpx));

                await ctrl.InitializeAsync();
                // Cached diagnostic report sees 10 GB free -> Ready
                var diag1 = await ctrl.DiagnosticsEngine.RunDiagnosticsAsync();
                Assert.Equal(ReadinessState.Ready, diag1.MemoryAdmissionReadiness);

                // Sudden real-world RAM drop to 500 MB free while diagnostic cache is still warm!
                liveHost = MakeHost(totalGb: 16, availMb: 500);

                // Launch-time StartInstanceAsync MUST NOT trust stale cached diagnostics — MUST reject on fresh RAM!
                var (handle, adm) = await ctrl.StartInstanceAsync(
                    "avd_fresh_test", tempDir,
                    new ProcessStartInfo("cmd.exe", "/c echo never_run"),
                    (_, _) => Task.FromResult(true),
                    requireHypervisor: true);

                Assert.Null(handle);
                Assert.False(adm.Allowed);
                Assert.Contains("insufficient available RAM", adm.Reason, StringComparison.OrdinalIgnoreCase);

                // Verify live HostHardwareDiscovery.DiscoverDynamicOnlyAsync refreshes timestamp without DXGI overhead
                using var liveDisc = new HostHardwareDiscovery(TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(10));
                var s1 = await liveDisc.DiscoverAsync(forceRefresh: true);
                await Task.Delay(15);
                var s2 = await liveDisc.DiscoverDynamicOnlyAsync();
                Assert.True(s2.CapturedAt > s1.CapturedAt);
                Assert.Same(s1.GpuAdapters, s2.GpuAdapters); // static GPU cache reused!
                Assert.True(s2.MemoryInfo.IsAvailable);
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task L2007_LowResourceTestMatrix_HandlesAllConstrainedScenariosCleanly()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l2_007_matrix_{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(tempDir);
                var whpx = new HypervisorCapabilityReport(HypervisorBackend.Whpx, true, false, true, "WHPX active", WhpxApiDllPresent: true);

                // 1 & 2. Low RAM & Critical memory pressure -> HealthState=Critical, SamplingMode=Pressure, admission rejected
                var critHost = MakeHost(totalGb: 8, availMb: 350);
                using (var ctrl = new HostInfrastructureController(
                    Path.Combine(tempDir, "crit.json"), tempDir,
                    hardwareProbeOverride: _ => Task.FromResult(critHost),
                    hypervisorProbeOverride: _ => Task.FromResult(whpx)))
                {
                    var snap = await ctrl.InitializeAsync();
                    Assert.Equal(HostHealthState.Critical, snap.HealthState);
                    Assert.Equal(SamplingMode.Pressure, snap.SamplingMode);
                    Assert.Equal(AdmissionDecision.Rejected, snap.LastResourceAdmission!.Admission);

                    // 5. Integrated GPU under critical memory pressure -> SharedMemoryPressureRisk=True
                    var gfxRep = await ctrl.GraphicsService.DiscoverCapabilitiesAsync();
                    Assert.True(gfxRep.SharedMemoryPressureRisk);
                    Assert.Equal("angle_indirect", gfxRep.RecommendedBackend);

                    // 7. Concurrent diagnostic requests (24 parallel) -> single-flight
                    var diagTasks = Enumerable.Range(0, 24).Select(_ => ctrl.DiagnosticsEngine.RunDiagnosticsAsync()).ToArray();
                    var diagRes = await Task.WhenAll(diagTasks);
                    Assert.Equal(1, ctrl.DiagnosticsEngine.ExecutedDiagnosticCount);
                    Assert.All(diagRes, d => Assert.True(d.LowMemoryLightModeActive));

                    // 9. Repeated monitoring start/stop (5 cycles) -> no duplicate workers
                    for (int i = 0; i < 5; i++)
                    {
                        Assert.True(ctrl.StartMonitoring());
                        Assert.False(ctrl.StartMonitoring());
                        await ctrl.StopMonitoringAsync();
                        Assert.False(ctrl.IsMonitoringActive);
                    }
                }

                // 3. CPU contention (90%) -> scaled down vCPU & ApprovedDegraded
                var okHost = MakeHost(totalGb: 16, availMb: 10240);
                var sched = new AdaptiveResourceScheduler();
                var cpuPlan = sched.ComputeBudget(okHost, new GuestResourceRequest(CurrentHostCpuUtilizationPercent: 90.0));
                Assert.Equal(AdmissionDecision.ApprovedDegraded, cpuPlan.Admission);
                Assert.True(cpuPlan.GuestVcpuCores < 6);

                // 4. Low disk capacity -> RejectedInsufficientSpace
                var storAdm = new SnapshotIntegrityManager().EvaluateStorageAdmission(
                    tempDir, additionalRequiredBytes: 0,
                    overrideFreeBytesForTesting: 512L * 1024 * 1024,
                    overrideTotalBytesForTesting: 100L * 1024 * 1024 * 1024);
                Assert.Equal(StorageAdmissionDecision.RejectedInsufficientSpace, storAdm.Decision);

                // 6. Unknown graphics capability (0 adapters)
                using (var noGpuGfx = new AdaptiveGraphicsService(
                    new VirtualizationEnginePolicyConfig(),
                    hardwareOverride: _ => Task.FromResult(MakeHost(16, 10240, Array.Empty<HostGpuAdapter>())),
                    apiProbeOverride: () => new HostGraphicsApiSupport(true, true, true)))
                {
                    var r = await noGpuGfx.DiscoverCapabilitiesAsync();
                    Assert.Equal(GraphicsBackendState.Unknown, r.OverallGraphicsState);
                }

                // 8 & 10. Repeated initialization (5 cycles) + Cancelled background workload
                for (int i = 0; i < 5; i++)
                {
                    using var c = new HostInfrastructureController(
                        Path.Combine(tempDir, $"rep_{i}.json"), tempDir,
                        hardwareProbeOverride: _ => Task.FromResult(okHost),
                        hypervisorProbeOverride: _ => Task.FromResult(whpx));
                    var s = await c.InitializeAsync();
                    Assert.Equal(HostInitializationState.Ready, s.InitState);
                }

                using (var cts = new CancellationTokenSource())
                {
                    cts.Cancel();
                    using var c = new HostInfrastructureController(Path.Combine(tempDir, "cancel.json"), tempDir);
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => c.InitializeAsync(cts.Token));
                }
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task L2007_MultiSamplePerformanceBenchmark_MinMedianP95MaxAndAllocation()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l2_007_bench_{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(tempDir);
                const int N = 20;

                // 1. Fresh dynamic memory discovery (N=20 after warm-up)
                using var disc = new HostHardwareDiscovery(TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(5));
                await disc.DiscoverAsync(forceRefresh: true);
                for (int i = 0; i < 5; i++) await disc.DiscoverDynamicOnlyAsync();
                var dynSamples = new double[N];
                for (int i = 0; i < N; i++)
                {
                    var sw = Stopwatch.StartNew();
                    await disc.DiscoverDynamicOnlyAsync();
                    sw.Stop();
                    dynSamples[i] = sw.Elapsed.TotalMilliseconds;
                }

                // 2. HostMetricsRingBuffer Summarize (cached vs after Record, 256 samples full buffer, same thread alloc)
                var ring = new HostMetricsRingBuffer(capacity: 256, minSamplesForPercentiles: 5);
                for (int i = 0; i < 256; i++)
                    ring.Record(new HostMetricSample(DateTimeOffset.UtcNow, null, 5000, 2500, null, 0));
                _ = ring.Summarize(); // warm-up

                var sumCachedSamples = new double[N];
                long sumAllocStart = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < N; i++)
                {
                    long t0 = Stopwatch.GetTimestamp();
                    _ = ring.Summarize();
                    sumCachedSamples[i] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds * 1000.0; // microseconds
                }
                long sumCachedAllocPerCall = (GC.GetAllocatedBytesForCurrentThread() - sumAllocStart) / N;

                // Post-Record in-place Summarize (no HostMetricSample[] clone!)
                long sumMutStart = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 50; i++)
                {
                    ring.Record(new HostMetricSample(DateTimeOffset.UtcNow, null, 5000, 2500, null, 0));
                    _ = ring.Summarize();
                }
                long sumPostRecordAllocPerCall = (GC.GetAllocatedBytesForCurrentThread() - sumMutStart) / 50;

                // 3. AdaptiveResourceScheduler.ComputeBudget (N=200 after warm-up, same thread alloc)
                var sched = new AdaptiveResourceScheduler();
                var hwSnap = await disc.DiscoverAsync();
                for (int i = 0; i < 20; i++) sched.ComputeBudget(hwSnap, activeInstances: 1);
                long schedAllocStart = GC.GetAllocatedBytesForCurrentThread();
                var swSched = Stopwatch.StartNew();
                for (int i = 0; i < 200; i++) sched.ComputeBudget(hwSnap, activeInstances: 1);
                swSched.Stop();
                long schedAllocPerCall = (GC.GetAllocatedBytesForCurrentThread() - schedAllocStart) / 200;

                // 4. CollectDynamicTelemetrySampleAsync (same workload as L1-007 benchmark: 100 cycles)
                using var ctrl = new HostInfrastructureController(Path.Combine(tempDir, "host-bench.json"), tempDir);
                await ctrl.InitializeAsync();
                for (int i = 0; i < 10; i++) await ctrl.CollectDynamicTelemetrySampleAsync();
                long tickAllocStart = GC.GetAllocatedBytesForCurrentThread();
                var swTick = Stopwatch.StartNew();
                for (int i = 0; i < 100; i++) await ctrl.CollectDynamicTelemetrySampleAsync();
                swTick.Stop();
                long tickAllocPerCycle = Math.Max(0, (GC.GetAllocatedBytesForCurrentThread() - tickAllocStart) / 100);

                // 5. Controller Disposal Latency (N=10 lifecycles) + Handle stability
                var proc = Process.GetCurrentProcess();
                proc.Refresh();
                int handlesBefore = proc.HandleCount;
                var disposeSamples = new double[10];
                for (int i = 0; i < 10; i++)
                {
                    var c = new HostInfrastructureController(Path.Combine(tempDir, $"disp_{i}.json"), tempDir);
                    await c.InitializeAsync();
                    c.StartMonitoring();
                    await Task.Delay(10);
                    var sw = Stopwatch.StartNew();
                    c.Dispose();
                    sw.Stop();
                    disposeSamples[i] = sw.Elapsed.TotalMilliseconds;
                }
                proc.Refresh();
                int handlesAfter = proc.HandleCount;

                LogStats("DynamicRamOnlyMs", dynSamples, "ms");
                LogStats("RingSummarizeCachedUs", sumCachedSamples, "us");
                LogStats("ControllerDisposeMs", disposeSamples, "ms");
                _output.WriteLine($"[L2-007-BENCH] RingSummarizeAlloc: Cached={sumCachedAllocPerCall}B | PostRecordInPlace={sumPostRecordAllocPerCall}B (256-entry buffer)");
                _output.WriteLine($"[L2-007-BENCH] SchedulerComputeBudget: {swSched.Elapsed.TotalMilliseconds * 1000.0 / 200.0:F2}us/call, Alloc={schedAllocPerCall}B/call");
                _output.WriteLine($"[L2-007-BENCH] TelemetryCycle (100 runs): {swTick.Elapsed.TotalMilliseconds / 100.0:F4}ms/tick, Alloc={tickAllocPerCycle}B/cycle");
                _output.WriteLine($"[L2-007-BENCH] DisposalHandles (10 full lifecycles): {handlesBefore} -> {handlesAfter}");

                Assert.Equal(0, sumCachedAllocPerCall);
                Assert.True(tickAllocPerCycle < 2000, $"Expected optimized telemetry alloc < 2000B/cycle, got {tickAllocPerCycle}B");
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task L2008_TimeSeriesHandleTrendAndFiveSecondSoakStability()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l2_008_soak_{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(tempDir);
                var proc = Process.GetCurrentProcess();

                // Phase A: 3-cycle warm-up followed by 30 steady-state Init -> Monitor -> Stop -> Dispose lifecycles
                for (int w = 0; w < 3; w++)
                {
                    using var warm = new HostInfrastructureController(Path.Combine(tempDir, $"warm_{w}.json"), tempDir);
                    await warm.InitializeAsync();
                    warm.StartMonitoring();
                    await warm.StopMonitoringAsync();
                }

                var cycleHandles = new List<(int Cycle, int Handles, int Threads, long WsMb, long HeapKb)>();
                for (int c = 0; c <= 30; c++)
                {
                    if (c > 0)
                    {
                        using var ctrl = new HostInfrastructureController(Path.Combine(tempDir, $"cyc_{c % 4}.json"), tempDir);
                        await ctrl.InitializeAsync();
                        ctrl.StartMonitoring();
                        await ctrl.CollectDynamicTelemetrySampleAsync();
                        await ctrl.StopMonitoringAsync();
                    }

                    if (c % 5 == 0)
                    {
                        proc.Refresh();
                        cycleHandles.Add((c, proc.HandleCount, proc.Threads.Count, proc.WorkingSet64 / (1024L * 1024L), GC.GetTotalMemory(false) / 1024L));
                    }
                }

                foreach (var pt in cycleHandles)
                    _output.WriteLine($"[L2-008-HANDLES] Cycle={pt.Cycle:D2} | Handles={pt.Handles} | Threads={pt.Threads} | WS={pt.WsMb}MB | Heap={pt.HeapKb}KB");

                int steadyStateDelta = cycleHandles[^1].Handles - cycleHandles[1].Handles; // Cycle 30 vs Cycle 5
                _output.WriteLine($"[L2-008-HANDLES] SteadyStateDelta (Cycle 5 -> Cycle 30, 25 lifecycles) = {steadyStateDelta:+#;-#;0} handles");

                // Phase B: 5-second continuous monitoring soak with 1-second time-series sampling
                string soakCfg = Path.Combine(tempDir, "soak5s.json");
                new AndroidSyncControl.Infrastructure.Host.Configuration.AtomicConfigStore<HostInfrastructureConfig>(soakCfg, 1).Save(
                    new HostInfrastructureConfig
                    {
                        ObservabilityPolicy = new ObservabilityPolicyConfig
                        {
                            IdleSamplingInterval = TimeSpan.FromMilliseconds(250),
                            ActiveSamplingInterval = TimeSpan.FromMilliseconds(200),
                            PressureSamplingInterval = TimeSpan.FromMilliseconds(200),
                            TransitionSamplingInterval = TimeSpan.FromMilliseconds(150),
                            MinSamplingInterval = TimeSpan.FromMilliseconds(50),
                            MaxSamplingInterval = TimeSpan.FromSeconds(5),
                            MinUiNotificationInterval = TimeSpan.FromMilliseconds(250),
                        },
                    });

                using var soakCtrl = new HostInfrastructureController(soakCfg, tempDir);
                int subCalls = 0;
                soakCtrl.StatusChanged += _ => Interlocked.Increment(ref subCalls);
                await soakCtrl.InitializeAsync();

                proc.Refresh();
                TimeSpan cpuStart = proc.TotalProcessorTime;
                var wallSw = Stopwatch.StartNew();
                soakCtrl.StartMonitoring();

                for (int sec = 1; sec <= 5; sec++)
                {
                    await Task.Delay(1000);
                    proc.Refresh();
                    double cpuPct = ((proc.TotalProcessorTime - cpuStart).TotalMilliseconds /
                        Math.Max(1.0, wallSw.Elapsed.TotalMilliseconds * Environment.ProcessorCount)) * 100.0;
                    _output.WriteLine($"[L2-008-SOAK5S] t={sec}s | AvgCpu={cpuPct:F3}% | Handles={proc.HandleCount} | Threads={proc.Threads.Count} | WS={proc.WorkingSet64 / (1024L * 1024L)}MB | Heap={GC.GetTotalMemory(false) / 1024L}KB | Ring={soakCtrl.Metrics.Count}/{soakCtrl.Metrics.Capacity} | DiagLog={soakCtrl.Diagnostics.Count}/{soakCtrl.Diagnostics.Capacity} | UiDeliv={soakCtrl.UiNotificationsDelivered} | UiCoal={soakCtrl.UiNotificationsCoalesced}");
                }

                var swStop = Stopwatch.StartNew();
                await soakCtrl.StopMonitoringAsync();
                swStop.Stop();
                _output.WriteLine($"[L2-008-SOAK5S] ShutdownMs={swStop.Elapsed.TotalMilliseconds:F2} | TotalSubCallbacks={subCalls}");

                // Positive growth >= 25 indicates a handle leak; negative delta reflects handles freed by GC/concurrent collections.
                Assert.True(steadyStateDelta < 25, $"Unexpected steady-state handle leak across 25 cycles: {steadyStateDelta}");
                Assert.True(soakCtrl.Metrics.Count <= soakCtrl.Metrics.Capacity);
                Assert.True(soakCtrl.Diagnostics.Count <= soakCtrl.Diagnostics.Capacity);
                Assert.True(swStop.ElapsedMilliseconds < 500);
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task L2008_ConcurrentAdmissionThroughputVarianceAnalysis()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l2_008_tput_{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(tempDir);
                using var ctrl = new HostInfrastructureController(Path.Combine(tempDir, "host-tput.json"), tempDir);
                await ctrl.InitializeAsync();

                // Warm-up trial
                await RunConcurrentAdmissionBatchAsync(ctrl, tempDir);

                // 5 measured trials (each: 16 parallel tasks x 50 evals = 800 evals)
                var opsPerSecSamples = new double[5];
                for (int trial = 0; trial < 5; trial++)
                {
                    var sw = Stopwatch.StartNew();
                    await RunConcurrentAdmissionBatchAsync(ctrl, tempDir);
                    sw.Stop();
                    opsPerSecSamples[trial] = 800.0 / Math.Max(0.0001, sw.Elapsed.TotalSeconds);
                }

                LogStats("ConcurrentAdmissionOpsPerSec (5x800)", opsPerSecSamples, " ops/s");
                Assert.All(opsPerSecSamples, v => Assert.True(v > 5000, $"Unexpectedly low throughput: {v:F0} ops/s"));
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        private static async Task RunConcurrentAdmissionBatchAsync(HostInfrastructureController ctrl, string storageDir)
        {
            var tasks = Enumerable.Range(0, 16).Select(_ => Task.Run(async () =>
            {
                for (int j = 0; j < 50; j++)
                    await ctrl.EvaluateAdmissionAsync(storageDir, requireHypervisor: false);
            })).ToArray();
            await Task.WhenAll(tasks);
        }

        private void LogStats(string name, double[] values, string unit)
        {
            Array.Sort(values);
            double min = values[0];
            double median = values.Length % 2 == 0
                ? (values[values.Length / 2 - 1] + values[values.Length / 2]) / 2.0
                : values[values.Length / 2];
            int p95Idx = Math.Clamp((int)Math.Ceiling(values.Length * 0.95) - 1, 0, values.Length - 1);
            double p95 = values[p95Idx];
            double max = values[values.Length - 1];
            _output.WriteLine($"[L2-007-BENCH] {name} (N={values.Length}): Min={min:F3}{unit} | Median={median:F3}{unit} | P95={p95:F3}{unit} | Max={max:F3}{unit}");
        }
    }
}

