using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.AndroidOs.Performance;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Host.Discovery;
using AndroidSyncControl.Infrastructure.Host.Monitoring;
using AndroidSyncControl.Infrastructure.Host.Resources;
using AndroidSyncControl.Infrastructure.Host.Virtualization;
using AndroidSyncControl.Infrastructure.Kernel;
using AndroidSyncControl.Infrastructure.Virtualization;
using Xunit;
using Xunit.Abstractions;

namespace AndroidSyncControl.Tests.AndroidOs
{
    /// <summary>
    /// Full verification &amp; Release benchmark suite for L4-006 Deep Android Framework Resource Optimization.
    /// Covers hysteresis, portrait 0.5x display policy, O(1) frame timing ring (overflow/reset/invalid/dup-ts),
    /// battery QA foundation (Simulated provenance), bounded logcat redaction &amp; permission isolation,
    /// concurrency, cancellation, repeated init/dispose, and 1k/10k/100k sample benchmarks.
    /// </summary>
    [Collection("PerformanceBenchmarks")]
    public sealed class FrameworkPerformanceTests
    {
        private readonly ITestOutputHelper _output;

        public FrameworkPerformanceTests(ITestOutputHelper output) => _output = output;

        private static (double Min, double Median, double P95, double Max) Summarize(double[] values)
        {
            Array.Sort(values);
            int n = values.Length;
            return (values[0], values[n / 2], values[Math.Min(n - 1, (int)Math.Ceiling(n * 0.95) - 1)], values[n - 1]);
        }

        [Fact]
        public void FrameTimingAnalyzer_RingOverflow_CounterReset_InvalidSamples_DuplicateTimestamps_AndMissing()
        {
            var analyzer = new FrameTimingAnalyzer(capacity: 32, ewmaAlpha: 0.25, jankBudgetMs: 16.67);

            // Missing runtime metrics -> Unavailable
            var empty = analyzer.GetSnapshot();
            Assert.Equal(MetricAvailability.Unavailable, empty.Availability);
            Assert.Null(empty.MeanFrameTimeMs);

            // Invalid samples (NaN, Infinity, negative, 0, >60s, negative timestamp) rejected cleanly
            analyzer.RecordFrame(new FrameSample(10, double.NaN));
            analyzer.RecordFrame(new FrameSample(11, double.PositiveInfinity));
            analyzer.RecordFrame(new FrameSample(12, -5.0));
            analyzer.RecordFrame(new FrameSample(13, 0.0));
            analyzer.RecordFrame(new FrameSample(-1, 10.0));
            Assert.Equal(5, analyzer.GetSnapshot().InvalidSampleCount);
            Assert.Equal(MetricAvailability.Unavailable, analyzer.GetSnapshot().Availability);

            // Duplicate timestamps + ring overflow (push 100 valid frames into capacity 32)
            for (int i = 0; i < 100; i++)
            {
                bool dropped = i % 10 == 0;
                double dur = dropped ? 25.0 : 12.0;
                analyzer.RecordFrame(new FrameSample(1000 + (i / 2), dur, IsDropped: dropped)); // duplicate ts every pair
            }

            var snap = analyzer.GetSnapshot();
            Assert.Equal(MetricAvailability.Available, snap.Availability);
            Assert.Equal(32, snap.ValidSampleCount);
            Assert.Equal(105, snap.TotalObservedSamples);
            Assert.True(snap.MeanFrameTimeMs > 0);
            Assert.True(snap.MedianFrameTimeMs > 0);
            Assert.True(snap.P95FrameTimeMs >= snap.MedianFrameTimeMs);
            Assert.True(snap.P99FrameTimeMs >= snap.P95FrameTimeMs);
            Assert.True(snap.FrameDurationVarianceMs2 >= 0);
            Assert.True(snap.JankRatio > 0);

            // Counter reset clears window & increments CounterResetCount without corrupting aggregates
            analyzer.RecordFrame(new FrameSample(2000, 0, IsCounterReset: true));
            var afterReset = analyzer.GetSnapshot();
            Assert.Equal(1, afterReset.CounterResetCount);
            Assert.Equal(0, afterReset.ValidSampleCount);
            Assert.Equal(MetricAvailability.Unavailable, afterReset.Availability);
        }

        [Fact]
        public void MemoryPressureEvaluator_Hysteresis_AndBatterySimulatedProvenance()
        {
            var policy = new ResourcePolicyConfig
            {
                PressureModeratePercent = 75.0,
                PressureHighPercent = 85.0,
                PressureCriticalPercent = 92.0,
            };
            var eval = new MemoryPressureEvaluator(policy, hysteresisMarginPercent: 4.0);

            Assert.Equal(MemoryPressureLevel.Normal, eval.UpdateWithHysteresis(60.0));
            Assert.Equal(MemoryPressureLevel.High, eval.UpdateWithHysteresis(86.0));
            // Drop to 83% (above exit threshold 85 - 4 = 81%) -> hysteresis holds High!
            Assert.Equal(MemoryPressureLevel.High, eval.UpdateWithHysteresis(83.0));
            // Drop to 80% (< 81%) -> transitions cleanly to Moderate
            Assert.Equal(MemoryPressureLevel.Moderate, eval.UpdateWithHysteresis(80.0));

            // Battery QA scenarios strictly tagged Simulated
            foreach (BatteryQaScenario sc in Enum.GetValues<BatteryQaScenario>())
            {
                var bat = FrameworkPerformanceService.CreateSimulatedBatteryQaScenario(sc);
                Assert.Equal(BatteryTelemetryProvenance.Simulated, bat.Provenance);
                Assert.Equal(sc, bat.Scenario);
            }
        }

        [Fact]
        public void DiagnosticSamplingPolicy_LogcatRedaction_Severity_Dedup_AndPermissionBoundary()
        {
            var sampling = new DiagnosticSamplingPolicy(retentionCapacity: 16, minSeverity: DiagnosticSeverity.Warning, dupSuppressionWindowMs: 5_000);

            // Info filtered out by Warning threshold
            Assert.False(sampling.TryIngestLogcat(100, DiagnosticSeverity.Info, "Tag", "com.androidsynccontrol.qa.binder", "info msg"));

            // Third-party package log rejected by permission boundary
            Assert.False(sampling.TryIngestLogcat(110, DiagnosticSeverity.Error, "Tag", "com.thirdparty.app", "secret token=abc123"));

            // Authorized QA fixture with sensitive token -> accepted AND redacted!
            Assert.True(sampling.TryIngestLogcat(120, DiagnosticSeverity.Warning, "BinderQA", "com.androidsynccontrol.qa.binder", "Request failed token=super_secret_xyz"));
            // Duplicate within window suppressed
            Assert.False(sampling.TryIngestLogcat(200, DiagnosticSeverity.Warning, "BinderQA", "com.androidsynccontrol.qa.binder", "Request failed token=super_secret_xyz"));

            var summary = sampling.GetLogcatSummary();
            Assert.Equal(1, summary.RetainedCount);
            Assert.Equal(1, summary.TotalSuppressedDuplicates);
            Assert.Equal(1, summary.TotalRejectedUnauthorized);
            Assert.DoesNotContain("super_secret_xyz", summary.Entries[0].RedactedMessage);
            Assert.Contains("<REDACTED>", summary.Entries[0].RedactedMessage);
        }

        [Fact]
        public async Task FrameworkPerformanceService_PortraitPolicy_Backpressure_Concurrency_Cache_AndDispose()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l4_006_svc_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                string cfgPath = Path.Combine(temp, "host-cfg.json");
                string storeDir = Path.Combine(temp, "storage");
                Directory.CreateDirectory(storeDir);

                var critSnap = new HostHardwareSnapshot(
                    "Windows 11", "X64", 8, 8L * 1024 * 1024 * 1024, 350L * 1024 * 1024,
                    Array.Empty<HostGpuAdapter>(), new HostDiskInfo("C:\\", 256L * 1024 * 1024 * 1024, 64L * 1024 * 1024 * 1024),
                    DateTimeOffset.UtcNow, new HostMemoryInfo(true, 8L * 1024 * 1024 * 1024, 350L * 1024 * 1024, 96));

                using (var ctrl = new HostInfrastructureController(
                    cfgPath, storeDir,
                    hardwareProbeOverride: _ => Task.FromResult(critSnap),
                    hypervisorProbeOverride: _ => Task.FromResult(new HypervisorCapabilityReport(HypervisorBackend.None, false, false, false, "None"))))
                {
                    await ctrl.InitializeAsync();

                    var rep = await ctrl.FrameworkPerformance.EvaluateAsync(userAnimationScaleOverride: 0.5f);
                    Assert.Equal(DeviceCapabilityState.NotTested, rep.RuntimeVerificationState);
                    Assert.True(rep.DisplayPolicy.IsPortraitOrientation);
                    Assert.Equal(0.5f, rep.DisplayPolicy.AnimationScale);
                    Assert.Equal(AdmissionDecision.Rejected, rep.MemorySnapshot.HostAdmission);
                    Assert.True(rep.BackgroundWorkDeferred);
                    Assert.False(rep.BackgroundTelemetryEnabled);
                    Assert.Equal(BatteryTelemetryProvenance.Unavailable, rep.BatteryFoundation.Provenance);

                    // Concurrent evaluations coalesce cleanly
                    var conc = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => ctrl.FrameworkPerformance.EvaluateAsync(0.5f)));
                    Assert.Equal(1, ctrl.FrameworkPerformance.EvaluationsExecuted);
                    Assert.True(ctrl.FrameworkPerformance.CacheHits >= 15);

                    // Cache invalidation triggers clean recomputation
                    ctrl.FrameworkPerformance.InvalidateCache();
                    await ctrl.FrameworkPerformance.EvaluateAsync(0.5f);
                    Assert.Equal(2, ctrl.FrameworkPerformance.EvaluationsExecuted);

                    // Background deferral under Critical pressure
                    var bgRep = await ctrl.FrameworkPerformance.EvaluateAsync(0.5f, isBackgroundOperation: true);
                    Assert.True(bgRep.BackgroundWorkDeferred);

                    // Cancellation
                    using var cts = new CancellationTokenSource();
                    cts.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ctrl.FrameworkPerformance.EvaluateAsync(ct: cts.Token));

                    // RuntimeDiagnosticService integration
                    var diag = await ctrl.DiagnosticsEngine.RunDiagnosticsAsync();
                    Assert.Equal(ReadinessState.Blocked, diag.FrameworkPerformanceReadiness);
                }

                // Repeated init/dispose (10x) + ObjectDisposedException guard
                for (int i = 0; i < 10; i++)
                {
                    var svc = new FrameworkPerformanceService();
                    var r = await svc.EvaluateAsync();
                    Assert.Equal(0.5f, r.DisplayPolicy.AnimationScale);
                    svc.Dispose();
                    await Assert.ThrowsAsync<ObjectDisposedException>(() => svc.EvaluateAsync());
                }
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }

        [Fact]
        public async Task FrameworkPerformance_ReleaseBenchmark_1k_10k_100k_Samples_AndCache()
        {
            var analyzer = new FrameTimingAnalyzer(capacity: 256);
            // Warm-up JIT
            for (int i = 0; i < 500; i++)
                analyzer.RecordFrame(new FrameSample(i, 12.5 + (i % 5)));
            _ = analyzer.GetSnapshot();

            // 1. Frame ingestion throughput & allocation (1k / 10k / 100k)
            foreach (int count in new[] { 1_000, 10_000, 100_000 })
            {
                double[] ms = new double[7];
                long peakAlloc = 0;
                for (int run = 0; run < ms.Length; run++)
                {
                    long a0 = GC.GetAllocatedBytesForCurrentThread();
                    long t0 = Stopwatch.GetTimestamp();
                    for (int i = 0; i < count; i++)
                    {
                        var f = new FrameSample(i, 14.0 + (i % 4), IsDropped: (i % 50 == 0));
                        analyzer.RecordFrame(in f);
                    }
                    ms[run] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                    long delta = GC.GetAllocatedBytesForCurrentThread() - a0;
                    if (delta > peakAlloc) peakAlloc = delta;
                }
                var st = Summarize(ms);
                double tp = st.Median > 0 ? count / (st.Median / 1000.0) : 0;
                _output.WriteLine($"[L4-006 FRAME {count,7:N0}] Min={st.Min:F3} ms | Median={st.Median:F3} ms | P95={st.P95:F3} ms | Max={st.Max:F3} ms | Throughput={tp:N0} samples/s | Alloc={peakAlloc} B");
                Assert.Equal(0, peakAlloc);
            }

            // 2. Before (uncached cold eval) vs After (warm cache hit) + Disposal latency
            using var proc = Process.GetCurrentProcess();
            proc.Refresh();
            TimeSpan cpu0 = proc.TotalProcessorTime;
            var wall = Stopwatch.StartNew();

            using var svc = new FrameworkPerformanceService();
            await svc.EvaluateAsync(forceRefresh: true); // warm-up

            double[] coldUs = new double[15];
            for (int i = 0; i < coldUs.Length; i++)
            {
                long t0 = Stopwatch.GetTimestamp();
                await svc.EvaluateAsync(forceRefresh: true);
                coldUs[i] = Stopwatch.GetElapsedTime(t0).TotalMicroseconds;
            }

            double[] warmUs = new double[30];
            long warmAlloc0 = GC.GetTotalAllocatedBytes(precise: true);
            for (int i = 0; i < warmUs.Length; i++)
            {
                long t0 = Stopwatch.GetTimestamp();
                await svc.EvaluateAsync();
                warmUs[i] = Stopwatch.GetElapsedTime(t0).TotalMicroseconds;
            }
            long warmAllocAvg = (GC.GetTotalAllocatedBytes(precise: true) - warmAlloc0) / warmUs.Length;

            double[] dispUs = new double[15];
            for (int i = 0; i < dispUs.Length; i++)
            {
                var s = new FrameworkPerformanceService();
                long t0 = Stopwatch.GetTimestamp();
                s.Dispose();
                dispUs[i] = Stopwatch.GetElapsedTime(t0).TotalMicroseconds;
            }

            wall.Stop();
            proc.Refresh();
            double cpuPct = (proc.TotalProcessorTime - cpu0).TotalMilliseconds / Math.Max(1.0, wall.Elapsed.TotalMilliseconds * Environment.ProcessorCount) * 100.0;
            double wsMb = proc.WorkingSet64 / (1024.0 * 1024.0);

            var cSt = Summarize(coldUs);
            var wSt = Summarize(warmUs);
            var dSt = Summarize(dispUs);

            _output.WriteLine($"[L4-006 COLD EVAL  ] Min={cSt.Min:F1} us | Median={cSt.Median:F1} us | P95={cSt.P95:F1} us | Max={cSt.Max:F1} us");
            _output.WriteLine($"[L4-006 WARM CACHE ] Min={wSt.Min:F2} us | Median={wSt.Median:F2} us | P95={wSt.P95:F2} us | Max={wSt.Max:F2} us | AvgAlloc={warmAllocAvg:N0} B/call");
            _output.WriteLine($"[L4-006 DISPOSAL   ] Min={dSt.Min:F2} us | Median={dSt.Median:F2} us | P95={dSt.P95:F2} us | Max={dSt.Max:F2} us | WorkingSet={wsMb:F1} MB | CpuOverhead={cpuPct:F2}%");
        }
    }
}

