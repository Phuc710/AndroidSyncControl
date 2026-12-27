using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.AndroidOs;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Host.Discovery;
using AndroidSyncControl.Infrastructure.Host.Storage;
using AndroidSyncControl.Infrastructure.Host.Virtualization;
using AndroidSyncControl.Infrastructure.Virtualization;
using Xunit;
using Xunit.Abstractions;

namespace AndroidSyncControl.Tests.AndroidOs
{
    /// <summary>
    /// Host-side unit, incremental cache, failure-mode, and real-JDK compilation tests for
    /// L4.1 AndroidBuildToolchainService. Strictly distinguishes CompilationStatus, PackagingStatus,
    /// and InstrumentationStatus (NotTested while Live Android Guest is BLOCKED).
    /// </summary>
    public sealed class AndroidBuildToolchainTests
    {
        private readonly ITestOutputHelper _output;

        public AndroidBuildToolchainTests(ITestOutputHelper output)
        {
            _output = output;
        }

        private static (string SdkDir, string JavaHome) CreateSyntheticToolchainDirs(
            string root,
            bool withBuildTools = true,
            bool withPlatformJar = true)
        {
            string sdkDir = Path.Combine(root, "sdk");
            Directory.CreateDirectory(Path.Combine(sdkDir, "emulator"));
            File.WriteAllText(Path.Combine(sdkDir, "emulator", "emulator.exe"), "stub");
            Directory.CreateDirectory(Path.Combine(sdkDir, "platform-tools"));
            File.WriteAllText(Path.Combine(sdkDir, "platform-tools", "adb.exe"), "stub");

            if (withPlatformJar)
            {
                string plat = Path.Combine(sdkDir, "platforms", "android-34");
                Directory.CreateDirectory(plat);
                File.WriteAllBytes(Path.Combine(plat, "android.jar"), new byte[256]);
            }

            if (withBuildTools)
            {
                string bt = Path.Combine(sdkDir, "build-tools", "34.0.0");
                Directory.CreateDirectory(bt);
                File.WriteAllText(Path.Combine(bt, "aidl.exe"), "stub");
                File.WriteAllText(Path.Combine(bt, "aapt2.exe"), "stub");
                File.WriteAllText(Path.Combine(bt, "d8.bat"), "stub");
                File.WriteAllText(Path.Combine(bt, "zipalign.exe"), "stub");
                File.WriteAllText(Path.Combine(bt, "apksigner.bat"), "stub");
            }

            string javaHome = Path.Combine(root, "jdk");
            Directory.CreateDirectory(Path.Combine(javaHome, "bin"));
            File.WriteAllText(Path.Combine(javaHome, "bin", "javac.exe"), "stub");
            File.WriteAllText(Path.Combine(javaHome, "bin", "java.exe"), "stub");
            File.WriteAllText(Path.Combine(javaHome, "bin", "keytool.exe"), "stub");

            return (sdkDir, javaHome);
        }

        private static string CreateSyntheticFixture(
            string root,
            string folderName,
            string packageName = "com.androidsynccontrol.qa.sample",
            bool withAidl = false,
            bool withManifest = true)
        {
            string dir = Path.Combine(root, folderName);
            Directory.CreateDirectory(Path.Combine(dir, "src"));
            if (withManifest)
                File.WriteAllText(Path.Combine(dir, "AndroidManifest.xml"), $"<manifest package=\"{packageName}\"><application /></manifest>");
            File.WriteAllText(Path.Combine(dir, "src", "Sample.java"), $"package {packageName};\npublic final class Sample {{ public static int ok() {{ return 1; }} }}\n");
            if (withAidl)
            {
                Directory.CreateDirectory(Path.Combine(dir, "aidl"));
                File.WriteAllText(Path.Combine(dir, "aidl", "ISample.aidl"), $"package {packageName};\ninterface ISample {{ int ping(); }}\n");
            }
            return dir;
        }

        private static string? FindRepoRoot()
        {
            string? dir = AppContext.BaseDirectory;
            while (!string.IsNullOrEmpty(dir))
            {
                if (File.Exists(Path.Combine(dir, "AndroidSyncControl.sln")))
                    return dir;
                dir = Directory.GetParent(dir)?.FullName;
            }
            return null;
        }

        [Fact]
        public async Task BuildToolchain_MissingBuildToolsIncompatibleJdkInvalidPackageFailedCompileAndFullMockApkPipeline()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l4_001_neg_{Guid.NewGuid():N}");
            try
            {
                var storageMgr = new SnapshotIntegrityManager();

                // 1. Missing Android SDK Build Tools -> CanCompileAidl=false, CanPackageAndSignApk=false, explicit install command
                var (sdkNoBt, jdk1) = CreateSyntheticToolchainDirs(Path.Combine(tempDir, "t1"), withBuildTools: false);
                Task<ProcessExecutionResult> RunnerOkJdk17(string exe, string args, TimeSpan t, CancellationToken ct)
                {
                    if (args.Contains("-version") && exe.EndsWith("javac.exe", StringComparison.OrdinalIgnoreCase))
                        return Task.FromResult(new ProcessExecutionResult(ProcessExecutionStatus.Success, 0, "javac 17.0.12\n", string.Empty));
                    if (args.Contains("-version"))
                        return Task.FromResult(new ProcessExecutionResult(ProcessExecutionStatus.Success, 0, "Android emulator version 37.3.10.0\n", string.Empty));
                    if (args.Contains("-accel-check"))
                        return Task.FromResult(new ProcessExecutionResult(ProcessExecutionStatus.Success, 0, "accel:\n0\nWHPX usable\n", string.Empty));
                    return Task.FromResult(new ProcessExecutionResult(ProcessExecutionStatus.Success, 0, "Android Debug Bridge version 1.0.41\n", string.Empty));
                }

                using (var sdk = new AndroidSdkDiscoveryService(new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = sdkNoBt }, processRunnerOverride: RunnerOkJdk17))
                using (var tc = new AndroidBuildToolchainService(sdk, storageMgr, processRunnerOverride: RunnerOkJdk17, envReaderOverride: k => k == "JAVA_HOME" ? jdk1 : null))
                {
                    var inv = await tc.DiscoverToolchainAsync(forceRefresh: true);
                    Assert.True(inv.CanCompileJavaAgainstAndroidJar);
                    Assert.False(inv.CanCompileAidl);
                    Assert.False(inv.CanPackageAndSignApk);
                    Assert.Contains(inv.RecommendedInstallCommands, c => c.Contains("build-tools;34.0.0"));

                    // AIDL fixture blocked cleanly when aidl.exe missing
                    string aidlFix = CreateSyntheticFixture(Path.Combine(tempDir, "t1"), "BinderFix", withAidl: true);
                    var aidlRep = await tc.BuildProjectFixtureAsync(aidlFix, Path.Combine(tempDir, "t1_out"));
                    Assert.Equal(BuildStageStatus.Blocked, aidlRep.CompilationStatus);
                    Assert.Equal(BuildStageStatus.Blocked, aidlRep.PackagingStatus);
                    Assert.Equal(BuildStageStatus.NotTested, aidlRep.InstrumentationStatus);

                    // Third-party package rejected immediately at ManifestValidation!
                    string evilFix = CreateSyntheticFixture(Path.Combine(tempDir, "t1"), "EvilFix", packageName: "com.thirdparty.evil");
                    var evilRep = await tc.BuildProjectFixtureAsync(evilFix, Path.Combine(tempDir, "t1_out"));
                    Assert.False(evilRep.PackageOwnershipVerified);
                    Assert.Equal(BuildStageStatus.Blocked, evilRep.CompilationStatus);

                    // Missing AndroidManifest.xml -> Failed
                    string noManFix = CreateSyntheticFixture(Path.Combine(tempDir, "t1"), "NoManFix", withManifest: false);
                    var noManRep = await tc.BuildProjectFixtureAsync(noManFix, Path.Combine(tempDir, "t1_out"));
                    Assert.Equal(BuildStageStatus.Failed, noManRep.CompilationStatus);
                }

                // 2. Incompatible JDK (Java 8 < minimum JDK 11) -> Unsupported & JavaCompilation Blocked
                var (sdk2, jdkOld) = CreateSyntheticToolchainDirs(Path.Combine(tempDir, "t2"), withBuildTools: true);
                Task<ProcessExecutionResult> RunnerJdk8(string exe, string args, TimeSpan t, CancellationToken ct)
                {
                    if (exe.EndsWith("javac.exe", StringComparison.OrdinalIgnoreCase))
                        return Task.FromResult(new ProcessExecutionResult(ProcessExecutionStatus.Success, 0, string.Empty, "javac 1.8.0_361\n"));
                    return RunnerOkJdk17(exe, args, t, ct);
                }
                using (var sdk = new AndroidSdkDiscoveryService(new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = sdk2 }, processRunnerOverride: RunnerJdk8))
                using (var tc = new AndroidBuildToolchainService(sdk, storageMgr, processRunnerOverride: RunnerJdk8, envReaderOverride: k => k == "JAVA_HOME" ? jdkOld : null))
                {
                    var inv = await tc.DiscoverToolchainAsync(forceRefresh: true);
                    Assert.Equal(CapabilityState.Unsupported, inv.JdkJavac.State);
                    Assert.False(inv.CanCompileJavaAgainstAndroidJar);
                }

                // 3. Failed compilation (exit=1) & Invalid artifact (exit=0, 0 .class files)
                var (sdk3, jdk3) = CreateSyntheticToolchainDirs(Path.Combine(tempDir, "t3"), withBuildTools: true);
                string fix3 = CreateSyntheticFixture(Path.Combine(tempDir, "t3"), "FailFix");

                Task<ProcessExecutionResult> RunnerCompileFail(string exe, string args, TimeSpan t, CancellationToken ct)
                {
                    if (exe.EndsWith("javac.exe", StringComparison.OrdinalIgnoreCase) && !args.Contains("-version"))
                        return Task.FromResult(new ProcessExecutionResult(ProcessExecutionStatus.ProcessFailure, 1, string.Empty, "Sample.java:1: error: ';' expected\n"));
                    return RunnerOkJdk17(exe, args, t, ct);
                }
                using (var sdk = new AndroidSdkDiscoveryService(new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = sdk3 }, processRunnerOverride: RunnerCompileFail))
                using (var tc = new AndroidBuildToolchainService(sdk, storageMgr, processRunnerOverride: RunnerCompileFail, envReaderOverride: k => k == "JAVA_HOME" ? jdk3 : null))
                {
                    var failRep = await tc.BuildProjectFixtureAsync(fix3, Path.Combine(tempDir, "t3_out1"));
                    Assert.Equal(BuildStageStatus.Failed, failRep.CompilationStatus);
                    Assert.Equal(BuildStageStatus.Blocked, failRep.PackagingStatus);
                }

                using (var sdk = new AndroidSdkDiscoveryService(new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = sdk3 }, processRunnerOverride: RunnerOkJdk17))
                using (var tc = new AndroidBuildToolchainService(sdk, storageMgr, processRunnerOverride: RunnerOkJdk17, envReaderOverride: k => k == "JAVA_HOME" ? jdk3 : null))
                {
                    // Stub javac exits 0 without writing any .class files -> detected as invalid build artifact!
                    var emptyArtifactRep = await tc.BuildProjectFixtureAsync(fix3, Path.Combine(tempDir, "t3_out2"));
                    Assert.Equal(BuildStageStatus.Failed, emptyArtifactRep.CompilationStatus);
                }

                // 4. Full 6-stage pipeline with mocked official Build Tools producing verified .class + signed .apk
                string fullOut = Path.Combine(tempDir, "t4_out");
                Task<ProcessExecutionResult> RunnerFullPipeline(string exe, string args, TimeSpan t, CancellationToken ct)
                {
                    if (exe.EndsWith("aidl.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        string genDir = Path.Combine(fullOut, "FullFix", "gen");
                        Directory.CreateDirectory(genDir);
                        File.WriteAllText(Path.Combine(genDir, "ISample.java"), "// stub");
                        return Task.FromResult(new ProcessExecutionResult(ProcessExecutionStatus.Success, 0, string.Empty, string.Empty));
                    }
                    if (exe.EndsWith("javac.exe", StringComparison.OrdinalIgnoreCase) && !args.Contains("-version"))
                    {
                        string clsDir = Path.Combine(fullOut, "FullFix", "classes");
                        Directory.CreateDirectory(clsDir);
                        File.WriteAllBytes(Path.Combine(clsDir, "Sample.class"), new byte[] { 0xCA, 0xFE, 0xBA, 0xBE, 0x00, 0x00, 0x00, 0x37 });
                        return Task.FromResult(new ProcessExecutionResult(ProcessExecutionStatus.Success, 0, string.Empty, string.Empty));
                    }
                    if (exe.EndsWith("d8.bat", StringComparison.OrdinalIgnoreCase))
                    {
                        string dexDir = Path.Combine(fullOut, "FullFix", "dex");
                        Directory.CreateDirectory(dexDir);
                        File.WriteAllBytes(Path.Combine(dexDir, "classes.dex"), Encoding.ASCII.GetBytes("dex\n035\0"));
                        return Task.FromResult(new ProcessExecutionResult(ProcessExecutionStatus.Success, 0, string.Empty, string.Empty));
                    }
                    if (exe.EndsWith("aapt2.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        File.WriteAllBytes(Path.Combine(fullOut, "FullFix", "FullFix-unaligned.apk"), new byte[] { 0x50, 0x4B, 0x03, 0x04 });
                        return Task.FromResult(new ProcessExecutionResult(ProcessExecutionStatus.Success, 0, string.Empty, string.Empty));
                    }
                    if (exe.EndsWith("keytool.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        string ksDir = Path.Combine(fullOut, ".keystore");
                        Directory.CreateDirectory(ksDir);
                        File.WriteAllBytes(Path.Combine(ksDir, "qa-dev-debug.p12"), new byte[] { 0x30, 0x82 });
                        return Task.FromResult(new ProcessExecutionResult(ProcessExecutionStatus.Success, 0, string.Empty, string.Empty));
                    }
                    if (exe.EndsWith("apksigner.bat", StringComparison.OrdinalIgnoreCase))
                    {
                        if (args.StartsWith("verify", StringComparison.OrdinalIgnoreCase))
                            return Task.FromResult(new ProcessExecutionResult(ProcessExecutionStatus.Success, 0, $"Signer #1 certificate SHA-256 digest: {new string('b', 64)}\n", string.Empty));
                        File.WriteAllBytes(Path.Combine(fullOut, "FullFix", "FullFix-debug-signed.apk"), new byte[] { 0x50, 0x4B, 0x03, 0x04, 0x01, 0x02 });
                        return Task.FromResult(new ProcessExecutionResult(ProcessExecutionStatus.Success, 0, string.Empty, string.Empty));
                    }
                    return RunnerOkJdk17(exe, args, t, ct);
                }

                string fullFix = CreateSyntheticFixture(Path.Combine(tempDir, "t4"), "FullFix", withAidl: true);
                using (var sdk = new AndroidSdkDiscoveryService(new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = sdk3 }, processRunnerOverride: RunnerFullPipeline))
                using (var tc = new AndroidBuildToolchainService(sdk, storageMgr, processRunnerOverride: RunnerFullPipeline, envReaderOverride: k => k == "JAVA_HOME" ? jdk3 : null))
                {
                    var rep = await tc.BuildProjectFixtureAsync(fullFix, fullOut);
                    Assert.Equal(BuildStageStatus.Succeeded, rep.CompilationStatus);
                    Assert.Equal(BuildStageStatus.Succeeded, rep.PackagingStatus);
                    Assert.Equal(BuildStageStatus.NotTested, rep.InstrumentationStatus);
                    Assert.Contains(rep.VerifiedOutputs, o => o.RelativePath.EndsWith("-debug-signed.apk"));
                }
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task BuildToolchain_ContentAddressedIncrementalCacheStaleInvalidationCancellationLowResourceAndCleanup()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l4_001_cache_{Guid.NewGuid():N}");
            try
            {
                var (sdkDir, javaHome) = CreateSyntheticToolchainDirs(tempDir, withBuildTools: false);
                string fixDir = CreateSyntheticFixture(tempDir, "IncFix");
                string outDir = Path.Combine(tempDir, "out");
                int javacInvocations = 0;

                Task<ProcessExecutionResult> Runner(string exe, string args, TimeSpan t, CancellationToken ct)
                {
                    if (exe.EndsWith("javac.exe", StringComparison.OrdinalIgnoreCase) && args.Contains("-version"))
                        return Task.FromResult(new ProcessExecutionResult(ProcessExecutionStatus.Success, 0, "javac 17.0.12\n", string.Empty));
                    if (exe.EndsWith("javac.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        Interlocked.Increment(ref javacInvocations);
                        string clsDir = Path.Combine(outDir, "IncFix", "classes");
                        Directory.CreateDirectory(clsDir);
                        File.WriteAllBytes(Path.Combine(clsDir, "Sample.class"), new byte[] { 0xCA, 0xFE, 0xBA, 0xBE, 0x00, 0x00, 0x00, 0x37 });
                        return Task.FromResult(new ProcessExecutionResult(ProcessExecutionStatus.Success, 0, string.Empty, string.Empty));
                    }
                    return Task.FromResult(new ProcessExecutionResult(ProcessExecutionStatus.Success, 0, "Android emulator version 37.3.10.0\n", string.Empty));
                }

                // 1. Adaptive Build Admission is decoupled from AVD Guest Admission:
                // 500 MB free -> Rejected; 1,200 MB free -> ApprovedSerialLowMemory (-Xmx256m); 6,000 MB free -> ApprovedParallel (-Xmx512m)
                var critHost = new HostHardwareSnapshot(
                    "Windows 11", "X64", 12,
                    8L * 1024 * 1024 * 1024, 500L * 1024 * 1024,
                    new List<HostGpuAdapter> { new("Test GPU", "31.0", 4096L * 1024 * 1024, true, GpuClass.Discrete, true, IsDxgiVerified: true) },
                    new HostDiskInfo("C:\\", 500L * 1024 * 1024 * 1024, 100L * 1024 * 1024 * 1024),
                    DateTimeOffset.UtcNow,
                    new HostMemoryInfo(true, 8L * 1024 * 1024 * 1024, 500L * 1024 * 1024, 94),
                    new HostCpuInfo("X64", 6, 12, true));
                var lowHost = critHost with
                {
                    AvailableMemoryBytes = 1200L * 1024 * 1024,
                    Memory = new HostMemoryInfo(true, 8L * 1024 * 1024 * 1024, 1200L * 1024 * 1024, 85),
                };
                var richHost = critHost with
                {
                    TotalMemoryBytes = 16L * 1024 * 1024 * 1024,
                    AvailableMemoryBytes = 6000L * 1024 * 1024,
                    Memory = new HostMemoryInfo(true, 16L * 1024 * 1024 * 1024, 6000L * 1024 * 1024, 62),
                };

                Assert.Equal(BuildAdmissionDecision.Rejected, AndroidBuildToolchainService.EvaluateBuildResourceAdmission(critHost).Decision);
                var lowPlan = AndroidBuildToolchainService.EvaluateBuildResourceAdmission(lowHost);
                Assert.Equal(BuildAdmissionDecision.ApprovedSerialLowMemory, lowPlan.Decision);
                Assert.Equal(256, lowPlan.RecommendedJvmHeapMb);
                Assert.Equal(1, lowPlan.MaxConcurrentBuilds);
                var richPlan = AndroidBuildToolchainService.EvaluateBuildResourceAdmission(richHost);
                Assert.Equal(BuildAdmissionDecision.ApprovedParallel, richPlan.Decision);
                Assert.Equal(512, richPlan.RecommendedJvmHeapMb);
                Assert.Equal(2, richPlan.MaxConcurrentBuilds);

                var whpx = new HypervisorCapabilityReport(HypervisorBackend.Whpx, true, false, true, "WHPX active", WhpxApiDllPresent: true);

                using var ctrl = new HostInfrastructureController(
                    Path.Combine(tempDir, "host.json"), tempDir,
                    hardwareProbeOverride: _ => Task.FromResult(lowHost),
                    hypervisorProbeOverride: _ => Task.FromResult(whpx));
                await ctrl.InitializeAsync();

                using var sdk = new AndroidSdkDiscoveryService(new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = sdkDir }, hostController: ctrl, processRunnerOverride: Runner);
                using var tc = new AndroidBuildToolchainService(sdk, ctrl.StorageManager, ctrl, processRunnerOverride: Runner, envReaderOverride: k => k == "JAVA_HOME" ? javaHome : null);

                // Critical RAM rejects build safely without launching compiler
                var rRejected = await tc.BuildProjectFixtureAsync(fixDir, outDir, hostSnapshotOverride: critHost);
                Assert.Equal(BuildStageStatus.Blocked, rRejected.CompilationStatus);
                Assert.Equal(BuildAdmissionDecision.Rejected, rRejected.BuildAdmission?.Decision);

                // 2. Cancellation propagates cleanly
                using (var cts = new CancellationTokenSource())
                {
                    cts.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tc.BuildProjectFixtureAsync(fixDir, outDir, ct: cts.Token));
                }

                // 3. Cold build on 1,200 MB free host (where AVD is Rejected!) succeeds in serial low-mem mode (-Xmx256m)
                var rCold = await tc.BuildProjectFixtureAsync(fixDir, outDir);
                Assert.Equal(BuildStageStatus.Succeeded, rCold.CompilationStatus);
                Assert.False(rCold.IncrementalCacheHit);
                Assert.True(rCold.LowResourceSerialModeActive);
                Assert.Equal(256, rCold.JvmMaxHeapMbApplied);
                Assert.Equal(1, javacInvocations);

                // Cache manifest must NEVER leak private keystore passwords
                string manifestJson = File.ReadAllText(Path.Combine(outDir, "IncFix", "build-cache.manifest.json"));
                Assert.DoesNotContain("ephemeral_dev", manifestJson, StringComparison.OrdinalIgnoreCase);

                // 4. Second identical build -> Content-Addressed Cache Hit (0 javac calls!)
                var rHit = await tc.BuildProjectFixtureAsync(fixDir, outDir);
                Assert.True(rHit.IncrementalCacheHit);
                Assert.Equal(BuildStageStatus.Cached, rHit.CompilationStatus);
                Assert.Equal(rCold.InputContentHash, rHit.InputContentHash);
                Assert.Equal(1, javacInvocations);

                // 5. Adding resource under res/ invalidates content-addressed cache!
                Directory.CreateDirectory(Path.Combine(fixDir, "res", "values"));
                File.WriteAllText(Path.Combine(fixDir, "res", "values", "strings.xml"), "<resources><string name=\"app\">QA</string></resources>");
                var rResAdded = await tc.BuildProjectFixtureAsync(fixDir, outDir);
                Assert.False(rResAdded.IncrementalCacheHit);
                Assert.True(rResAdded.StaleCacheDetected);
                Assert.Equal(2, javacInvocations);

                // 6. Tamper with cached .class artifact -> stale cache detected & cleanly rebuilt
                File.WriteAllBytes(Path.Combine(outDir, "IncFix", "classes", "Sample.class"), new byte[] { 0x00, 0x01 });
                var rTampered = await tc.BuildProjectFixtureAsync(fixDir, outDir);
                Assert.False(rTampered.IncrementalCacheHit);
                Assert.True(rTampered.StaleCacheDetected);
                Assert.Equal(3, javacInvocations);

                // 7. Modify source file -> content hash changes, stale cache detected & cleanly rebuilt
                File.AppendAllText(Path.Combine(fixDir, "src", "Sample.java"), "\n// updated\n");
                var rModified = await tc.BuildProjectFixtureAsync(fixDir, outDir);
                Assert.False(rModified.IncrementalCacheHit);
                Assert.True(rModified.StaleCacheDetected);
                Assert.NotEqual(rCold.InputContentHash, rModified.InputContentHash);
                Assert.Equal(4, javacInvocations);

                // 6. Temporary artifact cleanup frees disk space cleanly
                long freed = AndroidBuildToolchainService.CleanupBuildDirectory(outDir);
                Assert.True(freed > 0);
                Assert.False(Directory.Exists(outDir));
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task BuildToolchain_LiveRealHostDiscoveryAndThreeProjectFixturesBenchmark()
        {
            string? repoRoot = FindRepoRoot();
            Assert.NotNull(repoRoot);

            string tempDir = Path.Combine(Path.GetTempPath(), $"l4_001_live_{Guid.NewGuid():N}");
            string buildWorkDir = Path.Combine(tempDir, "build_work");
            try
            {
                Directory.CreateDirectory(tempDir);
                using var ctrl = new HostInfrastructureController(Path.Combine(tempDir, "host-l401.json"), tempDir);
                await ctrl.InitializeAsync();

                var inv = await ctrl.BuildToolchain.DiscoverToolchainAsync(forceRefresh: true);
                _output.WriteLine($"[L4-001B-TC] JdkHome={inv.ResolvedJdkHome} | JDK={inv.JdkJavac.State}({inv.JdkJavac.Version}) | Keytool={inv.Keytool.State} | SDK={inv.AndroidSdk.State}({inv.AndroidSdk.ExecutablePath}) | Platform={inv.AndroidPlatformJar.State}({inv.SelectedPlatformApi}) | BuildTools={inv.BuildTools.State}({inv.SelectedBuildToolsVersion ?? "MISSING"}) | ZipAlign={inv.ZipAlign?.State} | CanJava={inv.CanCompileJavaAgainstAndroidJar} | CanAidl={inv.CanCompileAidl} | CanApk={inv.CanPackageAndSignApk}");

                string[] fixtures =
                {
                    Path.Combine(repoRoot!, "tests", "AndroidBinderFixture"),
                    Path.Combine(repoRoot!, "tests", "AndroidMemoryFixture"),
                    Path.Combine(repoRoot!, "tests", "AndroidFilesystemFixture"),
                };

                foreach (string fix in fixtures)
                {
                    var coldRep = await ctrl.BuildToolchain.BuildProjectFixtureAsync(fix, buildWorkDir, forceRebuild: true);

                    long incAlloc0 = GC.GetAllocatedBytesForCurrentThread();
                    long tInc = Stopwatch.GetTimestamp();
                    var incRep = await ctrl.BuildToolchain.BuildProjectFixtureAsync(fix, buildWorkDir, forceRebuild: false);
                    double incMs = Stopwatch.GetElapsedTime(tInc).TotalMilliseconds;
                    long incAlloc = GC.GetAllocatedBytesForCurrentThread() - incAlloc0;

                    Assert.Equal(BuildStageStatus.NotTested, coldRep.InstrumentationStatus);

                    if (coldRep.BuildAdmission?.Decision == BuildAdmissionDecision.Rejected)
                    {
                        Assert.Equal(BuildStageStatus.Blocked, coldRep.CompilationStatus);
                        Assert.NotEmpty(coldRep.Errors);
                        _output.WriteLine($"[L4-001B-FIX] Fixture={coldRep.FixtureName} | BuildAdmission=Rejected ({coldRep.BuildAdmission.Reason})");
                        continue;
                    }

                    Assert.True(coldRep.PackageOwnershipVerified);

                    if (inv.CanPackageAndSignApk)
                    {
                        Assert.Equal(BuildStageStatus.Succeeded, coldRep.CompilationStatus);
                        Assert.Equal(BuildStageStatus.Succeeded, coldRep.PackagingStatus);
                        Assert.True(coldRep.DevelopmentSignatureVerified, $"Signature not verified for {coldRep.FixtureName}: {string.Join("; ", coldRep.Errors)}");
                        Assert.NotNull(coldRep.SignerCertificateSha256);
                        Assert.Contains(coldRep.VerifiedOutputs, o => o.RelativePath.EndsWith("-debug-signed.apk"));
                        Assert.Contains(coldRep.VerifiedOutputs, o => o.RelativePath.EndsWith("classes.dex"));
                        Assert.True(incRep.IncrementalCacheHit);
                        Assert.Equal(BuildStageStatus.Cached, incRep.CompilationStatus);
                        Assert.Equal(BuildStageStatus.Cached, incRep.PackagingStatus);
                        Assert.True(incRep.DevelopmentSignatureVerified);
                        Assert.True(coldRep.SubprocessPeakWorkingSetBytes is > 0, "Expected real Win32 subprocess PeakWorkingSet64 > 0");

                        // Verify real APK ZIP contains AndroidManifest.xml and classes.dex
                        string apkPath = Path.Combine(buildWorkDir, coldRep.FixtureName, $"{coldRep.FixtureName}-debug-signed.apk");
                        using var z = System.IO.Compression.ZipFile.OpenRead(apkPath);
                        Assert.NotNull(z.GetEntry("AndroidManifest.xml"));
                        Assert.NotNull(z.GetEntry("classes.dex"));
                    }

                    double subPeakMb = (coldRep.SubprocessPeakWorkingSetBytes ?? 0) / (1024.0 * 1024.0);
                    _output.WriteLine($"[L4-001B-FIX] Fixture={coldRep.FixtureName} | Pkg={coldRep.DeclaredPackageName} | BuildAdmission={coldRep.BuildAdmission?.Decision}(-Xmx{coldRep.JvmMaxHeapMbApplied}m) | ColdCompile={coldRep.CompilationStatus} | ColdPkg={coldRep.PackagingStatus} | SigVerified={coldRep.DevelopmentSignatureVerified}(cert={coldRep.SignerCertificateSha256?[..12]}) | ColdMs={coldRep.TotalDurationMs} | SubprocessPeakMB={subPeakMb:F1} | IncHit={incRep.IncrementalCacheHit} ({incMs:F3} ms, {incAlloc} B) | Instrumentation={coldRep.InstrumentationStatus} | Outputs={coldRep.VerifiedOutputs.Count} ({coldRep.OutputTotalBytes} B)");
                    foreach (var st in coldRep.Stages)
                        _output.WriteLine($"[L4-001B-STAGE]   {st.Stage}={st.Status} ({st.DurationMs} ms, peak={(st.SubprocessPeakWorkingSetBytes ?? 0) / (1024.0 * 1024.0):F1} MB): {st.Evidence}");
                }

                var proc = Process.GetCurrentProcess();
                proc.Refresh();
                double testHostPeakWsMb = proc.PeakWorkingSet64 / (1024.0 * 1024.0);

                long tClean = Stopwatch.GetTimestamp();
                long freedBytes = AndroidBuildToolchainService.CleanupBuildDirectory(buildWorkDir);
                double cleanupMs = Stopwatch.GetElapsedTime(tClean).TotalMilliseconds;

                _output.WriteLine($"[L4-001B-CLEANUP] FreedDiskBytes={freedBytes} | CleanupMs={cleanupMs:F3} | TestHostPeakWorkingSetMB={testHostPeakWsMb:F1}");
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
