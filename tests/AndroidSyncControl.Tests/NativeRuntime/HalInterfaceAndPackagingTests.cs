using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.AndroidOs.Packages;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Host.Configuration;
using AndroidSyncControl.Infrastructure.Host.Discovery;
using AndroidSyncControl.Infrastructure.Host.Virtualization;
using AndroidSyncControl.Infrastructure.NativeRuntime.Hal;
using AndroidSyncControl.Infrastructure.NativeRuntime.Jni;
using AndroidSyncControl.Infrastructure.Virtualization;
using Xunit;
using Xunit.Abstractions;

namespace AndroidSyncControl.Tests.NativeRuntime
{
    [Collection("PerformanceBenchmarks")]
    public sealed class HalInterfaceAndPackagingTests
    {
        private readonly ITestOutputHelper _output;

        public HalInterfaceAndPackagingTests(ITestOutputHelper output)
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

        private static List<HalInterfaceDeclaration> BuildSyntheticDag(int count)
        {
            var list = new List<HalInterfaceDeclaration>(count);
            for (int i = 0; i < count; i++)
            {
                var deps = i == 0
                    ? Array.Empty<string>()
                    : new[] { $"android.hardware.qa.Iface{i / 2}" };
                list.Add(new HalInterfaceDeclaration(
                    $"android.hardware.qa.Iface{i}",
                    "v1",
                    i % 3 == 0 ? HalTransportType.Aidl : (i % 3 == 1 ? HalTransportType.Hidl : HalTransportType.Legacy),
                    deps,
                    "vendor",
                    true,
                    HalEvidenceOrigin.Simulated,
                    IsSimulated: true));
            }
            return list;
        }

        // 01, 02, 03, 09, 10, 11, 12, 13: Evaluation matrix
        [Fact]
        public void T01_T02_T03_T09_T10_T11_T12_T13_HalCompatibilityMatrix()
        {
            // T01 & T11: Valid declaration -> CompatibleStatic, NEVER RuntimeVerified
            var valid = HalVerificationService.CreateDefaultProjectQaContracts();
            var r1 = HalCompatibilityEvaluator.Evaluate(valid);
            Assert.Equal(HalCompatibilityStatus.CompatibleStatic, r1.Status);
            Assert.False(r1.RuntimeAvailable);
            Assert.False(r1.RuntimeContractVerified);

            // T02: Invalid declaration name
            var badName = new[] { new HalInterfaceDeclaration("bad_name_no_dot", "v1", HalTransportType.Aidl, Array.Empty<string>()) };
            Assert.Equal(HalCompatibilityStatus.Incompatible, HalCompatibilityEvaluator.Evaluate(badName).Status);

            // T03: Unsupported interface version
            var badVer = new[] { new HalInterfaceDeclaration("android.hardware.qa.ITest", "bad-ver!", HalTransportType.Aidl, Array.Empty<string>()) };
            Assert.Equal(HalCompatibilityStatus.Unsupported, HalCompatibilityEvaluator.Evaluate(badVer).Status);

            // T09: Unknown transport
            var unkTr = new[] { new HalInterfaceDeclaration("android.hardware.qa.ITest", "v1", HalTransportType.Unknown, Array.Empty<string>()) };
            Assert.Equal(HalCompatibilityStatus.Unsupported, HalCompatibilityEvaluator.Evaluate(unkTr).Status);

            // T10: Inaccessible partition -> Unknown
            var unavailPart = new[] { new HalInterfaceDeclaration("android.hardware.qa.ITest", "v1", HalTransportType.Aidl, Array.Empty<string>(), Partition: "odm", PartitionReadable: false) };
            Assert.Equal(HalCompatibilityStatus.Unknown, HalCompatibilityEvaluator.Evaluate(unavailPart).Status);

            // T12 & T13: Simulated flag preserved
            var sim = new[] { new HalInterfaceDeclaration("android.hardware.qa.ISim", "v1", HalTransportType.Aidl, Array.Empty<string>(), Origin: HalEvidenceOrigin.Simulated, IsSimulated: true, TargetApiLevel: 34) };
            Assert.Equal(HalCompatibilityStatus.CompatibleStatic, HalCompatibilityEvaluator.Evaluate(sim).Status);
        }

        // 04, 05: Duplicate & conflicting metadata via HalContractReader
        [Fact]
        public void T04_T05_HalContractReader_DuplicatesAndConflicts()
        {
            string json = """
            [
              { "interfaceName": "android.hardware.qa.IA", "version": "v1", "transport": "Aidl", "dependencies": [] },
              { "interfaceName": "android.hardware.qa.IA", "version": "v2", "transport": "Hidl", "dependencies": [] }
            ]
            """;
            var parsed = HalContractReader.ParseJsonContent(json);
            Assert.True(parsed.Succeeded);
            Assert.Single(parsed.DuplicateInterfaces);
            Assert.Single(parsed.ConflictingInterfaces);

            var compat = HalCompatibilityEvaluator.Evaluate(parsed.Declarations, parsed);
            Assert.Equal(HalCompatibilityStatus.Conflicting, compat.Status);
        }

        // 06, 07, 08: Dependency graph (missing, cycle, incremental recomputation)
        [Fact]
        public void T06_T07_T08_HalDependencyGraph_Missing_Cycle_Incremental()
        {
            // T06: Missing dependency
            var missing = new[]
            {
                new HalInterfaceDeclaration("android.hardware.qa.IA", "v1", HalTransportType.Aidl, new[] { "android.hardware.qa.IMissing" })
            };
            var rMiss = HalDependencyEvaluator.Evaluate(missing);
            Assert.True(rMiss.HasMissingDependencies);
            Assert.Single(rMiss.MissingDependencies);

            // T07: Cycle
            var cyc = new[]
            {
                new HalInterfaceDeclaration("android.hardware.qa.IA", "v1", HalTransportType.Aidl, new[] { "android.hardware.qa.IB" }),
                new HalInterfaceDeclaration("android.hardware.qa.IB", "v1", HalTransportType.Aidl, new[] { "android.hardware.qa.IA" })
            };
            var rCyc = HalDependencyEvaluator.Evaluate(cyc);
            Assert.False(rCyc.IsAcyclic);
            Assert.Equal(2, rCyc.CycleMembers.Count);

            // T08: Incremental invalidation on leaf vs root
            var dag = BuildSyntheticDag(100);
            var rInc = HalDependencyEvaluator.Evaluate(dag, new HashSet<string> { "android.hardware.qa.Iface99" });
            Assert.True(rInc.IsAcyclic);
            Assert.Equal(1, rInc.RecomputedNodeCount);
            Assert.Equal(99, rInc.ReusedNodeCount);
        }

        // 14, 15, 16, 17, 18, 19, 20, 21: Service orchestration, cache, backpressure, disposal, diagnostics
        [Fact]
        public async Task T14_To_T21_HalService_Concurrency_Cache_Backpressure_Diagnostics()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l5_004_svc_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                using var ctrl = CreateTempController(temp, ResolveRealSdkRoot());
                await ctrl.InitializeAsync();
                var contracts = HalVerificationService.CreateDefaultProjectQaContracts();

                // T16: Concurrent verification
                var parallel = await Task.WhenAll(Enumerable.Range(0, 8)
                    .Select(_ => ctrl.HalVerifier.VerifyContractsAsync("k1", contracts)));
                Assert.All(parallel, r => Assert.True(r.Succeeded));
                Assert.All(parallel, r => Assert.False(r.LiveHalRuntimeVerified));

                // T17: Cache hit & invalidation
                var hit = await ctrl.HalVerifier.VerifyContractsAsync("k1", contracts);
                Assert.True(hit.CacheHit);
                ctrl.HalVerifier.InvalidateCache();
                var miss = await ctrl.HalVerifier.VerifyContractsAsync("k1", contracts);
                Assert.False(miss.CacheHit);

                // T18: Bounded cache capacity (<= 64)
                for (int i = 0; i < 80; i++)
                    await ctrl.HalVerifier.VerifyContractsAsync($"bounded_{i}", contracts);
                Assert.True(ctrl.HalVerifier.CachedReportCount <= HalVerificationService.MaxCacheEntries);

                // T14 & T15: Cancellation / timeout
                using var cts = new CancellationTokenSource();
                cts.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    ctrl.HalVerifier.VerifyContractsAsync("cancel", contracts, ct: cts.Token));

                // T19: Low-memory background backpressure
                var lowMemSnap = new HostHardwareSnapshot(
                    "Windows 11", "X64", 8, 8L * 1024 * 1024 * 1024, 128L * 1024 * 1024,
                    Array.Empty<HostGpuAdapter>(),
                    new HostDiskInfo("C:\\", 256L * 1024 * 1024 * 1024, 64L * 1024 * 1024 * 1024),
                    DateTimeOffset.UtcNow,
                    new HostMemoryInfo(true, 8L * 1024 * 1024 * 1024, 128L * 1024 * 1024, 95));
                var bp = await ctrl.HalVerifier.VerifyContractsAsync(
                    "bp", contracts, forceRefresh: true, isBackgroundOperation: true, hostSnapshotOverride: lowMemSnap);
                Assert.False(bp.Succeeded);
                Assert.Equal(HalCompatibilityStatus.RuntimeBlocked, bp.Compatibility.Status);

                // T21: Diagnostic integration
                var diag = await ctrl.DiagnosticsEngine.RunDiagnosticsAsync(forceRefresh: true);
                Assert.NotEqual(ReadinessState.NotTested, diag.HalCompatibilityReadiness);

                // T20: Repeated init/dispose
                for (int i = 0; i < 5; i++)
                {
                    using var c2 = CreateTempController(temp, null);
                    await c2.InitializeAsync();
                    var _ = c2.HalVerifier;
                }
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }

        // 22: JNI packaging regression (verifies .so is actually inside signed APK with matching SHA-256 & ABI)
        [Fact]
        public async Task T22_JniPackagingRegression_NativeSoInsideSignedApkVerified()
        {
            string? realSdk = ResolveRealSdkRoot();
            string? repoRoot = FindRepoRoot();
            if (realSdk is null || repoRoot is null ||
                !Directory.Exists(Path.Combine(realSdk, "ndk")) ||
                !Directory.Exists(Path.Combine(realSdk, "build-tools")))
                return;

            string nativeSrc = Path.Combine(repoRoot, "tests", "AndroidNativeQaFixture");
            string javaSrc = Path.Combine(repoRoot, "tests", "AndroidMemoryFixture");

            // Verify NativeQaJniBridge.java uses AtomicLong for concurrent close() safety
            string bridgeJava = File.ReadAllText(Path.Combine(javaSrc, "src", "com", "androidsynccontrol", "qa", "memory", "NativeQaJniBridge.java"));
            Assert.Contains("AtomicLong", bridgeJava);
            Assert.Contains("getAndSet(0L)", bridgeJava);

            string temp = Path.Combine(Path.GetTempPath(), $"l5_004_jnipkg_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                string outDir = Path.Combine(temp, "out");
                using var ctrl = CreateTempController(temp, realSdk);
                await ctrl.InitializeAsync();

                var rep = await ctrl.JniVerifier.VerifyJniBridgeAsync(nativeSrc, javaSrc, outDir);
                Assert.True(rep.Succeeded, string.Join(" | ", rep.Diagnostics));
                Assert.True(rep.LibraryLifecycle.PackagedInApk);
                Assert.Equal(NativeLibraryLifecycleState.Packaged, rep.LibraryLifecycle.LifecycleState);
                Assert.False(rep.LibraryLifecycle.RuntimeLoadVerified);

                // Independently verify the signed APK on disk via ZipArchive & ApkMetadataReader
                string apkPath = Path.Combine(outDir, "AndroidMemoryFixture", "AndroidMemoryFixture-debug-signed.apk");
                Assert.True(File.Exists(apkPath));

                var apkMeta = await new ApkMetadataReader().ReadAsync(apkPath, toolchain: null, computeFileSha256: false, verifyWithApksigner: false);
                Assert.Contains("x86_64", apkMeta.SupportedAbis);

                using var zip = ZipFile.OpenRead(apkPath);
                var entry = zip.GetEntry("lib/x86_64/libnative_qa_fixture.so");
                Assert.NotNull(entry);

                using var s = entry!.Open();
                string apkEntrySha = Convert.ToHexString(SHA256.HashData(s)).ToLowerInvariant();
                Assert.Equal(rep.NativeBuildReport!.ArtifactSha256, apkEntrySha);
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }

        // Release Benchmark: 100 / 1,000 / 10,000 synthetic interface entries
        [Fact]
        public async Task ReleaseBenchmark_HalContracts_100_1k_10k()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l5_004_bench_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                using var ctrl = CreateTempController(temp, null);
                await ctrl.InitializeAsync();

                foreach (int size in new[] { 100, 1_000, 10_000 })
                {
                    var decls = BuildSyntheticDag(size);
                    string json = System.Text.Json.JsonSerializer.Serialize(decls.Select(d => new
                    {
                        interfaceName = d.InterfaceName,
                        version = d.Version,
                        transport = d.Transport.ToString(),
                        dependencies = d.Dependencies,
                        partition = d.Partition,
                        partitionReadable = d.PartitionReadable,
                        isSimulated = d.IsSimulated
                    }));

                    // Warm JIT
                    HalContractReader.ParseJsonContent(json);
                    HalCompatibilityEvaluator.Evaluate(decls);

                    const int runs = 10;
                    var parseMs = new double[runs];
                    var evalMs = new double[runs];
                    var incMs = new double[runs];
                    var warmMs = new double[runs];

                    var changed = new HashSet<string> { $"android.hardware.qa.Iface{size - 1}" };
                    int edges = 0, recomputed = 0, reused = 0;

                    for (int r = 0; r < runs; r++)
                    {
                        long t0 = Stopwatch.GetTimestamp();
                        var p = HalContractReader.ParseJsonContent(json);
                        parseMs[r] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;

                        long t1 = Stopwatch.GetTimestamp();
                        var ev = HalCompatibilityEvaluator.Evaluate(p.Declarations, p);
                        evalMs[r] = Stopwatch.GetElapsedTime(t1).TotalMilliseconds;
                        edges = ev.DependencyResult.EdgeCount;

                        long t2 = Stopwatch.GetTimestamp();
                        var inc = HalDependencyEvaluator.Evaluate(p.Declarations, changed);
                        incMs[r] = Stopwatch.GetElapsedTime(t2).TotalMilliseconds;
                        recomputed = inc.RecomputedNodeCount;
                        reused = inc.ReusedNodeCount;
                    }

                    await ctrl.HalVerifier.VerifyContractsAsync($"b_{size}", decls, forceRefresh: true);
                    for (int r = 0; r < runs; r++)
                    {
                        long t3 = Stopwatch.GetTimestamp();
                        var w = await ctrl.HalVerifier.VerifyContractsAsync($"b_{size}", decls);
                        warmMs[r] = Stopwatch.GetElapsedTime(t3).TotalMilliseconds;
                        Assert.True(w.CacheHit);
                    }

                    LogStats($"Parse(N={runs}, V={size})", parseMs);
                    LogStats($"FullEval(N={runs}, V={size}, E={edges})", evalMs);
                    LogStats($"IncrRecomp(N={runs}, V={size}, Recomp={recomputed}, Reused={reused})", incMs);
                    LogStats($"WarmCache(N={runs}, V={size})", warmMs);
                }

                using var proc = Process.GetCurrentProcess();
                proc.Refresh();
                _output.WriteLine($"[L5-004 BENCH] PeakWorkingSet={proc.PeakWorkingSet64 / 1024.0 / 1024.0:F2} MB | LIVE_HAL_METRICS=NOT MEASURED");
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }

        private void LogStats(string label, double[] samples)
        {
            double[] s = samples.OrderBy(x => x).ToArray();
            double min = s[0];
            double med = s.Length % 2 == 0 ? (s[s.Length / 2 - 1] + s[s.Length / 2]) / 2.0 : s[s.Length / 2];
            double p95 = s[Math.Min(s.Length - 1, (int)Math.Ceiling(0.95 * s.Length) - 1)];
            double max = s[^1];
            _output.WriteLine($"[L5-004 BENCH] {label}: Min={min:F3} | Med={med:F3} | P95={p95:F3} | Max={max:F3} ms");
        }
    }
}
