using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.AndroidOs.Boot;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Kernel;
using AndroidSyncControl.Infrastructure.Virtualization;
using Xunit;
using Xunit.Abstractions;

namespace AndroidSyncControl.Tests.AndroidOs
{
    /// <summary>
    /// Section 10 &amp; Section 11 Release Performance Benchmark + Live Read-Only SDK Verification
    /// for L4-003 Android Init &amp; Boot Architecture Engineering.
    /// Reports Min / Median / P95 / Max across warm-up + multi-iteration runs, separating
    /// algorithm-only allocation from full process working set.
    /// </summary>
    [Collection("PerformanceBenchmarks")]
    public sealed class AndroidBootBenchmarkTests
    {
        private readonly ITestOutputHelper _output;

        public AndroidBootBenchmarkTests(ITestOutputHelper output)
        {
            _output = output;
        }

        private static (double Min, double Median, double P95, double Max) Summarize(double[] values)
        {
            Array.Sort(values);
            int n = values.Length;
            double med = values[n / 2];
            double p95 = values[Math.Min(n - 1, (int)Math.Ceiling(n * 0.95) - 1)];
            return (values[0], med, p95, values[n - 1]);
        }

        [Fact]
        public async Task BootArchitecture_ReleasePerformanceBenchmark_AndLiveReadOnlySdkVerification()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l4_boot_bench_{Guid.NewGuid():N}");
            try
            {
                string imgDir = AndroidBootArchitectureTests.CreateSyntheticBootImageDir(
                    Path.Combine(temp, "bench_img"),
                    looseInitRcContent: "import /init.environ.rc\non boot\n    class_start main\nservice ueventd /bin/u\n    class core\nservice zygote /bin/z\n    requires ueventd\n");

                using var proc = Process.GetCurrentProcess();
                proc.Refresh();
                int handlesStart = proc.HandleCount;
                int threadsStart = proc.Threads.Count;
                TimeSpan cpuStart = proc.TotalProcessorTime;
                var wallTotal = Stopwatch.StartNew();

                // 1. Cold static verification benchmark (3 warm-up + 11 measured runs)
                double[] coldMs = new double[11];
                for (int i = -3; i < 11; i++)
                {
                    var (boot, cleanup) = AndroidBootArchitectureTests.CreateBootStack(Path.Combine(temp, $"cold_{i + 3}"));
                    using (cleanup)
                    {
                        long t0 = Stopwatch.GetTimestamp();
                        var r = await boot.EvaluateStaticBootReadinessAsync(imgDir, forceRefresh: true);
                        double elapsed = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                        Assert.Equal(BootVerificationStatus.Passed, r.StaticCompatibility);
                        if (i >= 0) coldMs[i] = elapsed;
                    }
                }
                var coldStats = Summarize(coldMs);

                // 2. Warm cache hit & incremental recomputation benchmark (5 warm-up + 20 measured runs)
                var (bootWarm, cleanupWarm) = AndroidBootArchitectureTests.CreateBootStack(Path.Combine(temp, "warm_stack"));
                double[] warmMs = new double[20];
                double[] incMs = new double[15];
                double[] cancelUs = new double[15];
                double[] disposeUs = new double[15];
                long warmAllocAvg;

                using (cleanupWarm)
                {
                    await bootWarm.EvaluateStaticBootReadinessAsync(imgDir); // prime
                    for (int w = 0; w < 5; w++) await bootWarm.EvaluateStaticBootReadinessAsync(imgDir);

                    long alloc0 = GC.GetTotalAllocatedBytes(precise: true);
                    for (int i = 0; i < warmMs.Length; i++)
                    {
                        long t0 = Stopwatch.GetTimestamp();
                        var r = await bootWarm.EvaluateStaticBootReadinessAsync(imgDir);
                        warmMs[i] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                        Assert.Empty(r.RecomputedNodes);
                    }
                    warmAllocAvg = (GC.GetTotalAllocatedBytes(precise: true) - alloc0) / warmMs.Length;

                    // Incremental recomputation: touch ONLY init.rc
                    string initPath = Path.Combine(imgDir, "init.rc");
                    for (int i = 0; i < incMs.Length; i++)
                    {
                        File.SetLastWriteTimeUtc(initPath, File.GetLastWriteTimeUtc(initPath).AddSeconds(2));
                        long t0 = Stopwatch.GetTimestamp();
                        var r = await bootWarm.EvaluateStaticBootReadinessAsync(imgDir);
                        incMs[i] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                        Assert.Equal(2, r.RecomputedNodes.Count);
                        Assert.Equal(3, r.ReusedNodes.Count);
                    }

                    // Cancellation latency
                    for (int i = 0; i < cancelUs.Length; i++)
                    {
                        using var cts = new CancellationTokenSource();
                        cts.Cancel();
                        long t0 = Stopwatch.GetTimestamp();
                        try { await bootWarm.EvaluateStaticBootReadinessAsync(imgDir, ct: cts.Token); }
                        catch (OperationCanceledException) { }
                        cancelUs[i] = Stopwatch.GetElapsedTime(t0).TotalMicroseconds;
                    }
                }

                // Dispose latency
                for (int i = 0; i < disposeUs.Length; i++)
                {
                    var (b, c) = AndroidBootArchitectureTests.CreateBootStack(Path.Combine(temp, $"disp_{i}"));
                    long t0 = Stopwatch.GetTimestamp();
                    b.Dispose();
                    disposeUs[i] = Stopwatch.GetElapsedTime(t0).TotalMicroseconds;
                    c.Dispose();
                }

                var warmStats = Summarize(warmMs);
                var incStats = Summarize(incMs);
                var cancelStats = Summarize(cancelUs);
                var disposeStats = Summarize(disposeUs);

                // 3. Synthetic streaming event workloads: 1,000 / 10,000 / 100,000 events (warm-up + 7 iterations each)
                var reducer = new BootTimelineReducer(historyCapacity: 128);
                // Warm-up JIT
                reducer.StartSession(1, BootMode.ColdBoot, 0);
                for (int i = 0; i < 1000; i++)
                    reducer.IngestEvent(new BootTimelineEvent(1, i, (BootMilestoneId)(i % 10), "jit"));

                foreach (int count in new[] { 1_000, 10_000, 100_000 })
                {
                    double[] ms = new double[7];
                    long peakAlgoAlloc = 0;
                    for (int run = 0; run < ms.Length; run++)
                    {
                        reducer.StartSession(100 + run, BootMode.ColdBoot, 0);
                        long a0 = GC.GetAllocatedBytesForCurrentThread();
                        long t0 = Stopwatch.GetTimestamp();
                        for (int i = 0; i < count; i++)
                        {
                            var ev = new BootTimelineEvent(100 + run, i, (BootMilestoneId)(i % 10), "bench");
                            reducer.IngestEvent(in ev);
                        }
                        ms[run] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                        long delta = GC.GetAllocatedBytesForCurrentThread() - a0;
                        if (delta > peakAlgoAlloc) peakAlgoAlloc = delta;
                    }
                    var st = Summarize(ms);
                    double throughputMed = st.Median > 0 ? count / (st.Median / 1000.0) : 0;
                    double allocPerEv = (double)peakAlgoAlloc / count;
                    _output.WriteLine(
                        $"[L4-003 STREAM {count:N0}] Min={st.Min:F3} ms | Median={st.Median:F3} ms | P95={st.P95:F3} ms | Max={st.Max:F3} ms | " +
                        $"Throughput(Med)={throughputMed:N0} ev/s | AlgoAllocPeak={peakAlgoAlloc} B ({allocPerEv:F2} B/ev)");
                    Assert.Equal(0, peakAlgoAlloc);
                }

                // 4. Live read-only SDK verification prioritizing android-33 clean baseline (keep android-34 DegradedProvenance intact)
                string cfgPath = Path.Combine(temp, "host-cfg.json");
                string storeDir = Path.Combine(temp, "storage");
                Directory.CreateDirectory(storeDir);
                using (var ctrl = new HostInfrastructureController(cfgPath, storeDir))
                {
                    await ctrl.InitializeAsync();
                    var sdkCaps = await ctrl.SdkDiscovery.DiscoverAsync();
                    if (sdkCaps.SdkState == CapabilityState.Available && sdkCaps.InstalledSystemImages.Count > 0)
                    {
                        var ordered = sdkCaps.InstalledSystemImages
                            .OrderByDescending(i => i.ApiLevel == "33")
                            .ThenBy(i => i.InstallPath, StringComparer.OrdinalIgnoreCase)
                            .ToList();

                        foreach (var img in ordered)
                        {
                            var liveRep = await ctrl.BootVerifier.EvaluateStaticBootReadinessAsync(img.InstallPath, forceRefresh: true);
                            Assert.Equal(InitArtifactAccessStatus.UnaccessibleInsidePartition, liveRep.InitConfig.AccessStatus);
                            Assert.NotEqual(BootVerificationStatus.Passed, liveRep.BootCompletion); // Live Guest not started!
                            if (img.ApiLevel == "34")
                            {
                                Assert.Equal(ImageProvenanceStatus.ModifiedOrUnknownProvenance, liveRep.ImageProvenance);
                                Assert.False(liveRep.IsApprovedCleanBaseline);
                            }
                            _output.WriteLine(
                                $"[L4-003 LIVE-SDK] api={img.ApiLevel} abi={img.Abi} | Static={liveRep.StaticCompatibility} | Runtime={liveRep.RuntimeEvidence} | " +
                                $"BootCompletion={liveRep.BootCompletion} | Failure={liveRep.FailureClassification} | Provenance={liveRep.ImageProvenance} | " +
                                $"InitAccess={liveRep.InitConfig.AccessStatus} | HostPressure={liveRep.HostPressureLevel} | Duration={liveRep.VerificationDurationMs}ms");
                        }
                    }
                    else
                    {
                        _output.WriteLine("[L4-003 LIVE-SDK] No local Android SDK discovered in current environment.");
                    }
                }

                wallTotal.Stop();
                proc.Refresh();
                int handlesEnd = proc.HandleCount;
                int threadsEnd = proc.Threads.Count;
                double cpuPct = (proc.TotalProcessorTime - cpuStart).TotalMilliseconds / Math.Max(1.0, wallTotal.Elapsed.TotalMilliseconds * Environment.ProcessorCount) * 100.0;
                double workingSetMb = proc.WorkingSet64 / (1024.0 * 1024.0);

                _output.WriteLine($"[L4-003 COLD-STATIC] Min={coldStats.Min:F3} ms | Median={coldStats.Median:F3} ms | P95={coldStats.P95:F3} ms | Max={coldStats.Max:F3} ms");
                _output.WriteLine($"[L4-003 WARM-CACHE ] Min={warmStats.Min:F4} ms | Median={warmStats.Median:F4} ms | P95={warmStats.P95:F4} ms | Max={warmStats.Max:F4} ms | AvgAlloc={warmAllocAvg:N0} B/call");
                _output.WriteLine($"[L4-003 INCREMENTAL] Min={incStats.Min:F4} ms | Median={incStats.Median:F4} ms | P95={incStats.P95:F4} ms | Max={incStats.Max:F4} ms");
                _output.WriteLine($"[L4-003 CANCEL-US  ] Min={cancelStats.Min:F2} us | Median={cancelStats.Median:F2} us | P95={cancelStats.P95:F2} us | Max={cancelStats.Max:F2} us");
                _output.WriteLine($"[L4-003 DISPOSE-US ] Min={disposeStats.Min:F2} us | Median={disposeStats.Median:F2} us | P95={disposeStats.P95:F2} us | Max={disposeStats.Max:F2} us");
                _output.WriteLine($"[L4-003 PROCESS    ] WorkingSet={workingSetMb:F1} MB | CpuOverhead={cpuPct:F2}% | Handles={handlesStart}->{handlesEnd} | Threads={threadsStart}->{threadsEnd}");
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }
    }
}

