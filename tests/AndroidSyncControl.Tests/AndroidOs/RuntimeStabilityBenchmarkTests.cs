using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.AndroidOs.Performance;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Host.Discovery;
using AndroidSyncControl.Infrastructure.Host.Resources;
using AndroidSyncControl.Infrastructure.Host.Virtualization;
using Xunit;
using Xunit.Abstractions;

namespace AndroidSyncControl.Tests.AndroidOs
{
    /// <summary>
    /// Section 07 &amp; Section 09: Independent investigation of L4-006 10,000-sample P95 variance
    /// (JIT, GC, ThreadPool, contention) + Release stability &amp; resource benchmarks.
    /// </summary>
    [Collection("PerformanceBenchmarks")]
    public sealed class RuntimeStabilityBenchmarkTests
    {
        private readonly ITestOutputHelper _output;

        public RuntimeStabilityBenchmarkTests(ITestOutputHelper output) => _output = output;

        private static (double Min, double Median, double P95, double P99, double Max) Summarize(double[] values)
        {
            Array.Sort(values);
            int n = values.Length;
            return (
                values[0],
                values[n / 2],
                values[Math.Min(n - 1, (int)Math.Ceiling(n * 0.95) - 1)],
                values[Math.Min(n - 1, (int)Math.Ceiling(n * 0.99) - 1)],
                values[n - 1]);
        }

        [Fact]
        public void Investigate_10kSample_P95_Variance_Jit_Gc_ThreadPool_Isolated()
        {
            var analyzer = new FrameTimingAnalyzer(capacity: 256);

            // Explicit warm-up (20 x 1,000 frames) so JIT tier-1 compilation completes BEFORE measurement
            for (int w = 0; w < 20; w++)
            {
                for (int i = 0; i < 1000; i++)
                {
                    var f = new FrameSample(i, 13.5 + (i % 4));
                    analyzer.RecordFrame(in f);
                }
            }

            const int iterations = 25;
            double[] ms = new double[iterations];
            int g0Before = GC.CollectionCount(0);
            int g1Before = GC.CollectionCount(1);
            int g2Before = GC.CollectionCount(2);
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();

            for (int run = 0; run < iterations; run++)
            {
                long t0 = Stopwatch.GetTimestamp();
                for (int i = 0; i < 10_000; i++)
                {
                    var f = new FrameSample(i, 14.0 + (i % 4), IsDropped: (i % 50 == 0));
                    analyzer.RecordFrame(in f);
                }
                ms[run] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            }

            long algoAlloc = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
            int g0Delta = GC.CollectionCount(0) - g0Before;
            int g1Delta = GC.CollectionCount(1) - g1Before;
            int g2Delta = GC.CollectionCount(2) - g2Before;

            var st = Summarize(ms);
            _output.WriteLine(
                $"[L4-007 10K-INVESTIGATION N={iterations}] Min={st.Min:F3} ms | Median={st.Median:F3} ms | P95={st.P95:F3} ms | P99={st.P99:F3} ms | Max={st.Max:F3} ms | " +
                $"AlgoAlloc={algoAlloc} B | GC=(G0:{g0Delta}, G1:{g1Delta}, G2:{g2Delta})");

            Assert.Equal(0, algoAlloc);
            Assert.Equal(0, g0Delta + g1Delta + g2Delta);
        }

        [Fact]
        public async Task RuntimeStability_InitDispose_Soak_Concurrency_Cancel_CacheStress()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l4_007_stab_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                string storeDir = Path.Combine(temp, "store");
                Directory.CreateDirectory(storeDir);

                var hw = new HostHardwareSnapshot(
                    "Windows 11", "X64", 8, 16L * 1024 * 1024 * 1024, 10L * 1024 * 1024 * 1024,
                    Array.Empty<HostGpuAdapter>(), new HostDiskInfo("C:\\", 256L * 1024 * 1024 * 1024, 64L * 1024 * 1024 * 1024),
                    DateTimeOffset.UtcNow, new HostMemoryInfo(true, 16L * 1024 * 1024 * 1024, 10L * 1024 * 1024 * 1024, 37));
                var hv = new HypervisorCapabilityReport(HypervisorBackend.Whpx, true, false, true, "WHPX");

                using var proc = Process.GetCurrentProcess();

                // 1. Warm-up 3 cycles before measuring steady-state init/dispose cycles (15 cycles)
                for (int i = -3; i < 15; i++)
                {
                    if (i == 0) { proc.Refresh(); }
                    using var c = new HostInfrastructureController(Path.Combine(temp, $"c_{i + 3}.json"), storeDir,
                        hardwareProbeOverride: _ => Task.FromResult(hw),
                        hypervisorProbeOverride: _ => Task.FromResult(hv));
                    await c.InitializeAsync();
                    await c.SystemConfiguration.ValidateConfigurationAsync();
                    await c.FrameworkPerformance.EvaluateAsync();
                }

                // 2. Idle monitoring soak (3s) + Cancellation latency + Cache capacity stress
                double[] cancelUs = new double[15];
                double[] disposeUs = new double[15];

                using (var ctrl = new HostInfrastructureController(Path.Combine(temp, "soak.json"), storeDir,
                    hardwareProbeOverride: _ => Task.FromResult(hw),
                    hypervisorProbeOverride: _ => Task.FromResult(hv)))
                {
                    await ctrl.InitializeAsync();
                    proc.Refresh();
                    int handlesStart = proc.HandleCount;
                    int threadsStart = proc.Threads.Count;
                    long wsStart = proc.WorkingSet64;
                    TimeSpan cpuStart = proc.TotalProcessorTime;
                    var swSoak = Stopwatch.StartNew();

                    Assert.True(ctrl.StartMonitoring());
                    await Task.Delay(3000);
                    long tDisp = Stopwatch.GetTimestamp();
                    await ctrl.StopMonitoringAsync();
                    double stopMs = Stopwatch.GetElapsedTime(tDisp).TotalMilliseconds;

                    swSoak.Stop();
                    proc.Refresh();
                    double idleCpuPct = (proc.TotalProcessorTime - cpuStart).TotalMilliseconds /
                                        Math.Max(1.0, swSoak.Elapsed.TotalMilliseconds * Environment.ProcessorCount) * 100.0;

                    for (int i = 0; i < cancelUs.Length; i++)
                    {
                        using var cts = new CancellationTokenSource();
                        cts.Cancel();
                        long t0 = Stopwatch.GetTimestamp();
                        try { await ctrl.DiagnosticsEngine.RunDiagnosticsAsync(ct: cts.Token); }
                        catch (OperationCanceledException) { }
                        cancelUs[i] = Stopwatch.GetElapsedTime(t0).TotalMicroseconds;
                    }

                    // Cache capacity stress (40 distinct synthetic targets > MaxCachedTargets=32)
                    for (int i = 0; i < 40; i++)
                        await ctrl.SystemImageValidator.EvaluateSystemImageAsync(Path.Combine(temp, $"missing_img_{i}"));
                    Assert.True(ctrl.SystemImageValidator.CacheCount <= 32);

                    _output.WriteLine(
                        $"[L4-007 SOAK-3S] IdleCpu={idleCpuPct:F3}% | StopMonitoring={stopMs:F2} ms | " +
                        $"Handles={handlesStart}->{proc.HandleCount} | Threads={threadsStart}->{proc.Threads.Count} | " +
                        $"WS={wsStart / (1024.0 * 1024.0):F1}->{proc.WorkingSet64 / (1024.0 * 1024.0):F1} MB");
                }

                for (int i = 0; i < disposeUs.Length; i++)
                {
                    var c = new HostInfrastructureController(Path.Combine(temp, $"disp_{i}.json"), storeDir,
                        hardwareProbeOverride: _ => Task.FromResult(hw),
                        hypervisorProbeOverride: _ => Task.FromResult(hv));
                    long t0 = Stopwatch.GetTimestamp();
                    c.Dispose();
                    disposeUs[i] = Stopwatch.GetElapsedTime(t0).TotalMicroseconds;
                }

                var canSt = Summarize(cancelUs);
                var disSt = Summarize(disposeUs);
                _output.WriteLine($"[L4-007 CANCEL-US ] Min={canSt.Min:F2} us | Median={canSt.Median:F2} us | P95={canSt.P95:F2} us | Max={canSt.Max:F2} us");
                _output.WriteLine($"[L4-007 DISPOSE-US] Min={disSt.Min:F2} us | Median={disSt.Median:F2} us | P95={disSt.P95:F2} us | Max={disSt.Max:F2} us");
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }
    }
}

