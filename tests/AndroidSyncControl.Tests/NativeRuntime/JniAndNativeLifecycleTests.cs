using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.AndroidOs;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Host.Configuration;
using AndroidSyncControl.Infrastructure.Host.Discovery;
using AndroidSyncControl.Infrastructure.Host.Virtualization;
using AndroidSyncControl.Infrastructure.NativeRuntime;
using AndroidSyncControl.Infrastructure.NativeRuntime.Jni;
using AndroidSyncControl.Infrastructure.Virtualization;
using Xunit;
using Xunit.Abstractions;

namespace AndroidSyncControl.Tests.NativeRuntime
{
    [Collection("PerformanceBenchmarks")]
    public sealed class JniAndNativeLifecycleTests
    {
        private readonly ITestOutputHelper _output;

        public JniAndNativeLifecycleTests(ITestOutputHelper output)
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

        // 01, 02, 03, 07, 08, 09, 13: JNI contract validation matrix
        [Fact]
        public void T01_T02_T03_T07_T08_T09_T13_JniContractValidationMatrix()
        {
            // T01: Valid contract
            var baseline = JniContractEvaluator.CreateDefaultQaBridgeContract();
            var r1 = JniContractEvaluator.Evaluate(baseline, baseline);
            Assert.Equal(JniContractStatus.Valid, r1.Status);
            Assert.Equal(baseline.Methods.Count, r1.ValidatedMethodCount);
            // T13: Buffer ownership methods verified
            Assert.Contains(baseline.Methods, m => m.RequiresBufferOwnership && m.MethodName == "nativeAllocateOwnedBuffer");
            Assert.Contains(baseline.Methods, m => m.RequiresBufferOwnership && m.MethodName == "nativeReleaseOwnedBuffer");

            // T02: Invalid parameter contract
            var badParams = baseline with
            {
                Methods = baseline.Methods.Select(m => m.MethodName == "nativeComputeChecksum"
                    ? m with { ParameterTypes = new[] { "I" } }
                    : m).ToArray()
            };
            Assert.Equal(JniContractStatus.Invalid, JniContractEvaluator.Evaluate(badParams, baseline).Status);

            // T03: Return type mismatch
            var badRet = baseline with
            {
                Methods = baseline.Methods.Select(m => m.MethodName == "nativeGetContractAbiVersion"
                    ? m with { ReturnType = "V" }
                    : m).ToArray()
            };
            Assert.Equal(JniContractStatus.Invalid, JniContractEvaluator.Evaluate(badRet, baseline).Status);

            // T07: Null input
            Assert.Equal(JniContractStatus.Invalid, JniContractEvaluator.Evaluate(null).Status);

            // T08: Maximum allowed input size
            var maxContract = baseline with
            {
                MaxBufferBytes = JniContractEvaluator.AbsoluteMaxBufferBytes,
                Methods = new[]
                {
                    baseline.Methods[2] with { MaxArrayElements = JniContractEvaluator.AbsoluteMaxArrayElements }
                }
            };
            Assert.Equal(JniContractStatus.Valid, JniContractEvaluator.Evaluate(maxContract).Status);

            // T09: Input exceeds resource limit
            var overBuf = baseline with { MaxBufferBytes = JniContractEvaluator.AbsoluteMaxBufferBytes + 1 };
            Assert.Equal(JniContractStatus.Invalid, JniContractEvaluator.Evaluate(overBuf).Status);

            var overArr = baseline with
            {
                Methods = new[]
                {
                    baseline.Methods[2] with { MaxArrayElements = JniContractEvaluator.AbsoluteMaxArrayElements + 1 }
                }
            };
            Assert.Equal(JniContractStatus.Invalid, JniContractEvaluator.Evaluate(overArr).Status);
        }

        // 04, 05, 06, 10: Native library lifecycle verification (missing, invalid ELF, unsupported ABI)
        [Fact]
        public async Task T04_T05_T06_T10_NativeLibraryLifecycle_Missing_Invalid_UnsupportedAbi()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l5_003_life_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                using var ctrl = CreateTempController(temp, ResolveRealSdkRoot());
                await ctrl.InitializeAsync();
                var tc = await ctrl.NativeToolchainDiscovery.DiscoverAsync();

                // T06: Missing native artifact
                var missing = NativeLibraryLifecycleVerifier.VerifyArtifact(
                    "native_qa_fixture", Path.Combine(temp, "missing.so"), "x86_64", 21, tc);
                Assert.Equal(NativeLibraryLifecycleState.NotBuilt, missing.LifecycleState);
                Assert.False(missing.RuntimeLoadVerified);

                // T05 & T10: Invalid native artifact
                string badSo = Path.Combine(temp, "bad.so");
                File.WriteAllBytes(badSo, new byte[] { 0x4D, 0x5A, 0x00, 0x00 });
                var invalid = NativeLibraryLifecycleVerifier.VerifyArtifact(
                    "native_qa_fixture", badSo, "x86_64", 21, tc);
                Assert.Equal(NativeLibraryLifecycleState.Failed, invalid.LifecycleState);
                Assert.False(invalid.RuntimeLoadVerified);

                // T04: Unsupported ABI
                var unsup = NativeLibraryLifecycleVerifier.VerifyArtifact(
                    "native_qa_fixture", badSo, "mips64", 21, tc);
                Assert.Equal(NativeLibraryLifecycleState.Failed, unsup.LifecycleState);
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }

        // 11 & 12: Repeated initialization & deterministic cleanup
        [Fact]
        public async Task T11_T12_RepeatedInit_And_Cleanup()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l5_003_init_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                for (int i = 0; i < 5; i++)
                {
                    using var ctrl = CreateTempController(temp, null);
                    await ctrl.InitializeAsync();
                    var _ = ctrl.JniVerifier;
                }
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }

        // 14: Cancellation
        [Fact]
        public async Task T14_Cancellation_PropagatesOperationCanceled()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l5_003_cancel_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                using var ctrl = CreateTempController(temp, null);
                await ctrl.InitializeAsync();
                using var cts = new CancellationTokenSource();
                cts.Cancel();

                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                    await ctrl.JniVerifier.VerifyJniBridgeAsync(
                        Path.Combine(temp, "n"), Path.Combine(temp, "j"), Path.Combine(temp, "o"), ct: cts.Token));
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }

        // 18: Memory pressure rejection
        [Fact]
        public async Task T18_MemoryPressureRejection_BlocksJniBuild()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l5_003_mem_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                using var ctrl = CreateTempController(temp, ResolveRealSdkRoot(), availMb: 128);
                await ctrl.InitializeAsync();

                var rep = await ctrl.JniVerifier.VerifyJniBridgeAsync(
                    Path.Combine(temp, "n"), Path.Combine(temp, "j"), Path.Combine(temp, "o"));
                Assert.False(rep.Succeeded);
                Assert.Equal(BuildAdmissionDecision.Rejected, rep.AdmissionPlan.Decision);
                Assert.Equal(NativeLibraryLifecycleState.NotBuilt, rep.LibraryLifecycle.LifecycleState);
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }

        // 12, 15, 16, 17, 19: Real NDK jni.h + Java APK build, cache hit, stale invalidation, concurrent, runtime unavailable, cleanup
        [Fact]
        public async Task T12_T15_T16_T17_T19_RealJniBridgeBuild_Cache_Invalidation_Concurrent_Cleanup()
        {
            string? realSdk = ResolveRealSdkRoot();
            string? repoRoot = FindRepoRoot();
            if (realSdk is null || repoRoot is null ||
                !Directory.Exists(Path.Combine(realSdk, "ndk")) ||
                !Directory.Exists(Path.Combine(realSdk, "build-tools")))
                return;

            string nativeSrc = Path.Combine(repoRoot, "tests", "AndroidNativeQaFixture");
            string javaSrc = Path.Combine(repoRoot, "tests", "AndroidMemoryFixture");
            Assert.True(File.Exists(Path.Combine(nativeSrc, "src", "native_qa_jni.cpp")));
            Assert.True(File.Exists(Path.Combine(javaSrc, "src", "com", "androidsynccontrol", "qa", "memory", "NativeQaJniBridge.java")));

            string temp = Path.Combine(Path.GetTempPath(), $"l5_003_real_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                string copiedNative = Path.Combine(temp, "AndroidNativeQaFixture");
                string copiedJava = Path.Combine(temp, "AndroidMemoryFixture");
                CopyDirectory(nativeSrc, copiedNative);
                CopyDirectory(javaSrc, copiedJava);
                string outDir = Path.Combine(temp, "out");

                using var ctrl = CreateTempController(temp, realSdk);
                await ctrl.InitializeAsync();

                // Cold build & verification
                var r1 = await ctrl.JniVerifier.VerifyJniBridgeAsync(copiedNative, copiedJava, outDir);
                Assert.True(r1.Succeeded, string.Join(" | ", r1.Diagnostics));
                Assert.Equal(JniContractStatus.Valid, r1.ContractEvaluation.Status);
                Assert.True(r1.LibraryLifecycle.LifecycleState is NativeLibraryLifecycleState.Packaged or NativeLibraryLifecycleState.AbiCompatible);
                // T19: Runtime evidence unavailable
                Assert.False(r1.LibraryLifecycle.RuntimeLoadVerified);
                Assert.False(r1.LibraryLifecycle.ExecutionVerified);
                Assert.False(r1.LiveJniRuntimeVerified);
                Assert.Equal("NOT MEASURED", r1.JniRuntimeMetricsStatus);

                // T15 & T17: Concurrent cache hit
                var concurrent = await Task.WhenAll(Enumerable.Range(0, 4)
                    .Select(_ => ctrl.JniVerifier.VerifyJniBridgeAsync(copiedNative, copiedJava, outDir)));
                Assert.All(concurrent, r => Assert.True(r.Succeeded));
                Assert.All(concurrent, r => Assert.True(r.CacheHit));

                // T16: Modify native_qa_jni.cpp -> stale cache invalidated
                string jniCpp = Path.Combine(copiedNative, "src", "native_qa_jni.cpp");
                File.AppendAllText(jniCpp, "\n// stale jni invalidation marker\n");
                File.SetLastWriteTimeUtc(jniCpp, DateTime.UtcNow.AddSeconds(2));

                var r3 = await ctrl.JniVerifier.VerifyJniBridgeAsync(copiedNative, copiedJava, outDir);
                Assert.True(r3.Succeeded);
                Assert.False(r3.CacheHit);
                Assert.True(r3.StaleCacheInvalidated);

                // T12: Deterministic cleanup
                var r4 = await ctrl.JniVerifier.VerifyJniBridgeAsync(copiedNative, copiedJava, outDir, cleanupAfterVerify: true);
                Assert.True(r4.Succeeded);
                Assert.False(Directory.Exists(outDir));
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }

        // 20: Diagnostic integration
        [Fact]
        public async Task T20_DiagnosticIntegration_PopulatesJniCompatibilityReadiness()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l5_003_t20_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                using var ctrl = CreateTempController(temp, ResolveRealSdkRoot());
                await ctrl.InitializeAsync();
                var diag = await ctrl.DiagnosticsEngine.RunDiagnosticsAsync(forceRefresh: true);
                Assert.NotEqual(ReadinessState.NotTested, diag.JniCompatibilityReadiness);
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }

        // Release Benchmark
        [Fact]
        public async Task ReleaseBenchmark_JniContract_Lifecycle_And_Build()
        {
            string? realSdk = ResolveRealSdkRoot();
            string? repoRoot = FindRepoRoot();
            if (realSdk is null || repoRoot is null ||
                !Directory.Exists(Path.Combine(realSdk, "ndk")) ||
                !Directory.Exists(Path.Combine(realSdk, "build-tools")))
                return;

            string nativeSrc = Path.Combine(repoRoot, "tests", "AndroidNativeQaFixture");
            string javaSrc = Path.Combine(repoRoot, "tests", "AndroidMemoryFixture");
            string temp = Path.Combine(Path.GetTempPath(), $"l5_003_bench_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                string outDir = Path.Combine(temp, "out");
                using var ctrl = CreateTempController(temp, realSdk);
                await ctrl.InitializeAsync();

                var contract = JniContractEvaluator.CreateDefaultQaBridgeContract();
                JniContractEvaluator.Evaluate(contract, contract); // JIT warm

                // 1. Contract validation latency (N=100)
                var contractMs = new double[100];
                long alloc0 = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 100; i++)
                {
                    long t0 = Stopwatch.GetTimestamp();
                    var c = JniContractEvaluator.Evaluate(contract, contract);
                    contractMs[i] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                    Assert.Equal(JniContractStatus.Valid, c.Status);
                }
                long contractAlloc = GC.GetAllocatedBytesForCurrentThread() - alloc0;

                // 2. Cold JNI Bridge Build (N=2)
                var coldMs = new double[2];
                string? soPath = null;
                for (int i = 0; i < 2; i++)
                {
                    long t0 = Stopwatch.GetTimestamp();
                    var r = await ctrl.JniVerifier.VerifyJniBridgeAsync(nativeSrc, javaSrc, outDir, forceRebuild: true);
                    coldMs[i] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                    Assert.True(r.Succeeded, string.Join(" | ", r.Diagnostics));
                    soPath = r.LibraryLifecycle.LibraryPath;
                }
                Assert.NotNull(soPath);

                // 3. Incremental JNI Cache Hit (N=20)
                var incMs = new double[20];
                for (int i = 0; i < 20; i++)
                {
                    long t0 = Stopwatch.GetTimestamp();
                    var r = await ctrl.JniVerifier.VerifyJniBridgeAsync(nativeSrc, javaSrc, outDir);
                    incMs[i] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                    Assert.True(r.CacheHit);
                }

                // 4. Lifecycle ELF+ABI+SHA256 verification (N=50)
                var tc = await ctrl.NativeToolchainDiscovery.DiscoverAsync();
                var lifeMs = new double[50];
                for (int i = 0; i < 50; i++)
                {
                    long t0 = Stopwatch.GetTimestamp();
                    var l = NativeLibraryLifecycleVerifier.VerifyArtifact("native_qa_fixture", soPath, "x86_64", 21, tc, packagedInApk: true);
                    lifeMs[i] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                    Assert.Equal(NativeLibraryLifecycleState.Packaged, l.LifecycleState);
                }

                // 5. Cleanup latency
                long cleanT0 = Stopwatch.GetTimestamp();
                Directory.Delete(outDir, true);
                double cleanMs = Stopwatch.GetElapsedTime(cleanT0).TotalMilliseconds;

                using var proc = Process.GetCurrentProcess();
                proc.Refresh();

                LogStats("ContractValidation(N=100)", contractMs, $" | Alloc={contractAlloc} B");
                LogStats("LifecycleVerify(N=50)", lifeMs);
                LogStats("ColdJniBridgeBuild(N=2)", coldMs);
                LogStats("IncrementalJniCache(N=20)", incMs);
                _output.WriteLine($"[L5-003 BENCH] Cleanup={cleanMs:F3} ms | TestProcessWS={proc.WorkingSet64 / 1024.0 / 1024.0:F2} MB | LIVE_JNI_METRICS=NOT MEASURED");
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
            _output.WriteLine($"[L5-003 BENCH] {label}: Min={min:F3} | Med={med:F3} | P95={p95:F3} | Max={max:F3} ms{extra}");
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

