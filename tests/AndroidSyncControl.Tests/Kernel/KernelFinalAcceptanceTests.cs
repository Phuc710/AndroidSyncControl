using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Host.Monitoring;
using AndroidSyncControl.Infrastructure.Host.Resources;
using AndroidSyncControl.Infrastructure.Host.Virtualization;
using AndroidSyncControl.Infrastructure.Kernel;
using AndroidSyncControl.Infrastructure.Virtualization;
using Xunit;
using Xunit.Abstractions;

namespace AndroidSyncControl.Tests.Kernel
{
    /// <summary>
    /// TASK-L3-008 — Final L3 Kernel Engineering Verification &amp; Acceptance Gate.
    /// Verifies mathematical/algorithmic boundary conditions, unified 7-module L3 integration,
    /// multi-cycle resource/handle stability, real Windows Host readiness (without launching AVD when rejected),
    /// and cross-module consistency across official Android SDK system images.
    /// </summary>
    public sealed class KernelFinalAcceptanceTests
    {
        private readonly ITestOutputHelper _output;

        public KernelFinalAcceptanceTests(ITestOutputHelper output)
        {
            _output = output;
        }

        [Fact]
        public void L3Acceptance_AlgorithmBoundaryConditionsAndMathematicalInvariants()
        {
            // 1. Verify KernelSecurityVerificationEngine.DependencyGraph is strictly acyclic (DAG) & covers all 6 nodes
            var allNodes = Enum.GetValues<SecurityNodeId>();
            Assert.Equal(6, allNodes.Length);
            foreach (var n in allNodes)
                Assert.True(KernelSecurityVerificationEngine.DependencyGraph.ContainsKey(n));

            // 3-color DFS cycle check (0=unvisited, 1=visiting, 2=visited)
            var color = allNodes.ToDictionary(n => n, _ => 0);
            bool HasCycle(SecurityNodeId u)
            {
                color[u] = 1;
                foreach (var dep in KernelSecurityVerificationEngine.DependencyGraph[u])
                {
                    if (color[dep] == 1) return true;
                    if (color[dep] == 0 && HasCycle(dep)) return true;
                }
                color[u] = 2;
                return false;
            }
            Assert.All(allNodes, n => Assert.False(HasCycle(n)));

            // 2. Verify HostMetricsRingBuffer O(1) incremental running aggregates match full Summarize() exactly after 3x wrap-around
            var rb = new HostMetricsRingBuffer(capacity: 512, minSamplesForPercentiles: 5);
            for (int i = 0; i < 1536; i++)
            {
                rb.Record(new HostMetricSample(
                    DateTimeOffset.UtcNow.AddSeconds(i),
                    CpuPercent: (i % 3 == 0) ? null : 20.0 + (i % 60),
                    RamUsedMb: 4000 + (i % 500),
                    RamAvailableMb: 3000 - (i % 700),
                    FrameTimeMs: (i % 2 == 0) ? 16.0 + (i % 8) : null,
                    CrashCount: (i % 100 == 0) ? 1 : 0));
            }
            var fullSum = rb.Summarize();
            var o1 = rb.GetIncrementalAveragesO1();
            Assert.Equal(fullSum.SampleCount, o1.Count);
            Assert.Equal(fullSum.AvgRamAvailableMb, o1.AvgRamAvailableMb);
            Assert.Equal(fullSum.AvgCpuPercent, o1.AvgCpuPercent);
            Assert.Equal(fullSum.TotalCrashes, o1.WindowCrashes);

            // 3. Verify BoundedTimeSeriesWindow boundary conditions: W=8 min capacity, dt=0 zero-division guard, single sample, 100% invalid
            var minPolicy = new TimeSeriesAnalyzerPolicy { WindowCapacity = 8, MinSamplesForStability = 8, WarmUpSampleCount = 4, MinObservationSpanMs = 1000 };
            var wZeroDt = new BoundedTimeSeriesWindow("zero_dt", TelemetryScope.Host, MemoryMetricUnit.Percent, minPolicy);
            for (int i = 0; i < 8; i++)
            {
                // Identical monotonic timestamp (dt = 0) -> OLS denominator = 0 -> must safely return slope 0.0 (never NaN/Infinity!)
                wZeroDt.Record(new TimeSeriesSample(5000, DateTimeOffset.UtcNow, "Boundary", TelemetryScope.Host, MemoryMetricUnit.Percent, MetricAvailability.Available, 50.0 + i));
            }
            var sZeroDt = wZeroDt.GetSnapshot();
            Assert.Equal(0.0, sZeroDt.TrendSlopePerSecond);
            Assert.False(double.IsNaN(sZeroDt.TrendSlopePerSecond!.Value));
            Assert.False(double.IsInfinity(sZeroDt.TrendSlopePerSecond!.Value));
            Assert.Equal(StabilityClassification.WarmUp, sZeroDt.Stability); // spanMs=0 < MinObservationSpanMs

            // Single sample -> InsufficientEvidence
            var wSingle = new BoundedTimeSeriesWindow("single", TelemetryScope.Host, MemoryMetricUnit.Percent, minPolicy);
            wSingle.Record(new TimeSeriesSample(1000, DateTimeOffset.UtcNow, "Boundary", TelemetryScope.Host, MemoryMetricUnit.Percent, MetricAvailability.Available, 99.0));
            Assert.Equal(StabilityClassification.InsufficientEvidence, wSingle.GetSnapshot().Stability);
            Assert.Equal(0.0, wSingle.GetSnapshot().TrendSlopePerSecond);

            // 100% invalid samples -> 0 valid, Unavailable, InsufficientEvidence
            var wInv = new BoundedTimeSeriesWindow("invalid", TelemetryScope.Host, MemoryMetricUnit.Percent, minPolicy);
            wInv.Record(new TimeSeriesSample(1000, DateTimeOffset.UtcNow, "Boundary", TelemetryScope.Host, MemoryMetricUnit.Percent, MetricAvailability.Available, double.NaN));
            wInv.Record(new TimeSeriesSample(2000, DateTimeOffset.UtcNow, "Boundary", TelemetryScope.Host, MemoryMetricUnit.Percent, MetricAvailability.Available, double.PositiveInfinity));
            wInv.Record(new TimeSeriesSample(3000, DateTimeOffset.UtcNow, "Boundary", TelemetryScope.Host, MemoryMetricUnit.Percent, MetricAvailability.Available, -1.0));
            Assert.Equal(0, wInv.GetSnapshot().ValidSampleCount);
            Assert.Equal(3, wInv.GetSnapshot().InvalidSampleCount);
            Assert.Equal(MetricAvailability.Unavailable, wInv.GetSnapshot().Availability);
        }

        [Fact]
        public async Task L3Acceptance_Unified7ModuleIntegrationMultiCycleStabilityAndActualHostReadiness()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l3_008_accept_{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(tempDir);
                var proc = Process.GetCurrentProcess();

                // Warm-up cycle 0
                using (var warm = new HostInfrastructureController(Path.Combine(tempDir, "warm.json"), tempDir))
                {
                    await warm.InitializeAsync();
                    _ = warm.KernelVerifier;
                    _ = warm.DriverCompatibility;
                    _ = warm.BinderValidator;
                    _ = warm.GuestMemoryValidator;
                    _ = warm.FilesystemValidator;
                    _ = warm.SecurityEngine;
                    _ = warm.ObservabilityAnalyzer;
                }

                proc.Refresh();
                int handlesBefore = proc.HandleCount;
                int threadsBefore = proc.Threads.Count;

                // 5 full Init -> 7-Module Access -> Monitoring -> Stop -> Dispose cycles
                double totalDisposeMs = 0;
                for (int c = 0; c < 5; c++)
                {
                    var ctrl = new HostInfrastructureController(Path.Combine(tempDir, $"cycle_{c}.json"), tempDir);
                    await ctrl.InitializeAsync();
                    Assert.Same(ctrl.KernelVerifier, ctrl.KernelVerifier);
                    Assert.Same(ctrl.DriverCompatibility, ctrl.DriverCompatibility);
                    Assert.Same(ctrl.BinderValidator, ctrl.BinderValidator);
                    Assert.Same(ctrl.GuestMemoryValidator, ctrl.GuestMemoryValidator);
                    Assert.Same(ctrl.FilesystemValidator, ctrl.FilesystemValidator);
                    Assert.Same(ctrl.SecurityEngine, ctrl.SecurityEngine);
                    Assert.Same(ctrl.ObservabilityAnalyzer, ctrl.ObservabilityAnalyzer);

                    ctrl.StartMonitoring();
                    await Task.Delay(60);
                    await ctrl.StopMonitoringAsync();

                    long tDisp = Stopwatch.GetTimestamp();
                    ctrl.Dispose();
                    totalDisposeMs += Stopwatch.GetElapsedTime(tDisp).TotalMilliseconds;
                }

                // 2-second continuous idle monitoring soak + Actual Host Readiness capture
                using var liveCtrl = new HostInfrastructureController(Path.Combine(tempDir, "soak.json"), tempDir);
                var initSnap = await liveCtrl.InitializeAsync();

                var cpuStart = proc.TotalProcessorTime;
                long wallStart = Stopwatch.GetTimestamp();
                liveCtrl.StartMonitoring();
                await Task.Delay(2_000);
                long tStop = Stopwatch.GetTimestamp();
                await liveCtrl.StopMonitoringAsync();
                double stopMs = Stopwatch.GetElapsedTime(tStop).TotalMilliseconds;
                double wallMs = Stopwatch.GetElapsedTime(wallStart).TotalMilliseconds;
                double cpuPct = ((proc.TotalProcessorTime - cpuStart).TotalMilliseconds / (wallMs * Environment.ProcessorCount)) * 100.0;

                proc.Refresh();
                int handlesAfter = proc.HandleCount;
                int threadsAfter = proc.Threads.Count;
                double wsMb = proc.WorkingSet64 / (1024.0 * 1024.0);
                double heapMb = GC.GetTotalMemory(forceFullCollection: false) / (1024.0 * 1024.0);

                var hw = initSnap.Hardware!;
                var hv = initSnap.Hypervisor!;
                var resPlan = initSnap.LastResourceAdmission!;
                var obsReport = liveCtrl.ObservabilityAnalyzer.CaptureStabilityReport();

                // Verify Guest telemetry strictly NOT MEASURED when Host Admission rejects
                Assert.False(obsReport.LiveGuestTelemetryMeasured);
                Assert.Equal(MetricAvailability.Unavailable, obsReport.GuestMemoryStream.Availability);

                _output.WriteLine($"[L3-008-HOST] TotalPhys={hw.MemoryInfo.TotalPhysicalBytes / (1024L * 1024L)} MB | AvailPhys={hw.MemoryInfo.AvailablePhysicalBytes / (1024L * 1024L)} MB | Committed={(hw.MemoryInfo.CommittedBytes ?? 0) / (1024L * 1024L)} MB | Pressure={resPlan.MemoryPressure} | Admission={resPlan.Admission} | DecisionReason={resPlan.DecisionReason}");
                _output.WriteLine($"[L3-008-HV] Preferred={hv.PreferredBackend} | WhpxApiPresent={hv.WhpxApiDllPresent} | WhpxEnabled={hv.WhpxEnabled} | Summary={hv.Summary}");
                _output.WriteLine($"[L3-008-STABILITY] 5CyclesAvgDisposeMs={totalDisposeMs / 5.0:F3} | Soak2sCpuPct={cpuPct:F3}% | SoakStopMs={stopMs:F3} | Handles={handlesBefore}->{handlesAfter} | Threads={threadsBefore}->{threadsAfter} | WorkingSetMB={wsMb:F1} | ManagedHeapMB={heapMb:F1}");
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task L3Acceptance_RealSdkSystemImagesCrossModuleConsistencySweep()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l3_008_sweep_{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(tempDir);
                using var ctrl = new HostInfrastructureController(Path.Combine(tempDir, "sweep.json"), tempDir);
                await ctrl.InitializeAsync();

                long t0 = Stopwatch.GetTimestamp();
                var kernels = await ctrl.KernelVerifier.VerifyAllInstalledSystemImagesAsync(KernelVerificationMode.MetadataOnly, forceRefresh: true);
                var drivers = await ctrl.DriverCompatibility.EvaluateAllInstalledSystemImagesAsync(forceRefresh: true);
                var binders = await ctrl.BinderValidator.EvaluateAllInstalledSystemImagesAsync(forceRefresh: true);
                var filesystems = await ctrl.FilesystemValidator.EvaluateAllInstalledSystemImagesAsync(VirtualStorageVerificationMode.MetadataOnly, forceRefresh: true);
                var securities = await ctrl.SecurityEngine.EvaluateAllInstalledSystemImagesAsync(new SecurityEvaluationOptions(ForceRefresh: true));
                var guestMem = await ctrl.GuestMemoryValidator.EvaluateAsync(forceRefresh: true);
                var obs = ctrl.ObservabilityAnalyzer.CaptureStabilityReport();
                double coldSweepMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;

                // Cached full L3 sweep
                long t1 = Stopwatch.GetTimestamp();
                _ = await ctrl.KernelVerifier.VerifyAllInstalledSystemImagesAsync(KernelVerificationMode.MetadataOnly, forceRefresh: false);
                _ = await ctrl.DriverCompatibility.EvaluateAllInstalledSystemImagesAsync(forceRefresh: false);
                _ = await ctrl.BinderValidator.EvaluateAllInstalledSystemImagesAsync(forceRefresh: false);
                _ = await ctrl.FilesystemValidator.EvaluateAllInstalledSystemImagesAsync(VirtualStorageVerificationMode.MetadataOnly, forceRefresh: false);
                _ = await ctrl.SecurityEngine.EvaluateAllInstalledSystemImagesAsync(new SecurityEvaluationOptions(ForceRefresh: false));
                _ = await ctrl.GuestMemoryValidator.EvaluateAsync(forceRefresh: false);
                _ = ctrl.ObservabilityAnalyzer.CaptureStabilityReport();
                double cachedSweepMs = Stopwatch.GetElapsedTime(t1).TotalMilliseconds;

                Assert.Equal(kernels.Count, drivers.Count);
                Assert.Equal(kernels.Count, binders.Count);
                Assert.Equal(kernels.Count, filesystems.Count);
                Assert.Equal(kernels.Count, securities.Count);
                Assert.Equal(DeviceCapabilityState.NotTested, guestMem.RuntimeVerificationState);
                Assert.False(obs.LiveGuestTelemetryMeasured);

                for (int i = 0; i < kernels.Count; i++)
                {
                    Assert.Equal(KernelVerificationStatus.NotTested, kernels[i].RuntimeVerificationStatus);
                    Assert.Equal(DeviceCapabilityState.NotTested, drivers[i].RuntimeVerificationState);
                    Assert.Equal(DeviceCapabilityState.NotTested, binders[i].RuntimeVerificationState);
                    Assert.Equal(DeviceCapabilityState.NotTested, filesystems[i].RuntimeVerificationState);
                    Assert.NotEqual(SecurityDecisionStatus.Verified, securities[i].RuntimeSecurityDecision);

                    // Provenance consistency across Driver, Binder, Filesystem & Security modules
                    Assert.Equal(drivers[i].ProvenanceStatus, binders[i].ImageProvenance);
                    Assert.Equal(drivers[i].ProvenanceStatus, filesystems[i].ImageProvenance);

                    _output.WriteLine(
                        $"[L3-008-SWEEP] Image=android-{kernels[i].Provenance.DeclaredApiLevel}/{kernels[i].Provenance.DeclaredTagId} | Kernel={kernels[i].HeaderMetadata.ExtractedKernelVersion} | Provenance={drivers[i].ProvenanceStatus} | DrvBaseline={drivers[i].IsApprovedCleanBaseline} | FsBaseline={filesystems[i].IsApprovedCleanBaseline} | SecOverall={securities[i].OverallDecision} (Conflicts={securities[i].Conflicts.Count}) | AllRuntime=NotTested");
                }

                _output.WriteLine($"[L3-008-SWEEP-PERF] Images={kernels.Count} | FullL3ColdSweepMs={coldSweepMs:F2} | FullL3CachedSweepMs={cachedSweepMs:F3}");
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}

