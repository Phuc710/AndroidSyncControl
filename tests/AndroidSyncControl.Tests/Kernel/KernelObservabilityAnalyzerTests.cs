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
using AndroidSyncControl.Infrastructure.Kernel;
using Xunit;
using Xunit.Abstractions;

namespace AndroidSyncControl.Tests.Kernel
{
    /// <summary>
    /// Controlled synthetic time-series fixture tests &amp; Release benchmarks for L3.7 KernelObservabilityAnalyzer
    /// and O(1) HostMetricsRingBuffer.
    /// Note: Controlled fixtures validate mathematical/algorithmic behavior ONLY and are never reported as real Guest runtime telemetry.
    /// </summary>
    public sealed class KernelObservabilityAnalyzerTests
    {
        private readonly ITestOutputHelper _output;

        public KernelObservabilityAnalyzerTests(ITestOutputHelper output)
        {
            _output = output;
        }

        private static TimeSeriesSample Sample(
            long monoMs,
            double? val,
            TelemetryScope scope = TelemetryScope.Host,
            MemoryMetricUnit unit = MemoryMetricUnit.Percent,
            MetricAvailability avail = MetricAvailability.Available,
            bool isValid = true,
            bool isCounterReset = false)
            => new(monoMs, DateTimeOffset.UtcNow, "ControlledFixture", scope, unit, avail, val, isValid, isCounterReset);

        [Fact]
        public void TimeSeries_ControlledFixtures_StableSpikesSustainedPressureGrowthGcSawtoothAndWarmUp()
        {
            var policy = new TimeSeriesAnalyzerPolicy
            {
                WindowCapacity = 32,
                EmaAlpha = 0.30,
                MinSamplesForStability = 8,
                WarmUpSampleCount = 4,
                MinObservationSpanMs = 3_000,
                PressureEnterThreshold = 85.0,
                PressureHysteresisMargin = 5.0, // exit when EMA < 80.0
                SustainedPressureMinSamples = 5,
                GrowthSlopePerSecThreshold = 0.5,
                GrowthFloorDeltaThreshold = 6.0,
                GcSawtoothDropThreshold = 10.0,
            };

            // 1. Insufficient evidence (2 rising samples -> NEVER concludes leak!)
            var wInsuff = new BoundedTimeSeriesWindow("test", TelemetryScope.Host, MemoryMetricUnit.Percent, policy);
            wInsuff.Record(Sample(1000, 40.0));
            wInsuff.Record(Sample(2000, 60.0));
            Assert.Equal(StabilityClassification.InsufficientEvidence, wInsuff.GetSnapshot().Stability);

            // 2. Warm-up (5 samples < MinSamplesForStability 8)
            for (int i = 2; i < 5; i++) wInsuff.Record(Sample(1000 + i * 1000L, 45.0));
            Assert.Equal(StabilityClassification.WarmUp, wInsuff.GetSnapshot().Stability);

            // 3. Stable resource usage + short-lived 2-tick spike -> NormalFluctuation (no false sustained pressure)
            var wStable = new BoundedTimeSeriesWindow("stable", TelemetryScope.Host, MemoryMetricUnit.Percent, policy);
            double[] stableVals = { 54, 55, 56, 55, 92, 93, 55, 54, 56, 55, 54, 55 };
            for (int i = 0; i < stableVals.Length; i++)
                wStable.Record(Sample(1000 + i * 1000L, stableVals[i]));
            var snapStable = wStable.GetSnapshot();
            Assert.Equal(StabilityClassification.NormalFluctuation, snapStable.Stability);
            Assert.False(snapStable.SustainedPressureActive);
            Assert.Equal(54.0, snapStable.SlidingMin);
            Assert.Equal(93.0, snapStable.SlidingMax);

            // 4. Sustained memory pressure + Hysteresis hold & release
            var wPress = new BoundedTimeSeriesWindow("press", TelemetryScope.Host, MemoryMetricUnit.Percent, policy);
            for (int i = 0; i < 4; i++) wPress.Record(Sample(1000 + i * 1000L, 60.0));
            for (int i = 4; i < 10; i++) wPress.Record(Sample(1000 + i * 1000L, 90.0)); // 6 consecutive >= 85 -> enters Sustained
            var snapEnter = wPress.GetSnapshot();
            Assert.True(snapEnter.SustainedPressureActive);
            Assert.Equal(StabilityClassification.SustainedResourcePressure, snapEnter.Stability);
            Assert.NotNull(snapEnter.PressureOnsetMonotonicMs);

            // Single sample at 82% (above exit 80%, EMA still > 80%) -> hysteresis holds sustained pressure
            wPress.Record(Sample(11_000, 82.0));
            Assert.True(wPress.GetSnapshot().SustainedPressureActive);

            // Sustained recovery well below exit threshold -> releases cleanly
            for (int i = 11; i < 20; i++) wPress.Record(Sample(1000 + i * 1000L, 50.0));
            Assert.False(wPress.GetSnapshot().SustainedPressureActive);

            // 5. Gradual monotonic resource growth -> PossibleResourceGrowth
            var wGrow = new BoundedTimeSeriesWindow("grow", TelemetryScope.Host, MemoryMetricUnit.Percent, policy);
            for (int i = 0; i < 16; i++)
                wGrow.Record(Sample(1000 + i * 1000L, 35.0 + i * 2.0)); // +2.0/sec, floor rises 35 -> 51
            var snapGrow = wGrow.GetSnapshot();
            Assert.Equal(StabilityClassification.PossibleResourceGrowth, snapGrow.Stability);
            Assert.True(snapGrow.TrendSlopePerSecond > 1.5);

            // 6. Natural GC sawtooth cycles (repeated drops returning to baseline 40) -> NormalFluctuation (NOT leak!)
            var wGc = new BoundedTimeSeriesWindow("gc", TelemetryScope.Host, MemoryMetricUnit.Percent, policy);
            double[] gcCycle = { 40, 50, 62, 74, 41, 51, 63, 75, 40, 52, 64, 73, 41, 50, 61, 72 };
            for (int i = 0; i < gcCycle.Length; i++)
                wGc.Record(Sample(1000 + i * 1000L, gcCycle[i]));
            var snapGc = wGc.GetSnapshot();
            Assert.Equal(StabilityClassification.NormalFluctuation, snapGc.Stability);
            Assert.True(snapGc.SawtoothDropCount >= 2);

            // 7. Verified failure overrides fluctuation
            wGc.RecordVerifiedFailure("Confirmed process crash in QA fixture");
            Assert.Equal(StabilityClassification.VerifiedFailure, wGc.GetSnapshot().Stability);
        }

        [Fact]
        public void TimeSeries_MissingInvalidSamplesCounterResetsBoundedHistoryAndEventCorrelation()
        {
            var policy = new TimeSeriesAnalyzerPolicy { WindowCapacity = 16, IsMonotonicCounter = true };
            var w = new BoundedTimeSeriesWindow("counter", TelemetryScope.Host, MemoryMetricUnit.Megabytes, policy);

            // Missing & invalid samples safely rejected
            w.Record(Sample(1000, null, unit: MemoryMetricUnit.Megabytes, avail: MetricAvailability.Unavailable));
            w.Record(Sample(2000, double.NaN, unit: MemoryMetricUnit.Megabytes));
            w.Record(Sample(3000, -10.0, unit: MemoryMetricUnit.Megabytes));
            w.Record(Sample(4000, 100.0, unit: MemoryMetricUnit.Percent)); // wrong unit
            w.Record(Sample(5000, 100.0, scope: TelemetryScope.AndroidGuest, unit: MemoryMetricUnit.Megabytes)); // wrong scope

            var s0 = w.GetSnapshot();
            Assert.Equal(0, s0.ValidSampleCount);
            Assert.Equal(1, s0.MissingSampleCount);
            Assert.Equal(4, s0.InvalidSampleCount);

            // Monotonic counter climbing then resetting (500 -> 10)
            w.Record(Sample(6000, 100.0, unit: MemoryMetricUnit.Megabytes));
            w.Record(Sample(7000, 500.0, unit: MemoryMetricUnit.Megabytes));
            w.Record(Sample(8000, 10.0, unit: MemoryMetricUnit.Megabytes)); // auto-detected counter reset!
            w.Record(Sample(9000, 20.0, unit: MemoryMetricUnit.Megabytes));
            var sReset = w.GetSnapshot();
            Assert.Equal(1, sReset.CounterResetCount);
            Assert.Equal(2, sReset.ValidSampleCount);
            Assert.Equal(10.0, sReset.SlidingMin);
            Assert.Equal(20.0, sReset.SlidingMax);

            // Bounded history eviction & Monotonic Deque sliding min/max accuracy over 200 samples in cap-16 window
            var wBound = new BoundedTimeSeriesWindow("bound", TelemetryScope.Host, MemoryMetricUnit.Megabytes, new TimeSeriesAnalyzerPolicy { WindowCapacity = 16 });
            var last16 = new Queue<double>();
            for (int i = 0; i < 200; i++)
            {
                double v = 100.0 + ((i * 37) % 90);
                wBound.Record(Sample(1000 + i * 500L, v, unit: MemoryMetricUnit.Megabytes));
                last16.Enqueue(v);
                if (last16.Count > 16) last16.Dequeue();
            }
            var sBound = wBound.GetSnapshot();
            Assert.Equal(16, sBound.ValidSampleCount);
            Assert.Equal(last16.Min(), sBound.SlidingMin);
            Assert.Equal(last16.Max(), sBound.SlidingMax);
            Assert.Equal(Math.Round(last16.Average(), 3), sBound.SlidingMean);

            // Event correlation + deduplication
            var corr = new ObservabilityEventCorrelator(capacity: 16, dedupWindowMs: 5_000, correlationWindowMs: 10_000);
            Assert.True(corr.TryRecordEvent(10_000, DiagnosticSeverity.Warning, "HostController", "PressureEnter", TelemetryScope.Host, "High RAM"));
            Assert.False(corr.TryRecordEvent(11_000, DiagnosticSeverity.Warning, "HostController", "PressureEnter", TelemetryScope.Host, "High RAM")); // deduped!
            Assert.True(corr.TryRecordEvent(12_500, DiagnosticSeverity.Error, "Lifecycle", "InstanceTimeout", TelemetryScope.Host, "Boot timeout"));
            Assert.Equal(1, corr.TotalSuppressed);

            var linked = corr.CorrelateWithPressure(pressureOnsetMs: 10_000);
            Assert.Equal(2, linked.Count);
            Assert.All(linked, c => Assert.True(c.CorrelationIsNotCausation));
            Assert.Contains(linked, c => c.RoleClassification == "PostPressureSymptomCandidate" && c.TimeDeltaMs == 2_500);
        }

        [Fact]
        public async Task Observability_ConcurrencyCancellationLowMemoryAdaptiveSamplingAndGuestNotMeasured()
        {
            // 1. Concurrent recording stress test (8 threads x 1,000 samples)
            var wConc = new BoundedTimeSeriesWindow("conc", TelemetryScope.Host, MemoryMetricUnit.Percent, new TimeSeriesAnalyzerPolicy { WindowCapacity = 64 });
            var tasks = Enumerable.Range(0, 8).Select(tid => Task.Run(() =>
            {
                for (int i = 0; i < 1000; i++)
                {
                    long ts = (tid * 1_000_000L) + (i * 100L);
                    wConc.Record(Sample(ts, 40.0 + (i % 30)));
                }
            })).ToArray();
            await Task.WhenAll(tasks);
            var snapConc = wConc.GetSnapshot();
            Assert.Equal(8_000, snapConc.TotalObservedSamples);
            Assert.True(snapConc.ValidSampleCount <= 64);

            // 2. HostInfrastructureController integration: adaptive sampling bounds, cancellation, shutdown & zero fake Guest telemetry
            string tempDir = Path.Combine(Path.GetTempPath(), $"l3_007_ctrl_{Guid.NewGuid():N}");
            try
            {
                var lowHost = new HostHardwareSnapshot(
                    "Windows 11", "X64", 12,
                    8L * 1024 * 1024 * 1024, 500L * 1024 * 1024,
                    new List<HostGpuAdapter> { new("Test GPU", "31.0", 4096L * 1024 * 1024, true, GpuClass.Discrete, true, IsDxgiVerified: true) },
                    new HostDiskInfo("C:\\", 500L * 1024 * 1024 * 1024, 100L * 1024 * 1024 * 1024),
                    DateTimeOffset.UtcNow,
                    new HostMemoryInfo(true, 8L * 1024 * 1024 * 1024, 500L * 1024 * 1024, 94, null, 12L * 1024 * 1024 * 1024, 9L * 1024 * 1024 * 1024),
                    new HostCpuInfo("X64", 6, 12, true));
                var whpx = new HypervisorCapabilityReport(HypervisorBackend.Whpx, true, false, true, "WHPX active", WhpxApiDllPresent: true);

                using var ctrl = new HostInfrastructureController(
                    Path.Combine(tempDir, "host.json"), tempDir,
                    hardwareProbeOverride: _ => Task.FromResult(lowHost),
                    hypervisorProbeOverride: _ => Task.FromResult(whpx));
                await ctrl.InitializeAsync();

                // Under high/critical pressure, adaptive sampling enters Pressure mode and stays within policy bounds
                Assert.Equal(SamplingMode.Pressure, ctrl.CurrentSamplingMode);
                Assert.True(ctrl.CurrentSamplingInterval >= ctrl.Config.ObservabilityPolicy.MinSamplingInterval);
                Assert.True(ctrl.CurrentSamplingInterval <= ctrl.Config.ObservabilityPolicy.MaxSamplingInterval);

                // Cancellation on dynamic telemetry collection propagates cleanly
                using (var cts = new CancellationTokenSource())
                {
                    cts.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ctrl.CollectDynamicTelemetrySampleAsync(cts.Token));
                }

                // Start & cleanly stop monitoring loop
                ctrl.StartMonitoring();
                Assert.True(ctrl.IsMonitoringActive);
                await Task.Delay(50);
                await ctrl.StopMonitoringAsync();
                Assert.False(ctrl.IsMonitoringActive);

                // Guest & App streams MUST remain Unavailable / NOT MEASURED (zero fake telemetry!)
                var stab = ctrl.ObservabilityAnalyzer.CaptureStabilityReport();
                Assert.False(stab.LiveGuestTelemetryMeasured);
                Assert.Equal(MetricAvailability.Unavailable, stab.GuestMemoryStream.Availability);
                Assert.Equal(StabilityClassification.InsufficientEvidence, stab.GuestMemoryStream.Stability);
                Assert.Equal(MetricAvailability.Unavailable, stab.AppHeapStream.Availability);
                Assert.Equal(MetricAvailability.Available, stab.HostMemoryPressureStream.Availability);
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task Observability_ReleasePerformanceBenchmark_O1LatencyAllocationThroughputAndShutdown()
        {
            const int sampleCount = 10_000;
            var window = new BoundedTimeSeriesWindow("bench", TelemetryScope.Host, MemoryMetricUnit.Percent, new TimeSeriesAnalyzerPolicy { WindowCapacity = 64 });

            // Warm-up (1,000 samples)
            for (int i = 0; i < 1_000; i++)
                window.Record(Sample(i * 10L, 50.0 + (i % 20)));
            _ = window.GetSnapshot();

            // 1. Per-sample processing latency & allocation (10,000 samples)
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            long t0 = Stopwatch.GetTimestamp();
            for (int i = 0; i < sampleCount; i++)
            {
                var s = new TimeSeriesSample(
                    20_000L + i * 10L, DateTimeOffset.UtcNow, "Bench", TelemetryScope.Host,
                    MemoryMetricUnit.Percent, MetricAvailability.Available, 50.0 + (i % 25));
                window.Record(in s);
            }
            double recordTotalMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            long recordAllocBytes = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
            double nsPerSample = (recordTotalMs * 1_000_000.0) / sampleCount;

            Assert.Equal(0, recordAllocBytes); // Zero heap allocation per sample!

            // 2. Aggregation latency: Cold snapshot (1st read after writes) vs Cached immutable reuse (1,000 reads)
            long tAggCold = Stopwatch.GetTimestamp();
            var coldSnap = window.GetSnapshot();
            double aggColdUs = Stopwatch.GetElapsedTime(tAggCold).TotalMilliseconds * 1000.0;

            long cacheAlloc0 = GC.GetAllocatedBytesForCurrentThread();
            long tAggCache = Stopwatch.GetTimestamp();
            for (int i = 0; i < 1_000; i++)
                _ = window.GetSnapshot();
            double aggCacheNs = (Stopwatch.GetElapsedTime(tAggCache).TotalMilliseconds * 1_000_000.0) / 1_000.0;
            long cacheAllocBytes = GC.GetAllocatedBytesForCurrentThread() - cacheAlloc0;
            Assert.Equal(0, cacheAllocBytes); // Zero heap allocation on cached snapshot!

            // 3. HostMetricsRingBuffer Before (full Summarize scan on 512 items) vs After (GetIncrementalAveragesO1)
            var rb = new HostMetricsRingBuffer(capacity: 512, minSamplesForPercentiles: 5);
            for (int i = 0; i < 512; i++)
                rb.Record(new HostMetricSample(DateTimeOffset.UtcNow, 40.0 + (i % 20), 4000, 3500 - (i % 500), 16.0 + (i % 5), 0));

            long tRbFull = Stopwatch.GetTimestamp();
            for (int i = 0; i < 200; i++)
            {
                rb.Record(new HostMetricSample(DateTimeOffset.UtcNow, 45.0, 4000, 3400, 16.5, 0));
                _ = rb.Summarize();
            }
            double rbFullUs = (Stopwatch.GetElapsedTime(tRbFull).TotalMilliseconds * 1000.0) / 200.0;

            long tRbO1 = Stopwatch.GetTimestamp();
            for (int i = 0; i < 200; i++)
            {
                rb.Record(new HostMetricSample(DateTimeOffset.UtcNow, 45.0, 4000, 3400, 16.5, 0));
                _ = rb.GetIncrementalAveragesO1();
            }
            double rbO1Us = (Stopwatch.GetElapsedTime(tRbO1).TotalMilliseconds * 1000.0) / 200.0;

            // 4. Concurrent recording throughput (8 threads x 5,000 samples = 40,000 samples)
            var wThru = new BoundedTimeSeriesWindow("thru", TelemetryScope.Host, MemoryMetricUnit.Percent, new TimeSeriesAnalyzerPolicy { WindowCapacity = 64 });
            long tConc = Stopwatch.GetTimestamp();
            await Task.WhenAll(Enumerable.Range(0, 8).Select(tid => Task.Run(() =>
            {
                for (int i = 0; i < 5_000; i++)
                {
                    var s = new TimeSeriesSample(tid * 100_000L + i, DateTimeOffset.UtcNow, "Bench", TelemetryScope.Host, MemoryMetricUnit.Percent, MetricAvailability.Available, 50.0);
                    wThru.Record(in s);
                }
            })));
            double concSec = Stopwatch.GetElapsedTime(tConc).TotalSeconds;
            double concOpsPerSec = 40_000.0 / Math.Max(concSec, 1e-6);

            // 5. Real Windows Host live monitoring CPU overhead & shutdown latency (500 ms window, zero AVD launch)
            string tempDir = Path.Combine(Path.GetTempPath(), $"l3_007_live_{Guid.NewGuid():N}");
            double monitorCpuPct;
            double shutdownMs;
            try
            {
                Directory.CreateDirectory(tempDir);
                using var ctrl = new HostInfrastructureController(Path.Combine(tempDir, "host-l307.json"), tempDir);
                await ctrl.InitializeAsync();

                var proc = Process.GetCurrentProcess();
                var cpuStart = proc.TotalProcessorTime;
                long wallStart = Stopwatch.GetTimestamp();
                ctrl.StartMonitoring();
                await Task.Delay(500);
                long tStop = Stopwatch.GetTimestamp();
                await ctrl.StopMonitoringAsync();
                shutdownMs = Stopwatch.GetElapsedTime(tStop).TotalMilliseconds;
                double wallMs = Stopwatch.GetElapsedTime(wallStart).TotalMilliseconds;
                double cpuMs = (proc.TotalProcessorTime - cpuStart).TotalMilliseconds;
                monitorCpuPct = (cpuMs / (wallMs * Environment.ProcessorCount)) * 100.0;

                var liveStab = ctrl.ObservabilityAnalyzer.CaptureStabilityReport();
                Assert.False(liveStab.LiveGuestTelemetryMeasured);
                Assert.Equal(MetricAvailability.Unavailable, liveStab.GuestMemoryStream.Availability);
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }

            // Bounded array footprint for W=64: 3*(64*8B) + 2*(64*4B + 64*8B) = 3,072 bytes fixed!
            int fixedArrayFootprintBytes = (64 * sizeof(double) * 2) + (64 * sizeof(long)) + (2 * 64 * (sizeof(int) + sizeof(long)));

            _output.WriteLine($"[L3-007-BENCH] Samples={sampleCount} | RecordNsPerSample={nsPerSample:F1} | RecordAllocB={recordAllocBytes} | AggColdUs={aggColdUs:F2} | AggCacheNs={aggCacheNs:F1} | CacheAllocB={cacheAllocBytes}");
            _output.WriteLine($"[L3-007-RINGBUF] BeforeFullSummarize512Us={rbFullUs:F2} | AfterIncrementalO1Us={rbO1Us:F2} | Speedup={rbFullUs / Math.Max(rbO1Us, 0.001):F1}x");
            _output.WriteLine($"[L3-007-SYSTEM] ConcThroughputOpsPerSec={concOpsPerSec:F0} | FixedBufferFootprintB={fixedArrayFootprintBytes} | LiveHostMonitorCpuPct={monitorCpuPct:F3}% | ShutdownMs={shutdownMs:F3}");
        }
    }
}

