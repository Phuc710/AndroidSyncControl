using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.AndroidOs;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Host.Configuration;
using AndroidSyncControl.Infrastructure.Host.Discovery;
using AndroidSyncControl.Infrastructure.Host.Virtualization;
using AndroidSyncControl.Infrastructure.NativeRuntime.Art;
using AndroidSyncControl.Infrastructure.Virtualization;
using Xunit;
using Xunit.Abstractions;

namespace AndroidSyncControl.Tests.NativeRuntime
{
    [Collection("PerformanceBenchmarks")]
    public sealed class ArtRuntimeAndDexTests
    {
        private readonly ITestOutputHelper _output;

        public ArtRuntimeAndDexTests(ITestOutputHelper output)
        {
            _output = output;
        }

        private static string? FindRepoRoot()
        {
            string? dir = AppContext.BaseDirectory;
            while (dir is not null)
            {
                if (File.Exists(Path.Combine(dir, "AndroidSyncControl.sln")))
                    return dir;
                dir = Directory.GetParent(dir)?.FullName;
            }
            return null;
        }

        private static string? ResolveRealSdkRoot()
        {
            string? envSdk = Environment.GetEnvironmentVariable("ANDROID_HOME")
                             ?? Environment.GetEnvironmentVariable("ANDROID_SDK_ROOT");
            if (!string.IsNullOrWhiteSpace(envSdk) && Directory.Exists(envSdk))
                return envSdk;

            string localSdk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Android", "Sdk");
            if (Directory.Exists(localSdk)) return localSdk;

            string cSdk = @"C:\Android\Sdk";
            return Directory.Exists(cSdk) ? cSdk : null;
        }

        private static byte[] CreateValidDexBytes(string version = "035", uint totalSize = 256)
        {
            byte[] buf = new byte[totalSize];
            Encoding.ASCII.GetBytes($"dex\n{version}\0").CopyTo(buf, 0);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(32, 4), totalSize);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(36, 4), 112); // header_size
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(40, 4), 0x12345678u); // ENDIAN_CONSTANT
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(56, 4), 1);   // string_ids_size
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(60, 4), 112); // string_ids_off
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(104, 4), totalSize - 128); // data_size
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(108, 4), 128); // data_off
            return buf;
        }

        private static HostInfrastructureController CreateTempController(string tempDir, string? sdkPath, long availMb = 8192)
        {
            string cfgPath = Path.Combine(tempDir, "host.json");
            new AtomicConfigStore<HostInfrastructureConfig>(cfgPath, 1).Save(new HostInfrastructureConfig
            {
                VirtualizationPolicy = new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = sdkPath }
            });
            var hw = new HostHardwareSnapshot(
                "Windows 11", "X64", 8, 16L * 1024 * 1024 * 1024, availMb * 1024L * 1024L,
                Array.Empty<HostGpuAdapter>(),
                new HostDiskInfo("C:\\", 256L * 1024 * 1024 * 1024, 64L * 1024 * 1024 * 1024),
                DateTimeOffset.UtcNow,
                new HostMemoryInfo(true, 16L * 1024 * 1024 * 1024, availMb * 1024L * 1024L, 40));
            var hv = new HypervisorCapabilityReport(HypervisorBackend.Whpx, true, false, true, "WHPX");
            return new HostInfrastructureController(
                cfgPath,
                tempDir,
                hardwareProbeOverride: _ => Task.FromResult(hw),
                hypervisorProbeOverride: _ => Task.FromResult(hv));
        }

        // 01. Valid owned DEX artifact
        [Fact]
        public void T01_ValidDexArtifact_ParsedCorrectly()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l5_002_t01_{Guid.NewGuid():N}.dex");
            try
            {
                File.WriteAllBytes(temp, CreateValidDexBytes("038", 256));
                var rep = DexMetadataReader.InspectFile(temp);
                Assert.Equal(DexVerificationStatus.Valid, rep.Status);
                Assert.Equal("038", rep.DexVersion);
                Assert.Equal(256u, rep.DeclaredFileSize);
                Assert.Equal(112u, rep.HeaderSize);
                Assert.True(rep.IsLittleEndian);
                Assert.False(rep.RuntimeLoadVerified);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        // 02. Invalid format signature
        [Fact]
        public void T02_InvalidDexSignature_ReturnsInvalid()
        {
            byte[] bad = CreateValidDexBytes();
            bad[0] = (byte)'B'; bad[1] = (byte)'A'; bad[2] = (byte)'D';
            var rep = DexMetadataReader.ParseHeaderSpan(bad, "bad.dex", bad.Length);
            Assert.Equal(DexVerificationStatus.Invalid, rep.Status);
        }

        // 03. Unsupported format version
        [Fact]
        public void T03_UnsupportedDexVersion_ReturnsUnsupported()
        {
            byte[] ver = CreateValidDexBytes("999", 256);
            var rep = DexMetadataReader.ParseHeaderSpan(ver, "v999.dex", ver.Length);
            Assert.Equal(DexVerificationStatus.Unsupported, rep.Status);
        }

        // 03B. DEX 041 (120-byte container) must return Unsupported
        [Fact]
        public void T03B_DexVersion041_120ByteContainer_ReturnsUnsupported()
        {
            byte[] v041 = CreateValidDexBytes("041", 256);
            BinaryPrimitives.WriteUInt32LittleEndian(v041.AsSpan(36, 4), 120);
            var rep120 = DexMetadataReader.ParseHeaderSpan(v041, "v041_120.dex", v041.Length);
            Assert.Equal(DexVerificationStatus.Unsupported, rep120.Status);
            Assert.Equal("041", rep120.DexVersion);

            byte[] v041_112 = CreateValidDexBytes("041", 256);
            var rep112 = DexMetadataReader.ParseHeaderSpan(v041_112, "v041_112.dex", v041_112.Length);
            Assert.Equal(DexVerificationStatus.Unsupported, rep112.Status);
        }

        // 04. Truncated input
        [Fact]
        public void T04_TruncatedDexInput_ReturnsInvalid()
        {
            byte[] tiny = new byte[64];
            Encoding.ASCII.GetBytes("dex\n035\0").CopyTo(tiny, 0);
            var rep = DexMetadataReader.ParseHeaderSpan(tiny, "tiny.dex", tiny.Length);
            Assert.Equal(DexVerificationStatus.Invalid, rep.Status);
        }

        // 05. Invalid declared size
        [Fact]
        public void T05_InvalidDeclaredSize_ReturnsInvalid()
        {
            byte[] bad = CreateValidDexBytes("035", 256);
            BinaryPrimitives.WriteUInt32LittleEndian(bad.AsSpan(32, 4), 512);
            var rep = DexMetadataReader.ParseHeaderSpan(bad, "mismatch.dex", bad.Length);
            Assert.Equal(DexVerificationStatus.Invalid, rep.Status);
        }

        // 06. Out-of-bounds section
        [Fact]
        public void T06_OutOfBoundsSection_ReturnsInvalid()
        {
            byte[] bad = CreateValidDexBytes("035", 256);
            BinaryPrimitives.WriteUInt32LittleEndian(bad.AsSpan(60, 4), 1024); // string_ids_off > file_size
            var rep = DexMetadataReader.ParseHeaderSpan(bad, "oob.dex", bad.Length);
            Assert.Equal(DexVerificationStatus.Invalid, rep.Status);
        }

        // 07. Integer overflow boundary
        [Fact]
        public void T07_IntegerOverflowBoundary_ReturnsInvalid()
        {
            byte[] ovf = CreateValidDexBytes("035", 256);
            BinaryPrimitives.WriteUInt32LittleEndian(ovf.AsSpan(56, 4), uint.MaxValue / 2); // * 4 overflows or exceeds
            BinaryPrimitives.WriteUInt32LittleEndian(ovf.AsSpan(60, 4), 112);
            var rep = DexMetadataReader.ParseHeaderSpan(ovf, "ovf.dex", ovf.Length);
            Assert.Equal(DexVerificationStatus.Invalid, rep.Status);
        }

        // 08. Missing build dependency
        [Fact]
        public async Task T08_MissingBuildDependency_FailsCleanly()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l5_002_t08_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                string missingSdk = Path.Combine(temp, "missing_sdk");
                string fixtureDir = Path.Combine(temp, "fixture");
                Directory.CreateDirectory(fixtureDir);

                using var ctrl = CreateTempController(temp, missingSdk);
                await ctrl.InitializeAsync();
                var rep = await ctrl.ArtRuntimeVerifier.VerifyFixtureAndDexAsync(fixtureDir, Path.Combine(temp, "out"));
                Assert.False(rep.Succeeded);
                Assert.False(rep.LiveArtRuntimeVerified);
                Assert.Equal("NOT MEASURED", rep.ArtRuntimeMetricsStatus);
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }

        // 09. Build cancellation
        [Fact]
        public async Task T09_BuildCancellation_PropagatesOperationCanceled()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l5_002_t09_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                using var ctrl = CreateTempController(temp, null);
                await ctrl.InitializeAsync();
                using var cts = new CancellationTokenSource();
                cts.Cancel();

                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                    await ctrl.ArtRuntimeVerifier.VerifyFixtureAndDexAsync(
                        Path.Combine(temp, "fix"), Path.Combine(temp, "out"), ct: cts.Token));
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }

        // 10, 11, 12, 19: Real fixture build (including ArtRuntimeWorkloadProbe.java) + stale invalidation + concurrent + runtime unavailable
        [Fact]
        public async Task T10_T11_T12_T19_RealFixtureBuild_StaleInvalidation_Concurrent_And_RuntimeUnavailable()
        {
            string? realSdk = ResolveRealSdkRoot();
            string? repoRoot = FindRepoRoot();
            if (realSdk is null || repoRoot is null || !Directory.Exists(Path.Combine(realSdk, "build-tools")))
                return;

            string fixtureSrc = Path.Combine(repoRoot, "tests", "AndroidMemoryFixture");
            Assert.True(File.Exists(Path.Combine(fixtureSrc, "src", "com", "androidsynccontrol", "qa", "memory", "ArtRuntimeWorkloadProbe.java")));

            string temp = Path.Combine(Path.GetTempPath(), $"l5_002_real_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                string copiedFixture = Path.Combine(temp, "AndroidMemoryFixture");
                CopyDirectory(fixtureSrc, copiedFixture);
                string outDir = Path.Combine(temp, "out");

                using var ctrl = CreateTempController(temp, realSdk);
                await ctrl.InitializeAsync();

                // T10: Real build -> DEX -> DexMetadataReader
                var r1 = await ctrl.ArtRuntimeVerifier.VerifyFixtureAndDexAsync(copiedFixture, outDir);
                Assert.True(r1.Succeeded, string.Join(" | ", r1.Diagnostics));
                Assert.NotNull(r1.DexVerification);
                Assert.Equal(DexVerificationStatus.Valid, r1.DexVerification!.Status);
                Assert.False(r1.DexVerification.RuntimeLoadVerified);
                Assert.NotNull(r1.Compatibility);
                Assert.Equal(DexVerificationStatus.Valid, r1.Compatibility!.Status);
                // T19: Runtime evidence unavailable when Guest is not running
                Assert.False(r1.LiveArtRuntimeVerified);
                Assert.Equal("NOT MEASURED", r1.ArtRuntimeMetricsStatus);

                // T12: Concurrent validation hits cache / single-flight cleanly
                var concurrentTasks = Enumerable.Range(0, 8)
                    .Select(_ => ctrl.ArtRuntimeVerifier.VerifyFixtureAndDexAsync(copiedFixture, outDir))
                    .ToArray();
                var concurrentResults = await Task.WhenAll(concurrentTasks);
                Assert.All(concurrentResults, r => Assert.True(r.Succeeded));

                // T11: Modify Java source -> stale source invalidation
                string javaFile = Path.Combine(copiedFixture, "src", "com", "androidsynccontrol", "qa", "memory", "ArtRuntimeWorkloadProbe.java");
                File.AppendAllText(javaFile, "\n// stale invalidation marker\n");
                File.SetLastWriteTimeUtc(javaFile, DateTime.UtcNow.AddSeconds(2));

                var r3 = await ctrl.ArtRuntimeVerifier.VerifyFixtureAndDexAsync(copiedFixture, outDir);
                Assert.True(r3.Succeeded);
                Assert.False(r3.CacheHit);
                Assert.True(r3.StaleCacheInvalidated);
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }

        // 13, 14, 15, 16, 17: ArtPerformanceAnalyzer bounded ring, invalid samples, reset, dedup, stale session
        [Fact]
        public void T13_T14_T15_T16_T17_PerformanceAnalyzer_Bounded_Dedup_Invalid_Reset_Session()
        {
            var analyzer = new ArtPerformanceAnalyzer(windowCapacity: 4, initialSessionId: "s1");
            var t0 = DateTimeOffset.UtcNow;

            // T14: Invalid samples
            Assert.False(analyzer.TryIngestSample(new ArtObservationSample("s1", "a", t0, -1, 1, 10, 100, 0, 0, 1000, false)));
            Assert.False(analyzer.TryIngestSample(new ArtObservationSample("s1", "a", t0, double.NaN, 1, 10, 100, 0, 0, 1000, false)));
            Assert.Equal(2, analyzer.GetSnapshot().InvalidSampleCount);

            // T16: Duplicate observation
            var s1 = new ArtObservationSample("s1", "work", t0, 10, 2, 1000, 4096, 1, 0.5, 8192, false);
            Assert.True(analyzer.TryIngestSample(s1));
            Assert.False(analyzer.TryIngestSample(s1));
            Assert.Equal(1, analyzer.GetSnapshot().DeduplicatedCount);

            // T13: Bounded overflow (capacity 4, ingest 5 more)
            for (int i = 1; i <= 5; i++)
                Assert.True(analyzer.TryIngestSample(new ArtObservationSample("s1", $"w{i}", t0.AddMilliseconds(i), 5, 1, 500, 1024, 0, 0, 4096, false)));
            var snap = analyzer.GetSnapshot();
            Assert.Equal(4, snap.SampleCount);
            Assert.Equal(4, snap.WindowCapacity);

            // T15 & T17: Reset & stale session rejection
            analyzer.Reset("s2");
            Assert.Equal(0, analyzer.GetSnapshot().SampleCount);
            Assert.Equal("s2", analyzer.CurrentSessionId);
            Assert.False(analyzer.TryIngestSample(new ArtObservationSample("s1", "old", t0.AddSeconds(1), 5, 1, 100, 0, 0, 0, 0, false)));
            Assert.Equal(1, analyzer.GetSnapshot().InvalidSampleCount);
        }

        // 18. Low-memory backpressure
        [Fact]
        public async Task T18_LowMemoryBackpressure_RejectsHeavyBuild()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l5_002_t18_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                using var ctrl = CreateTempController(temp, null, availMb: 128);
                await ctrl.InitializeAsync();
                var rep = await ctrl.ArtRuntimeVerifier.VerifyFixtureAndDexAsync(
                    Path.Combine(temp, "fix"), Path.Combine(temp, "out"));
                Assert.False(rep.Succeeded);
                Assert.Equal(BuildAdmissionDecision.Rejected, rep.AdmissionPlan.Decision);
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }

        // 20. Diagnostic integration
        [Fact]
        public async Task T20_DiagnosticIntegration_PopulatesArtRuntimeReadiness()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l5_002_t20_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                using var ctrl = CreateTempController(temp, ResolveRealSdkRoot());
                await ctrl.InitializeAsync();
                var diag = await ctrl.DiagnosticsEngine.RunDiagnosticsAsync(forceRefresh: true);
                Assert.NotEqual(ReadinessState.NotTested, diag.ArtRuntimeReadiness);
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }

        // 21. Repeated initialization / disposal
        [Fact]
        public async Task T21_RepeatedInitializationAndDisposal_CleanLifecycle()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l5_002_t21_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                for (int i = 0; i < 10; i++)
                {
                    using var ctrl = CreateTempController(temp, null);
                    await ctrl.InitializeAsync();
                    var _ = ctrl.ArtRuntimeVerifier.PerformanceAnalyzer.GetSnapshot();
                }
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }

        // Release Benchmark
        [Fact]
        public async Task ReleaseBenchmark_ArtMetadata_Dex_FixtureBuild_And_Analyzer()
        {
            string? realSdk = ResolveRealSdkRoot();
            string? repoRoot = FindRepoRoot();
            if (realSdk is null || repoRoot is null || !Directory.Exists(Path.Combine(realSdk, "build-tools")))
                return;

            string fixtureSrc = Path.Combine(repoRoot, "tests", "AndroidMemoryFixture");
            string temp = Path.Combine(Path.GetTempPath(), $"l5_002_bench_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                string outDir = Path.Combine(temp, "out");
                using var ctrl = CreateTempController(temp, realSdk);
                await ctrl.InitializeAsync();

                // 1. Fixture Cold Build (N=2)
                var coldBuildMs = new double[2];
                string? dexPath = null;
                for (int i = 0; i < 2; i++)
                {
                    long t0 = Stopwatch.GetTimestamp();
                    var r = await ctrl.ArtRuntimeVerifier.VerifyFixtureAndDexAsync(fixtureSrc, outDir, forceRebuild: true);
                    coldBuildMs[i] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                    Assert.True(r.Succeeded, string.Join(" | ", r.Diagnostics));
                    dexPath = r.DexVerification?.FilePath;
                }
                Assert.NotNull(dexPath);

                // 2. Warm Cache Latency (N=100)
                var warmCacheMs = new double[100];
                for (int i = 0; i < 100; i++)
                {
                    long t0 = Stopwatch.GetTimestamp();
                    var r = await ctrl.ArtRuntimeVerifier.VerifyFixtureAndDexAsync(fixtureSrc, outDir);
                    warmCacheMs[i] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                    Assert.True(r.CacheHit);
                }

                // 3. Incremental Fixture Build via BuildToolchain (N=10)
                var incBuildMs = new double[10];
                for (int i = 0; i < 10; i++)
                {
                    long t0 = Stopwatch.GetTimestamp();
                    var br = await ctrl.BuildToolchain.BuildProjectFixtureAsync(fixtureSrc, outDir);
                    incBuildMs[i] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                    Assert.True(br.IncrementalCacheHit);
                }

                // 4. DEX Metadata Validation (N=100)
                DexMetadataReader.InspectFile(dexPath!); // JIT warm
                var dexMs = new double[100];
                long dexAlloc0 = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 100; i++)
                {
                    long t0 = Stopwatch.GetTimestamp();
                    var d = DexMetadataReader.InspectFile(dexPath!);
                    dexMs[i] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                    Assert.Equal(DexVerificationStatus.Valid, d.Status);
                }
                long dexAlloc = GC.GetAllocatedBytesForCurrentThread() - dexAlloc0;

                // 5. Event Processing Throughput (10,000 events)
                var analyzer = new ArtPerformanceAnalyzer(128, "bench");
                var baseTs = DateTimeOffset.UtcNow;
                long evT0 = Stopwatch.GetTimestamp();
                for (int i = 0; i < 10_000; i++)
                {
                    analyzer.TryIngestSample(new ArtObservationSample(
                        "bench", "s", baseTs.AddTicks(i), 2.0, 0.5, 1000, 1024, 0, 0, 4096, false));
                }
                double evMs = Stopwatch.GetElapsedTime(evT0).TotalMilliseconds;
                double evTput = 10_000.0 / Math.Max(0.0001, evMs / 1000.0);

                // 6. Cleanup latency
                long cleanT0 = Stopwatch.GetTimestamp();
                Directory.Delete(outDir, true);
                double cleanMs = Stopwatch.GetElapsedTime(cleanT0).TotalMilliseconds;

                using var proc = Process.GetCurrentProcess();
                proc.Refresh();

                LogStats("FixtureColdBuild(N=2)", coldBuildMs);
                LogStats("WarmArtCache(N=100)", warmCacheMs);
                LogStats("IncrementalFixtureBuild(N=10)", incBuildMs);
                LogStats("DexMetadataParse(N=100)", dexMs, $" | Alloc={dexAlloc} B");
                _output.WriteLine($"[L5-002 BENCH] Analyzer10kEvents={evMs:F3} ms ({evTput:N0} ev/s) | Cleanup={cleanMs:F3} ms | TestProcessWS={proc.WorkingSet64 / 1024.0 / 1024.0:F2} MB | ART_RUNTIME_METRICS=NOT MEASURED");
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }

        private void LogStats(string label, double[] samples, string extra = "")
        {
            double[] s = samples.OrderBy(x => x).ToArray();
            double min = s[0];
            double med = s.Length % 2 == 0 ? (s[s.Length / 2 - 1] + s[s.Length / 2]) / 2.0 : s[s.Length / 2];
            double p95 = s[Math.Min(s.Length - 1, (int)Math.Ceiling(0.95 * s.Length) - 1)];
            double max = s[^1];
            _output.WriteLine($"[L5-002 BENCH] {label}: Min={min:F3} | Med={med:F3} | P95={p95:F3} | Max={max:F3} ms{extra}");
        }

        private static void CopyDirectory(string src, string dst)
        {
            Directory.CreateDirectory(dst);
            foreach (string file in Directory.GetFiles(src))
                File.Copy(file, Path.Combine(dst, Path.GetFileName(file)), overwrite: true);
            foreach (string dir in Directory.GetDirectories(src))
                CopyDirectory(dir, Path.Combine(dst, Path.GetFileName(dir)));
        }
    }
}
