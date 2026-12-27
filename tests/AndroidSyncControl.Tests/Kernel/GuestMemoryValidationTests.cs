using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Host.Discovery;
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
    /// Host-side C# unit, contract, and performance tests for L3.4 GuestMemoryValidationService.
    /// Live Android Guest heap &amp; /proc/meminfo runtime tests reside in tests/AndroidMemoryFixture/
    /// and remain BLOCKED / NOT TESTED while Host RAM Admission prevents live AVD startup.
    /// </summary>
    public sealed class GuestMemoryValidationTests
    {
        private readonly ITestOutputHelper _output;

        public GuestMemoryValidationTests(ITestOutputHelper output)
        {
            _output = output;
        }

        private static void WriteBzImage(string path, string version)
        {
            byte[] buf = new byte[4096];
            buf[0x1FE] = 0x55; buf[0x1FF] = 0xAA;
            buf[0x202] = (byte)'H'; buf[0x203] = (byte)'d'; buf[0x204] = (byte)'r'; buf[0x205] = (byte)'S';
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0x206, 2), 0x020F);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0x20E, 2), 0x0100);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0x236, 2), 0x0001);
            byte[] vb = Encoding.ASCII.GetBytes(version + "\0");
            Array.Copy(vb, 0, buf, 0x300, Math.Min(vb.Length, 256));
            File.WriteAllBytes(path, buf);
        }

        private static Task<ProcessExecutionResult> StubRunner(string exe, string args, TimeSpan t, CancellationToken ct)
        {
            if (args.Contains("-version"))
                return Task.FromResult(new ProcessExecutionResult(ProcessExecutionStatus.Success, 0, "Android emulator version 37.3.10.0\n", string.Empty));
            if (args.Contains("-accel-check"))
                return Task.FromResult(new ProcessExecutionResult(ProcessExecutionStatus.Success, 0, "accel:\n0\nWHPX usable\n", string.Empty));
            return Task.FromResult(new ProcessExecutionResult(ProcessExecutionStatus.Success, 0, "Android Debug Bridge version 1.0.41\n", string.Empty));
        }

        private static HostHardwareSnapshot BuildHostSnapshot(long totalGb, long availMb, long committedMb)
        {
            long totalBytes = totalGb * 1024L * 1024L * 1024L;
            long availBytes = availMb * 1024L * 1024L;
            long commitLimitBytes = totalBytes + 4L * 1024 * 1024 * 1024;
            long committedBytes = committedMb * 1024L * 1024L;
            uint load = (uint)Math.Clamp(Math.Round((1.0 - (double)availBytes / totalBytes) * 100.0), 0, 100);
            return new HostHardwareSnapshot(
                "Windows 11", "X64", 12,
                totalBytes, availBytes,
                new List<HostGpuAdapter> { new("Test GPU", "31.0", 4096L * 1024 * 1024, true, GpuClass.Discrete, true, IsDxgiVerified: true) },
                new HostDiskInfo("C:\\", 500L * 1024 * 1024 * 1024, 100L * 1024 * 1024 * 1024),
                DateTimeOffset.UtcNow,
                new HostMemoryInfo(true, totalBytes, availBytes, load, null, commitLimitBytes, committedBytes),
                new HostCpuInfo("X64", 6, 12, true));
        }

        private static (string SdkDir, string ImgDir, string RootIniPath) CreateAvdAndImageFixture(
            string root,
            int ramSizeMb = 2048,
            string kernelVersion = "5.15.119-android13-8-00001-g1234",
            string apiLevel = "33")
        {
            string sdkDir = Path.Combine(root, "sdk");
            Directory.CreateDirectory(Path.Combine(sdkDir, "emulator"));
            File.WriteAllText(Path.Combine(sdkDir, "emulator", "emulator.exe"), "stub");
            Directory.CreateDirectory(Path.Combine(sdkDir, "platform-tools"));
            File.WriteAllText(Path.Combine(sdkDir, "platform-tools", "adb.exe"), "stub");

            string imgDir = Path.Combine(sdkDir, "system-images", $"android-{apiLevel}", "google_apis", "x86_64");
            Directory.CreateDirectory(imgDir);
            File.WriteAllBytes(Path.Combine(imgDir, "system.img"), new byte[4096]);
            File.WriteAllBytes(Path.Combine(imgDir, "vendor.img"), new byte[2048]);
            File.WriteAllBytes(Path.Combine(imgDir, "ramdisk.img"), new byte[1024]);
            WriteBzImage(Path.Combine(imgDir, "kernel-ranchu"), kernelVersion);
            File.WriteAllText(Path.Combine(imgDir, "source.properties"),
                $"Pkg.Revision=14\nPkg.Dependencies=emulator#34.2.16\nAndroidVersion.ApiLevel={apiLevel}\nSystemImage.Abi=x86_64\nSystemImage.TagId=google_apis\nAddon.VendorDisplay=Google Inc.\n");
            File.WriteAllText(Path.Combine(imgDir, "package.xml"), "<package/>");
            File.WriteAllText(Path.Combine(imgDir, "VerifiedBootParams.textproto"), "major_version: 2\n");

            string avdHome = Path.Combine(root, "avd");
            string avdData = Path.Combine(avdHome, "MemAvd.avd");
            Directory.CreateDirectory(avdData);
            string rootIni = Path.Combine(avdHome, "MemAvd.ini");
            File.WriteAllText(rootIni, $"path={avdData}\ntarget=android-{apiLevel}\n");
            File.WriteAllText(Path.Combine(avdData, "config.ini"),
                $"abi.type=x86_64\nhw.ramSize={ramSizeMb}\nhw.cpu.ncore=2\nimage.sysdir.1=system-images/android-{apiLevel}/google_apis/x86_64/\n");

            return (sdkDir, imgDir, rootIni);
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
        public async Task GuestMemory_ValidConfigEnforcesHostGuestSeparationAndUnavailableLiveTelemetry()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l3_004_valid_{Guid.NewGuid():N}");
            try
            {
                var (sdkDir, imgDir, rootIni) = CreateAvdAndImageFixture(tempDir, ramSizeMb: 2048);
                var healthyHost = BuildHostSnapshot(totalGb: 16, availMb: 10240, committedMb: 7168);
                var whpx = new HypervisorCapabilityReport(HypervisorBackend.Whpx, true, false, true, "WHPX active", WhpxApiDllPresent: true);

                using var ctrl = new HostInfrastructureController(
                    Path.Combine(tempDir, "host.json"), tempDir,
                    hardwareProbeOverride: _ => Task.FromResult(healthyHost),
                    hypervisorProbeOverride: _ => Task.FromResult(whpx));
                await ctrl.InitializeAsync();

                var policy = new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = sdkDir };
                using var sdk = new AndroidSdkDiscoveryService(policy, hostController: ctrl, processRunnerOverride: StubRunner, hostArchitectureOverride: Architecture.X64);
                var avd = new AvdConfigurationService(sdk, ctrl);
                using var kSvc = new KernelImageVerificationService(ctrl.StorageManager, sdk, ctrl);
                using var gmSvc = new GuestMemoryValidationService(ctrl, avd, kSvc);

                var rep = await gmSvc.EvaluateAsync(targetAvdRootIniPath: rootIni, forceRefresh: true);

                Assert.Equal(KernelVerificationStatus.Valid, rep.OverallStaticStatus);
                Assert.Equal(DeviceCapabilityState.NotTested, rep.RuntimeVerificationState);
                Assert.Equal(DeviceCapabilityState.Configured, rep.KernelMemoryCapability.KernelMemoryManagementState);
                Assert.Equal(DeviceCapabilityState.NotTested, rep.KernelMemoryCapability.PageCacheAccountingState);
                Assert.Equal(DeviceCapabilityState.NotTested, rep.KernelMemoryCapability.LmkdRuntimeState);

                // Strict 9-bucket Host/Guest separation & unit/scope validation
                var acc = rep.Accounting;
                Assert.False(acc.LiveGuestTelemetryAvailable);
                Assert.True(GuestMemoryValidationService.ValidateMetricUnitAndScopeConsistency(acc.HostTotalPhysicalRam, MemoryMetricUnit.Bytes, TelemetryScope.Host, out _));
                Assert.True(GuestMemoryValidationService.ValidateMetricUnitAndScopeConsistency(acc.HostAvailablePhysicalRam, MemoryMetricUnit.Bytes, TelemetryScope.Host, out _));
                Assert.True(GuestMemoryValidationService.ValidateMetricUnitAndScopeConsistency(acc.HostCommittedMemory, MemoryMetricUnit.Bytes, TelemetryScope.Host, out _));
                Assert.True(GuestMemoryValidationService.ValidateMetricUnitAndScopeConsistency(acc.VirtualizationOverhead, MemoryMetricUnit.Bytes, TelemetryScope.VirtualizationEngine, out _));
                Assert.True(GuestMemoryValidationService.ValidateMetricUnitAndScopeConsistency(acc.ConfiguredGuestRam, MemoryMetricUnit.Bytes, TelemetryScope.VirtualizationEngine, out _));

                Assert.Equal(MetricAvailability.Available, acc.HostCommittedMemory.Availability);
                Assert.Equal(7168L * 1024 * 1024, acc.HostCommittedMemory.Value);
                Assert.Equal(2048L * 1024 * 1024, acc.ConfiguredGuestRam.Value);

                // Live Android Guest & App metrics MUST remain null / Unavailable (never fabricated from Host!)
                Assert.Equal(MetricAvailability.Unavailable, acc.ActualGuestAvailableMemory.Availability);
                Assert.Null(acc.ActualGuestAvailableMemory.Value);
                Assert.Equal(MetricAvailability.Unavailable, acc.GuestCachedMemory.Availability);
                Assert.Null(acc.GuestCachedMemory.Value);
                Assert.Equal(MetricAvailability.Unavailable, acc.ApplicationManagedHeap.Availability);
                Assert.Null(acc.ApplicationManagedHeap.Value);
                Assert.Equal(MetricAvailability.Unavailable, acc.ApplicationNativeHeap.Availability);
                Assert.Null(acc.ApplicationNativeHeap.Value);

                // Pressure separation: Host Normal, Guest & App strictly Unknown
                Assert.Equal(MemoryPressureLevel.Normal, rep.Pressure.HostMemoryPressure);
                Assert.Equal(AdmissionDecision.Approved, rep.Pressure.HostAdmissionDecision);
                Assert.Equal(MemoryPressureLevel.Unknown, rep.Pressure.GuestMemoryPressure);
                Assert.Equal(MemoryPressureLevel.Unknown, rep.Pressure.ApplicationMemoryPressure);
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task GuestMemory_InvalidConfigHostRejectionCriticalPressureUnitMismatchAndOomClassification()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l3_004_neg_{Guid.NewGuid():N}");
            try
            {
                var whpx = new HypervisorCapabilityReport(HypervisorBackend.Whpx, true, false, true, "WHPX active", WhpxApiDllPresent: true);

                // 1. Invalid guest memory configuration (512 MB < policy MinGuestRamMb 2048 MB)
                var fLowCfg = CreateAvdAndImageFixture(Path.Combine(tempDir, "badcfg"), ramSizeMb: 512);
                var healthyHost = BuildHostSnapshot(totalGb: 16, availMb: 10240, committedMb: 6000);
                using (var ctrl = new HostInfrastructureController(
                    Path.Combine(tempDir, "host1.json"), tempDir,
                    hardwareProbeOverride: _ => Task.FromResult(healthyHost),
                    hypervisorProbeOverride: _ => Task.FromResult(whpx)))
                {
                    await ctrl.InitializeAsync();
                    var policy = new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = fLowCfg.SdkDir };
                    using var sdk = new AndroidSdkDiscoveryService(policy, hostController: ctrl, processRunnerOverride: StubRunner);
                    var avd = new AvdConfigurationService(sdk, ctrl);
                    using var kSvc = new KernelImageVerificationService(ctrl.StorageManager, sdk, ctrl);
                    using var gmSvc = new GuestMemoryValidationService(ctrl, avd, kSvc);

                    var r = await gmSvc.EvaluateAsync(targetAvdRootIniPath: fLowCfg.RootIniPath, forceRefresh: true);
                    Assert.Equal(KernelVerificationStatus.Invalid, r.OverallStaticStatus);
                    Assert.Equal(GuestMemoryErrorCategory.InvalidGuestMemoryConfiguration, r.PrimaryErrorCategory);
                }

                // 2. Host admission rejection + Critical memory pressure (8 GB total, 500 MB avail = 94% used)
                var fValidCfg = CreateAvdAndImageFixture(Path.Combine(tempDir, "lowhost"), ramSizeMb: 2048);
                var criticalHost = BuildHostSnapshot(totalGb: 8, availMb: 500, committedMb: 9200);
                using (var ctrl = new HostInfrastructureController(
                    Path.Combine(tempDir, "host2.json"), tempDir,
                    hardwareProbeOverride: _ => Task.FromResult(criticalHost),
                    hypervisorProbeOverride: _ => Task.FromResult(whpx)))
                {
                    await ctrl.InitializeAsync();
                    var policy = new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = fValidCfg.SdkDir };
                    using var sdk = new AndroidSdkDiscoveryService(policy, hostController: ctrl, processRunnerOverride: StubRunner);
                    var avd = new AvdConfigurationService(sdk, ctrl);
                    using var kSvc = new KernelImageVerificationService(ctrl.StorageManager, sdk, ctrl);
                    using var gmSvc = new GuestMemoryValidationService(ctrl, avd, kSvc);

                    var r = await gmSvc.EvaluateAsync(targetAvdRootIniPath: fValidCfg.RootIniPath, forceRefresh: true);
                    Assert.Equal(KernelVerificationStatus.Invalid, r.OverallStaticStatus);
                    Assert.Equal(GuestMemoryErrorCategory.HostInsufficientMemory, r.PrimaryErrorCategory);
                    Assert.Equal(AdmissionDecision.Rejected, r.Pressure.HostAdmissionDecision);
                    Assert.Equal(MemoryPressureLevel.Critical, r.Pressure.HostMemoryPressure);
                    Assert.Equal(MemoryPressureLevel.Unknown, r.Pressure.GuestMemoryPressure); // Never copies Host Critical to Guest!
                    Assert.True(r.LowMemoryBackpressureActive);
                }

                // 3. Unit mismatch, cross-scope misuse, and fabricated value rejection
                var badUnit = new ScopedMemoryMetric("HostAvail", 50, MemoryMetricUnit.Percent, TelemetryScope.Host, MetricAvailability.Available, "Test", DateTimeOffset.UtcNow);
                Assert.False(GuestMemoryValidationService.ValidateMetricUnitAndScopeConsistency(badUnit, MemoryMetricUnit.Bytes, TelemetryScope.Host, out string? unitErr));
                Assert.Contains("unit", unitErr!, StringComparison.OrdinalIgnoreCase);
                Assert.False(badUnit.TryGetBytes(out _));

                var crossScope = new ScopedMemoryMetric("ConfiguredGuestRam", 2048L * 1024 * 1024, MemoryMetricUnit.Bytes, TelemetryScope.VirtualizationEngine, MetricAvailability.Available, "AVD", DateTimeOffset.UtcNow);
                Assert.False(GuestMemoryValidationService.ValidateMetricUnitAndScopeConsistency(crossScope, MemoryMetricUnit.Bytes, TelemetryScope.AndroidGuest, out string? scopeErr));
                Assert.Contains("separation", scopeErr!, StringComparison.OrdinalIgnoreCase);

                var fabricated = new ScopedMemoryMetric("GuestAvail", 1024, MemoryMetricUnit.Bytes, TelemetryScope.AndroidGuest, MetricAvailability.Unavailable, "Fake", DateTimeOffset.UtcNow);
                Assert.False(GuestMemoryValidationService.ValidateMetricUnitAndScopeConsistency(fabricated, MemoryMetricUnit.Bytes, TelemetryScope.AndroidGuest, out string? fabErr));
                Assert.Contains("fabricated", fabErr!, StringComparison.OrdinalIgnoreCase);

                // 4. OOM vs Non-OOM Process Termination Classification
                var plainCrash = GuestMemoryValidationService.ClassifyProcessTermination(exitCode: 137, kernelOrLogcatEvidence: "SIGKILL from external stop", lowMemorySignalObserved: false);
                Assert.False(plainCrash.IsConfirmedOom);
                Assert.Equal(GuestMemoryErrorCategory.UnexpectedProcessTermination, plainCrash.Category);

                var javaOom = GuestMemoryValidationService.ClassifyProcessTermination(exitCode: 1, kernelOrLogcatEvidence: "java.lang.OutOfMemoryError: Failed to allocate 16777232 byte allocation");
                Assert.True(javaOom.IsConfirmedOom);
                Assert.Equal(GuestMemoryErrorCategory.ApplicationAllocationFailure, javaOom.Category);

                var lmkdKill = GuestMemoryValidationService.ClassifyProcessTermination(exitCode: 137, kernelOrLogcatEvidence: "lmkd: Killed process 4211 (com.androidsynccontrol.qa.memory) oom_score_adj 900");
                Assert.True(lmkdKill.IsConfirmedOom);
                Assert.Equal(GuestMemoryErrorCategory.ConfirmedOutOfMemory, lmkdKill.Category);

                var corroboratedKill = GuestMemoryValidationService.ClassifyProcessTermination(exitCode: 137, kernelOrLogcatEvidence: null, lowMemorySignalObserved: true);
                Assert.True(corroboratedKill.IsConfirmedOom);
                Assert.Equal(GuestMemoryErrorCategory.ConfirmedOutOfMemory, corroboratedKill.Category);
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task GuestMemory_BoundedFixtureConcurrencyCancellationDeferralDisposalAndDiagnostics()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l3_004_conc_{Guid.NewGuid():N}");
            try
            {
                // 1. Validate real project-owned AndroidMemoryFixture bounded caps & trim handlers
                string? repoRoot = FindRepoRoot();
                Assert.NotNull(repoRoot);
                string fixtureJava = Path.Combine(repoRoot!, "tests", "AndroidMemoryFixture", "src", "com", "androidsynccontrol", "qa", "memory", "BoundedMemoryProbeActivity.java");
                Assert.True(File.Exists(fixtureJava));
                Assert.True(File.Exists(Path.Combine(repoRoot!, "tests", "AndroidMemoryFixture", "AndroidManifest.xml")));
                Assert.True(File.Exists(Path.Combine(repoRoot!, "tests", "AndroidMemoryFixture", "src", "com", "androidsynccontrol", "qa", "memory", "BoundedMemoryContractTest.java")));

                var fixRes = GuestMemoryValidationService.ValidateMemoryFixtureSource(fixtureJava);
                Assert.True(fixRes.IsValid, fixRes.Evidence);
                Assert.True(fixRes.EnforcesBoundedCaps);
                Assert.True(fixRes.ImplementsTrimMemoryCallback);
                Assert.True(fixRes.ImplementsLifecycleCleanup);
                Assert.Equal(16L * 1024 * 1024, fixRes.DeclaredManagedCapBytes);
                Assert.Equal(16L * 1024 * 1024, fixRes.DeclaredNativeCapBytes);

                // Reject unsafe unbounded fixture (> 32 MB cap)
                Directory.CreateDirectory(tempDir);
                string unsafeFixture = Path.Combine(tempDir, "UnsafeFixture.java");
                File.WriteAllText(unsafeFixture, "package com.androidsynccontrol.qa.memory;\nclass X { int MAX_MANAGED_ALLOCATION_BYTES = 128 * 1024 * 1024; int MAX_NATIVE_ALLOCATION_BYTES = 128 * 1024 * 1024; }");
                var unsafeRes = GuestMemoryValidationService.ValidateMemoryFixtureSource(unsafeFixture);
                Assert.False(unsafeRes.IsValid);
                Assert.False(unsafeRes.EnforcesBoundedCaps);

                // 2. Concurrency, cancellation, low-memory deferral, diagnostics & disposal
                var (sdkDir, imgDir, rootIni) = CreateAvdAndImageFixture(tempDir, ramSizeMb: 2048);
                var lowHost = BuildHostSnapshot(totalGb: 8, availMb: 500, committedMb: 9000);
                var whpx = new HypervisorCapabilityReport(HypervisorBackend.Whpx, true, false, true, "WHPX active", WhpxApiDllPresent: true);

                using var ctrl = new HostInfrastructureController(
                    Path.Combine(tempDir, "host.json"), tempDir,
                    hardwareProbeOverride: _ => Task.FromResult(lowHost),
                    hypervisorProbeOverride: _ => Task.FromResult(whpx));
                await ctrl.InitializeAsync();

                var policy = new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = sdkDir };
                using var sdk = new AndroidSdkDiscoveryService(policy, hostController: ctrl, processRunnerOverride: StubRunner);
                var avd = new AvdConfigurationService(sdk, ctrl);
                using var kSvc = new KernelImageVerificationService(ctrl.StorageManager, sdk, ctrl);
                var gmSvc = new GuestMemoryValidationService(ctrl, avd, kSvc);

                // Cancellation
                using (var cts = new CancellationTokenSource())
                {
                    cts.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => gmSvc.EvaluateAsync(rootIni, ct: cts.Token));
                }

                // Low-memory background deferral
                var deferred = await gmSvc.EvaluateAsync(rootIni, isBackgroundOperation: true);
                Assert.True(deferred.BackgroundWorkDeferred);
                Assert.True(deferred.LowMemoryBackpressureActive);
                Assert.Equal(KernelVerificationStatus.NotTested, deferred.OverallStaticStatus);

                // 24 concurrent evaluations -> single-flight + cache invalidation
                var tasks = Enumerable.Range(0, 24).Select(_ => gmSvc.EvaluateAsync(rootIni, memoryFixtureJavaPath: fixtureJava)).ToArray();
                var results = await Task.WhenAll(tasks);
                Assert.Equal(1, gmSvc.EvaluationsExecuted);
                Assert.Equal(23, gmSvc.CacheHits);
                Assert.All(results, r => Assert.Same(results[0], r));

                gmSvc.InvalidateCache();
                var refreshed = await gmSvc.EvaluateAsync(rootIni, memoryFixtureJavaPath: fixtureJava);
                Assert.Equal(2, gmSvc.EvaluationsExecuted);
                Assert.NotSame(results[0], refreshed);

                // RuntimeDiagnosticService consistency
                using var accel = new HardwareAccelerationVerifier(policy, new HypervisorCapabilityService(), sdk, avd, processRunnerOverride: StubRunner, hypervisorProbeOverride: _ => Task.FromResult(whpx));
                using var vStor = new VirtualStorageService(ctrl.StorageManager, sdk, avd, ctrl);
                using var gfx = new AdaptiveGraphicsService(policy, ctrl.Config.ResourcePolicy, ctrl, avd, apiProbeOverride: () => new HostGraphicsApiSupport(true, true, true));
                using var diag = new RuntimeDiagnosticService(ctrl, sdk, avd, accel, vStor, gfx, kernelVerifier: kSvc, guestMemoryValidator: gmSvc);

                var diagRep = await diag.RunDiagnosticsAsync(rootIni, forceRefresh: true);
                Assert.Equal(ReadinessState.Blocked, diagRep.GuestMemoryReadiness);
                Assert.Contains(diagRep.Findings, f => f.ErrorCode == "L3_MEM_HOST_INSUFFICIENT");

                // Disposal safety
                gmSvc.Dispose();
                await Assert.ThrowsAsync<ObjectDisposedException>(() => gmSvc.EvaluateAsync(rootIni));
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task GuestMemory_LiveHostAccountingAndPerformanceBenchmark()
        {
            string? repoRoot = FindRepoRoot();
            Assert.NotNull(repoRoot);
            string fixtureJava = Path.Combine(repoRoot!, "tests", "AndroidMemoryFixture", "src", "com", "androidsynccontrol", "qa", "memory", "BoundedMemoryProbeActivity.java");

            string tempDir = Path.Combine(Path.GetTempPath(), $"l3_004_live_{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(tempDir);
                var ctrl = new HostInfrastructureController(Path.Combine(tempDir, "host-l304.json"), tempDir);
                await ctrl.InitializeAsync();

                // 1. Cold guest memory validation (real Windows Host memory, read-only)
                long tCold0 = Stopwatch.GetTimestamp();
                var rep = await ctrl.GuestMemoryValidator.EvaluateAsync(memoryFixtureJavaPath: fixtureJava, forceRefresh: true);
                double coldMs = Stopwatch.GetElapsedTime(tCold0).TotalMilliseconds;

                // 2. 100-run cache hit benchmark
                long tCache0 = Stopwatch.GetTimestamp();
                for (int i = 0; i < 100; i++)
                    await ctrl.GuestMemoryValidator.EvaluateAsync(memoryFixtureJavaPath: fixtureJava, forceRefresh: false);
                double cachedMs = Stopwatch.GetElapsedTime(tCache0).TotalMilliseconds / 100.0;

                // 3. Fresh resource admission evaluation benchmark (10 iterations)
                long tFresh0 = Stopwatch.GetTimestamp();
                for (int i = 0; i < 10; i++)
                    await ctrl.GuestMemoryValidator.EvaluateAsync(memoryFixtureJavaPath: fixtureJava, requireFreshHostMemory: true);
                double freshMs = Stopwatch.GetElapsedTime(tFresh0).TotalMilliseconds / 10.0;

                // 4. Monitoring collection cycle latency & allocation measurement (warmed up)
                _ = await ctrl.CollectDynamicTelemetrySampleAsync();
                long allocBefore = GC.GetAllocatedBytesForCurrentThread();
                long tMon0 = Stopwatch.GetTimestamp();
                var sample = await ctrl.CollectDynamicTelemetrySampleAsync();
                double monMs = Stopwatch.GetElapsedTime(tMon0).TotalMilliseconds;
                long monAllocBytes = GC.GetAllocatedBytesForCurrentThread() - allocBefore;

                // Assert real Host metrics present & live Guest metrics strictly Unavailable/NotTested
                Assert.Equal(MetricAvailability.Available, rep.Accounting.HostTotalPhysicalRam.Availability);
                Assert.Equal(MetricAvailability.Available, rep.Accounting.HostAvailablePhysicalRam.Availability);
                Assert.Equal(MetricAvailability.Available, rep.Accounting.HostCommittedMemory.Availability);
                Assert.NotNull(sample.HostCommittedMb);
                Assert.Equal(MetricAvailability.Unavailable, rep.Accounting.ActualGuestAvailableMemory.Availability);
                Assert.Null(rep.Accounting.ActualGuestAvailableMemory.Value);
                Assert.Equal(DeviceCapabilityState.NotTested, rep.RuntimeVerificationState);
                Assert.True(rep.FixtureValidation?.IsValid);

                // 5. Cleanup / Disposal latency
                long tDisp0 = Stopwatch.GetTimestamp();
                ctrl.Dispose();
                double disposeMs = Stopwatch.GetElapsedTime(tDisp0).TotalMilliseconds;

                long totalMb = (rep.Accounting.HostTotalPhysicalRam.Value ?? 0) / (1024L * 1024L);
                long availMb = (rep.Accounting.HostAvailablePhysicalRam.Value ?? 0) / (1024L * 1024L);
                long commitMb = (rep.Accounting.HostCommittedMemory.Value ?? 0) / (1024L * 1024L);

                _output.WriteLine($"[L3-004-HOST] TotalPhys={totalMb} MB | AvailPhys={availMb} MB | Committed={commitMb} MB ({rep.Accounting.HostCommittedMemory.Note}) | Pressure={rep.Pressure.HostMemoryPressure} | Admission={rep.Pressure.HostAdmissionDecision}");
                _output.WriteLine($"[L3-004-GUEST] LiveTelemetryAvailable={rep.Accounting.LiveGuestTelemetryAvailable} | GuestAvail={rep.Accounting.ActualGuestAvailableMemory.Availability} | GuestCached={rep.Accounting.GuestCachedMemory.Availability} | AppManaged={rep.Accounting.ApplicationManagedHeap.Availability} | AppNative={rep.Accounting.ApplicationNativeHeap.Availability} | Runtime={rep.RuntimeVerificationState}");
                _output.WriteLine($"[L3-004-FIXTURE] {rep.FixtureValidation?.Evidence}");
                _output.WriteLine($"[L3-004-BENCH] ColdDiagMs={coldMs:F3} | CacheHitMs={cachedMs:F4} | FreshEvalMs={freshMs:F3} | MonitorCycleMs={monMs:F3} | MonitorAllocB={monAllocBytes} | DisposeMs={disposeMs:F3}");
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}

