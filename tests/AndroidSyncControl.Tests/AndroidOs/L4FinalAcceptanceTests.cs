using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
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
    /// TASK-L4-008 Final Android OS Engineering Acceptance Suite.
    /// - Algorithmic parity against naive full-array reference implementation
    /// - Reproducible Release benchmarks (1k/10k/100k, N=30) with Min/Median/P95/P99/Max/StdDev/GC/CPU
    /// - 50-cycle repeated lifecycle + 30-second idle monitoring soak with full time-series telemetry.
    /// </summary>
    [Collection("PerformanceBenchmarks")]
    public sealed class L4FinalAcceptanceTests
    {
        private readonly ITestOutputHelper _output;

        public L4FinalAcceptanceTests(ITestOutputHelper output) => _output = output;

        private static (double Min, double Median, double P95, double P99, double Max, double StdDev) ComputeStats(double[] values)
        {
            Array.Sort(values);
            int n = values.Length;
            double mean = values.Average();
            double var = n > 1 ? values.Sum(v => (v - mean) * (v - mean)) / (n - 1) : 0.0;
            return (
                values[0],
                values[n / 2],
                values[Math.Min(n - 1, (int)Math.Ceiling(n * 0.95) - 1)],
                values[Math.Min(n - 1, (int)Math.Ceiling(n * 0.99) - 1)],
                values[n - 1],
                Math.Sqrt(var));
        }

        [Fact]
        public void AlgorithmParity_FrameTimingIncremental_MatchesNaiveReferenceAfterOverflow()
        {
            const int cap = 64;
            const double jankBudget = 16.67;
            var analyzer = new FrameTimingAnalyzer(capacity: cap, ewmaAlpha: 0.25, jankBudgetMs: jankBudget);
            var rawValid = new List<double>();
            int droppedTotal = 0;
            var droppedWindow = new Queue<bool>();

            for (int i = 0; i < 300; i++)
            {
                if (i % 41 == 0)
                {
                    analyzer.RecordFrame(new FrameSample(i, double.NaN));
                    continue;
                }
                bool isDropped = i % 13 == 0;
                double dur = isDropped ? 28.5 : 10.0 + (i % 9) * 1.1;
                analyzer.RecordFrame(new FrameSample(1000 + i, dur, IsDropped: isDropped));

                rawValid.Add(dur);
                droppedWindow.Enqueue(isDropped);
                if (isDropped) droppedTotal++;
                if (rawValid.Count > cap)
                {
                    rawValid.RemoveAt(0);
                    if (droppedWindow.Dequeue()) droppedTotal--;
                }
            }

            // Reference naive computation over final 64-element window
            double refMean = rawValid.Average();
            double refVar = rawValid.Sum(v => (v - refMean) * (v - refMean)) / (rawValid.Count - 1);
            var sorted = rawValid.OrderBy(x => x).ToArray();
            double refMedian = sorted[(sorted.Length - 1) / 2] + (sorted[sorted.Length / 2] - sorted[(sorted.Length - 1) / 2]) * 0.5;
            double refJank = (double)rawValid.Select((v, idx) => v > jankBudget || droppedWindow.ElementAt(idx)).Count(x => x) / rawValid.Count;

            var snap = analyzer.GetSnapshot();
            Assert.Equal(cap, snap.ValidSampleCount);
            Assert.Equal(droppedTotal, snap.DroppedFrameCount);
            Assert.InRange(Math.Abs(snap.MeanFrameTimeMs!.Value - refMean), 0.0, 0.01);
            Assert.InRange(Math.Abs(snap.FrameDurationVarianceMs2!.Value - refVar), 0.0, 0.05);
            Assert.InRange(Math.Abs(snap.MedianFrameTimeMs!.Value - refMedian), 0.0, 0.01);
            Assert.InRange(Math.Abs(snap.JankRatio!.Value - refJank), 0.0, 0.001);
        }

        [Fact]
        public void ReproducibleBenchmark_FrameTiming_1k_10k_100k_WithStdDev_Gc_Cpu()
        {
            var analyzer = new FrameTimingAnalyzer(capacity: 256);
            // Explicit JIT Tier-1 warm-up
            for (int w = 0; w < 25; w++)
            {
                for (int i = 0; i < 1000; i++)
                {
                    var f = new FrameSample(i, 12.5 + (i % 5));
                    analyzer.RecordFrame(in f);
                }
            }

            using var proc = Process.GetCurrentProcess();
            foreach (int count in new[] { 1_000, 10_000, 100_000 })
            {
                const int runs = 30;
                double[] ms = new double[runs];
                int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
                proc.Refresh();
                TimeSpan cpu0 = proc.TotalProcessorTime;
                long alloc0 = GC.GetAllocatedBytesForCurrentThread();

                for (int r = 0; r < runs; r++)
                {
                    long t0 = Stopwatch.GetTimestamp();
                    for (int i = 0; i < count; i++)
                    {
                        var f = new FrameSample(i, 14.0 + (i % 4), IsDropped: i % 50 == 0);
                        analyzer.RecordFrame(in f);
                    }
                    ms[r] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                }

                long allocDelta = GC.GetAllocatedBytesForCurrentThread() - alloc0;
                proc.Refresh();
                double cpuMs = (proc.TotalProcessorTime - cpu0).TotalMilliseconds;
                int dg0 = GC.CollectionCount(0) - g0, dg1 = GC.CollectionCount(1) - g1, dg2 = GC.CollectionCount(2) - g2;

                var st = ComputeStats(ms);
                _output.WriteLine(
                    $"[L4-008 BENCH {count,7:N0} N={runs}] Min={st.Min:F3} | Med={st.Median:F3} | P95={st.P95:F3} | P99={st.P99:F3} | Max={st.Max:F3} | StdDev={st.StdDev:F3} ms | " +
                    $"Alloc={allocDelta} B | GC=({dg0},{dg1},{dg2}) | CpuMs={cpuMs:F1}");

                Assert.Equal(0, allocDelta);
            }
        }

        [Fact]
        public async Task HostStability_50Cycles_And_30SecondIdleSoak()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l4_008_soak_{Guid.NewGuid():N}");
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

                // A. 50 repeated init/eval/dispose cycles (first 5 warm-up, measure cycle 5 -> 50)
                int hWarm = 0, tWarm = 0;
                long heapWarm = 0, wsWarm = 0;
                for (int i = 1; i <= 50; i++)
                {
                    using var c = new HostInfrastructureController(Path.Combine(temp, $"c_{i}.json"), storeDir,
                        hardwareProbeOverride: _ => Task.FromResult(hw),
                        hypervisorProbeOverride: _ => Task.FromResult(hv));
                    await c.InitializeAsync();
                    await c.SystemConfiguration.ValidateConfigurationAsync();
                    await c.FrameworkPerformance.EvaluateAsync();
                    if (i == 5)
                    {
                        proc.Refresh();
                        hWarm = proc.HandleCount; tWarm = proc.Threads.Count;
                        wsWarm = proc.WorkingSet64; heapWarm = GC.GetTotalMemory(false);
                    }
                }
                proc.Refresh();
                _output.WriteLine(
                    $"[L4-008 50-CYCLES] Warm(c5)->End(c50): Handles={hWarm}->{proc.HandleCount} | Threads={tWarm}->{proc.Threads.Count} | " +
                    $"WS={wsWarm / (1024.0 * 1024.0):F1}->{proc.WorkingSet64 / (1024.0 * 1024.0):F1} MB | Heap={heapWarm / 1024:N0}->{GC.GetTotalMemory(false) / 1024:N0} KB");

                // B. 30-second idle monitoring soak (sample every 10s)
                using var ctrl = new HostInfrastructureController(Path.Combine(temp, "soak30.json"), storeDir,
                    hardwareProbeOverride: _ => Task.FromResult(hw),
                    hypervisorProbeOverride: _ => Task.FromResult(hv));
                await ctrl.InitializeAsync();
                Assert.True(ctrl.StartMonitoring());

                proc.Refresh();
                TimeSpan cpuStart = proc.TotalProcessorTime;
                var swSoak = Stopwatch.StartNew();

                for (int s = 1; s <= 3; s++)
                {
                    await Task.Delay(10_000);
                    proc.Refresh();
                    double cpuPct = (proc.TotalProcessorTime - cpuStart).TotalMilliseconds /
                                    Math.Max(1.0, swSoak.Elapsed.TotalMilliseconds * Environment.ProcessorCount) * 100.0;
                    _output.WriteLine(
                        $"[L4-008 SOAK t={s * 10}s] Cpu={cpuPct:F3}% | Handles={proc.HandleCount} | Threads={proc.Threads.Count} | " +
                        $"WS={proc.WorkingSet64 / (1024.0 * 1024.0):F1} MB | Priv={proc.PrivateMemorySize64 / (1024.0 * 1024.0):F1} MB | " +
                        $"Heap={GC.GetTotalMemory(false) / 1024:N0} KB | Ring={ctrl.Metrics.Count}/{ctrl.Metrics.Capacity} | " +
                        $"GC=({GC.CollectionCount(0)},{GC.CollectionCount(1)},{GC.CollectionCount(2)})");
                }

                long tStop = Stopwatch.GetTimestamp();
                await ctrl.StopMonitoringAsync();
                double stopMs = Stopwatch.GetElapsedTime(tStop).TotalMilliseconds;
                _output.WriteLine($"[L4-008 SOAK-STOP] ShutdownLatency={stopMs:F2} ms");
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }
    }
}

