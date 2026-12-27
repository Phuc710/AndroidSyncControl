using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.AndroidOs.Configuration;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Host.Configuration;
using Xunit;
using Xunit.Abstractions;

namespace AndroidSyncControl.Tests.AndroidOs
{
    /// <summary>
    /// Section 09 Release Performance Benchmark for L4-004 System Configuration Consistency.
    /// Benchmarks 100 / 1,000 / 10,000 synthetic entries + Before (full cold) vs After (warm cache &amp; incremental)
    /// reporting Min / Median / P95 / Max, algorithm allocation vs working set, throughput, and cleanup latency.
    /// </summary>
    [Collection("PerformanceBenchmarks")]
    public sealed class SystemConfigurationBenchmarkTests
    {
        private readonly ITestOutputHelper _output;

        public SystemConfigurationBenchmarkTests(ITestOutputHelper output) => _output = output;

        private static (double Min, double Median, double P95, double Max) Summarize(double[] values)
        {
            Array.Sort(values);
            int n = values.Length;
            return (values[0], values[n / 2], values[Math.Min(n - 1, (int)Math.Ceiling(n * 0.95) - 1)], values[n - 1]);
        }

        [Fact]
        public async Task SystemConfiguration_ReleaseBenchmark_100_1000_10000_Entries_AndIncrementalCache()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l4_004_bench_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                var store = new AtomicConfigStore<HostInfrastructureConfig>(Path.Combine(temp, "host-cfg.json"), 1);
                var baseCfg = new HostInfrastructureConfig();
                store.Save(baseCfg);

                // 1. Synthetic resolution & schema validation scaling: 100 / 1,000 / 10,000 entries
                foreach (int nEntries in new[] { 100, 1_000, 10_000 })
                {
                    var synthInputs = EffectiveConfigurationResolver.BuildCanonicalInputs(baseCfg, envReader: _ => null);
                    for (int i = synthInputs.Count; i < nEntries; i++)
                        synthInputs.Add(new ConfigurationSettingInput($"custom.entry.{i}", i, ConfigurationSourceKind.PersistedStore, ConfigurationDomain.Application, "Bench"));

                    // Warm-up JIT
                    _ = ConfigurationSchemaValidator.ValidateSchema(EffectiveConfigurationResolver.Resolve(1, synthInputs));

                    double[] ms = new double[9];
                    long peakAlgoAlloc = 0;
                    for (int run = 0; run < ms.Length; run++)
                    {
                        long a0 = GC.GetAllocatedBytesForCurrentThread();
                        long t0 = Stopwatch.GetTimestamp();
                        var eff = EffectiveConfigurationResolver.Resolve(run + 1, synthInputs);
                        var sch = ConfigurationSchemaValidator.ValidateSchema(eff);
                        ms[run] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                        long delta = GC.GetAllocatedBytesForCurrentThread() - a0;
                        if (delta > peakAlgoAlloc) peakAlgoAlloc = delta;
                        Assert.Empty(sch);
                    }
                    var st = Summarize(ms);
                    _output.WriteLine($"[L4-004 SYNTH {nEntries,6:N0}] Min={st.Min:F3} ms | Median={st.Median:F3} ms | P95={st.P95:F3} ms | Max={st.Max:F3} ms | AlgoPeakAlloc={peakAlgoAlloc:N0} B");
                }

                // 2. Before (Full Uncached Cold) vs After (Warm Cache Hit & Single-Node Incremental) on same workload
                using var svc = new SystemConfigurationService(store, envReaderOverride: _ => null);
                await svc.ValidateConfigurationAsync(forceRefresh: true); // warm-up

                double[] coldUs = new double[15];
                long coldAllocTotal = 0;
                for (int i = 0; i < coldUs.Length; i++)
                {
                    long a0 = GC.GetAllocatedBytesForCurrentThread();
                    long t0 = Stopwatch.GetTimestamp();
                    var r = await svc.ValidateConfigurationAsync(forceRefresh: true);
                    coldUs[i] = Stopwatch.GetElapsedTime(t0).TotalMicroseconds;
                    coldAllocTotal += Math.Max(0, GC.GetAllocatedBytesForCurrentThread() - a0);
                    Assert.Equal(12, r.RecomputedNodes.Count);
                    Assert.Empty(r.ReusedNodes);
                }

                // Prime clean cache
                await svc.ValidateConfigurationAsync(forceRefresh: true);
                int evalsBeforeWarm = svc.EvaluationsExecuted;

                double[] warmUs = new double[30];
                long warmAllocTotal = 0;
                for (int i = 0; i < warmUs.Length; i++)
                {
                    long a0 = GC.GetAllocatedBytesForCurrentThread();
                    long t0 = Stopwatch.GetTimestamp();
                    var r = await svc.ValidateConfigurationAsync();
                    warmUs[i] = Stopwatch.GetElapsedTime(t0).TotalMicroseconds;
                    warmAllocTotal += Math.Max(0, GC.GetAllocatedBytesForCurrentThread() - a0);
                    Assert.Empty(r.RecomputedNodes);
                    Assert.Equal(12, r.ReusedNodes.Count);
                }
                Assert.Equal(evalsBeforeWarm, svc.EvaluationsExecuted); // Zero re-parsing on cache hits!

                // Incremental single-node recomputation (1 recomputed, 11 reused)
                double[] incUs = new double[15];
                for (int i = 0; i < incUs.Length; i++)
                {
                    var mutated = baseCfg with { ProcessPolicy = baseCfg.ProcessPolicy with { StartupTimeout = TimeSpan.FromSeconds(30 + i + 1) } };
                    long t0 = Stopwatch.GetTimestamp();
                    var r = await svc.ValidateConfigurationAsync(configOverride: mutated);
                    incUs[i] = Stopwatch.GetElapsedTime(t0).TotalMicroseconds;
                    Assert.Single(r.RecomputedNodes);
                    Assert.Equal(11, r.ReusedNodes.Count);
                }

                // Concurrent cache-hit throughput (8 tasks x 500 calls = 4,000 validations)
                await svc.ValidateConfigurationAsync(forceRefresh: true);
                var swConc = Stopwatch.StartNew();
                var concTasks = Enumerable.Range(0, 8).Select(async _ =>
                {
                    for (int k = 0; k < 500; k++)
                        await svc.ValidateConfigurationAsync();
                }).ToArray();
                await Task.WhenAll(concTasks);
                swConc.Stop();
                double throughputOps = 4000.0 / Math.Max(0.001, swConc.Elapsed.TotalSeconds);

                // Cleanup / Dispose latency
                double[] dispUs = new double[15];
                for (int i = 0; i < dispUs.Length; i++)
                {
                    var s = new SystemConfigurationService(store, envReaderOverride: _ => null);
                    long t0 = Stopwatch.GetTimestamp();
                    s.Dispose();
                    dispUs[i] = Stopwatch.GetElapsedTime(t0).TotalMicroseconds;
                }

                using var proc = Process.GetCurrentProcess();
                proc.Refresh();
                double wsMb = proc.WorkingSet64 / (1024.0 * 1024.0);

                var cSt = Summarize(coldUs);
                var wSt = Summarize(warmUs);
                var iSt = Summarize(incUs);
                var dSt = Summarize(dispUs);

                _output.WriteLine($"[L4-004 COLD FULL  ] Min={cSt.Min:F1} us | Median={cSt.Median:F1} us | P95={cSt.P95:F1} us | Max={cSt.Max:F1} us | AvgAlloc={coldAllocTotal / coldUs.Length:N0} B | Nodes=12/0");
                _output.WriteLine($"[L4-004 WARM CACHE ] Min={wSt.Min:F2} us | Median={wSt.Median:F2} us | P95={wSt.P95:F2} us | Max={wSt.Max:F2} us | AvgAlloc={warmAllocTotal / warmUs.Length:N0} B | Nodes=0/12");
                _output.WriteLine($"[L4-004 INCREMENTAL] Min={iSt.Min:F1} us | Median={iSt.Median:F1} us | P95={iSt.P95:F1} us | Max={iSt.Max:F1} us | Nodes=1/11");
                _output.WriteLine($"[L4-004 CONCURRENT ] 4,000 validations in {swConc.Elapsed.TotalMilliseconds:F2} ms -> {throughputOps:N0} ops/s | WorkingSet={wsMb:F1} MB");
                _output.WriteLine($"[L4-004 CLEANUP-US ] Min={dSt.Min:F2} us | Median={dSt.Median:F2} us | P95={dSt.P95:F2} us | Max={dSt.Max:F2} us");
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }
    }
}

