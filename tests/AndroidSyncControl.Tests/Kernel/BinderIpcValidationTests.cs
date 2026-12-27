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
using AndroidSyncControl.Infrastructure.Host.Storage;
using AndroidSyncControl.Infrastructure.Host.Virtualization;
using AndroidSyncControl.Infrastructure.Kernel;
using AndroidSyncControl.Infrastructure.Virtualization;
using Xunit;
using Xunit.Abstractions;

namespace AndroidSyncControl.Tests.Kernel
{
    /// <summary>
    /// Host-side C# static compatibility, AIDL contract, permission isolation, and diagnostic integration tests
    /// for L3.3 BinderIpcValidationService.
    /// Note: Live Android Guest Binder driver (/dev/binder) instrumentation tests live in
    /// tests/AndroidBinderFixture/ and require an unblocked live AVD Guest.
    /// </summary>
    public sealed class BinderIpcValidationTests
    {
        private readonly ITestOutputHelper _output;

        public BinderIpcValidationTests(ITestOutputHelper output)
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

        private static (string SdkDir, string ImgDir, string AidlPath) CreateFixture(
            string root,
            string kernelVersion = "5.15.119-android13-8-00001-g1234",
            string apiLevel = "33",
            bool withOfficialProvenance = true,
            bool withNonStockAux = false,
            bool withKernel = true,
            bool withSystemImg = true,
            bool arm64Kernel = false,
            string aidlPackage = "com.androidsynccontrol.qa.binder")
        {
            string sdkDir = Path.Combine(root, "sdk");
            Directory.CreateDirectory(Path.Combine(sdkDir, "emulator"));
            File.WriteAllText(Path.Combine(sdkDir, "emulator", "emulator.exe"), "stub");
            Directory.CreateDirectory(Path.Combine(sdkDir, "platform-tools"));
            File.WriteAllText(Path.Combine(sdkDir, "platform-tools", "adb.exe"), "stub");

            string abi = arm64Kernel ? "arm64-v8a" : "x86_64";
            string imgDir = Path.Combine(sdkDir, "system-images", $"android-{apiLevel}", "google_apis", abi);
            Directory.CreateDirectory(imgDir);

            if (withSystemImg)
                File.WriteAllBytes(Path.Combine(imgDir, "system.img"), new byte[4096]);
            File.WriteAllBytes(Path.Combine(imgDir, "vendor.img"), new byte[2048]);
            File.WriteAllBytes(Path.Combine(imgDir, "ramdisk.img"), new byte[1024]);

            if (withKernel)
            {
                string kPath = Path.Combine(imgDir, "kernel-ranchu");
                if (arm64Kernel)
                {
                    byte[] arm = new byte[4096];
                    arm[0x38] = (byte)'A'; arm[0x39] = (byte)'R'; arm[0x3A] = (byte)'M'; arm[0x3B] = 0x64;
                    File.WriteAllBytes(kPath, arm);
                }
                else
                {
                    WriteBzImage(kPath, kernelVersion);
                }
            }

            File.WriteAllText(Path.Combine(imgDir, "source.properties"),
                $"Pkg.Revision=14\nPkg.Dependencies=emulator#34.2.16\nAndroidVersion.ApiLevel={apiLevel}\nSystemImage.Abi={abi}\nSystemImage.TagId=google_apis\nAddon.VendorDisplay=Google Inc.\n");
            File.WriteAllText(Path.Combine(imgDir, "advancedFeatures.ini"),
                "DynamicPartition = on\nVirtioWifi = on\nHostComposition = on\nVirtioSndCard = on\nVirtioInput = on\nVirtioVsockPipe = on\n");

            if (withOfficialProvenance)
            {
                File.WriteAllText(Path.Combine(imgDir, "package.xml"), "<package/>");
                File.WriteAllText(Path.Combine(imgDir, "VerifiedBootParams.textproto"), "major_version: 2\n");
            }
            if (withNonStockAux)
            {
                File.WriteAllBytes(Path.Combine(imgDir, "ramdisk.img.stock"), new byte[1024]);
            }

            string aidlPath = Path.Combine(root, "IAuthorizedDiagnosticsService.aidl");
            File.WriteAllText(aidlPath,
                $"package {aidlPackage};\n\ninterface IAuthorizedDiagnosticsService {{\n    String ping(String correlationId);\n    byte[] echoPayload(in byte[] payload);\n    int getActiveSessionCount();\n}}\n");

            return (sdkDir, imgDir, aidlPath);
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
        public async Task BinderIpc_ValidMetadataAndAuthorizedAidlContractEnforcesRuntimeNotTested()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l3_003_valid_{Guid.NewGuid():N}");
            try
            {
                var (sdkDir, imgDir, aidlPath) = CreateFixture(tempDir);
                var policy = new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = sdkDir };
                var storageMgr = new SnapshotIntegrityManager();

                using var sdk = new AndroidSdkDiscoveryService(policy, processRunnerOverride: StubRunner, hostArchitectureOverride: Architecture.X64);
                using var kSvc = new KernelImageVerificationService(storageMgr, sdk);
                using var dSvc = new DeviceDriverCompatibilityService(kSvc, sdk);
                using var bSvc = new BinderIpcValidationService(dSvc, sdk);

                var rep = await bSvc.EvaluateSystemImageAsync(
                    imgDir,
                    aidlContractPath: aidlPath,
                    targetServiceName: "com.androidsynccontrol.qa.binder/.AuthorizedBinderService");

                Assert.Equal(KernelVerificationStatus.Valid, rep.OverallStaticStatus);
                Assert.Equal(DeviceCapabilityState.Configured, rep.KernelBinderCapability);
                Assert.Equal(DeviceCapabilityState.Configured, rep.UserspaceBinderCompatibility);
                Assert.Equal(DeviceCapabilityState.Configured, rep.AuthorizedServiceAvailability);
                Assert.Equal(DeviceCapabilityState.Supported, rep.InterfaceCompatibility);
                Assert.Equal(DeviceCapabilityState.NotTested, rep.RuntimeVerificationState);
                Assert.Equal(ImageProvenanceStatus.VerifiedOfficialImage, rep.ImageProvenance);
                Assert.True(rep.PermissionIsolationEnforced);
                Assert.NotNull(rep.AidlContract);
                Assert.True(rep.AidlContract!.IsValid);
                Assert.Equal("com.androidsynccontrol.qa.binder", rep.AidlContract.PackageName);
                Assert.Equal("IAuthorizedDiagnosticsService", rep.AidlContract.InterfaceName);
                Assert.Contains("ping", rep.AidlContract.DeclaredMethods);
                Assert.Contains("echoPayload", rep.AidlContract.DeclaredMethods);
                Assert.False(rep.RuntimeBenchmark.ExecutedOnLiveGuest);
                Assert.Null(rep.RuntimeBenchmark.RequestLatencyMs);
                Assert.Empty(rep.Errors);
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task BinderIpc_MissingMetadataUnknownCapabilityUnsupportedCompatibilityAndProvenanceGuards()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l3_003_neg_{Guid.NewGuid():N}");
            try
            {
                var storageMgr = new SnapshotIntegrityManager();

                // 1. Missing kernel artifact -> Invalid & Unavailable
                var f1 = CreateFixture(Path.Combine(tempDir, "t1"), withKernel: false);
                using (var sdk = new AndroidSdkDiscoveryService(new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = f1.SdkDir }, processRunnerOverride: StubRunner))
                using (var kSvc = new KernelImageVerificationService(storageMgr, sdk))
                using (var dSvc = new DeviceDriverCompatibilityService(kSvc, sdk))
                using (var bSvc = new BinderIpcValidationService(dSvc, sdk))
                {
                    var r = await bSvc.EvaluateSystemImageAsync(f1.ImgDir, f1.AidlPath);
                    Assert.Equal(KernelVerificationStatus.Invalid, r.OverallStaticStatus);
                    Assert.Equal(DeviceCapabilityState.Unavailable, r.KernelBinderCapability);
                    Assert.Equal(DeviceCapabilityState.NotTested, r.RuntimeVerificationState);
                }

                // 2. Missing system.img -> Invalid & Userspace Unavailable
                var f2 = CreateFixture(Path.Combine(tempDir, "t2"), withSystemImg: false);
                using (var sdk = new AndroidSdkDiscoveryService(new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = f2.SdkDir }, processRunnerOverride: StubRunner))
                using (var kSvc = new KernelImageVerificationService(storageMgr, sdk))
                using (var dSvc = new DeviceDriverCompatibilityService(kSvc, sdk))
                using (var bSvc = new BinderIpcValidationService(dSvc, sdk))
                {
                    var r = await bSvc.EvaluateSystemImageAsync(f2.ImgDir, f2.AidlPath);
                    Assert.Equal(KernelVerificationStatus.Invalid, r.OverallStaticStatus);
                    Assert.Equal(DeviceCapabilityState.Unavailable, r.UserspaceBinderCompatibility);
                }

                // 3. Omitted AIDL contract path -> InterfaceCompatibility Unknown & OverallStatic Unknown
                var f3 = CreateFixture(Path.Combine(tempDir, "t3"));
                using (var sdk = new AndroidSdkDiscoveryService(new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = f3.SdkDir }, processRunnerOverride: StubRunner))
                using (var kSvc = new KernelImageVerificationService(storageMgr, sdk))
                using (var dSvc = new DeviceDriverCompatibilityService(kSvc, sdk))
                using (var bSvc = new BinderIpcValidationService(dSvc, sdk))
                {
                    var r = await bSvc.EvaluateSystemImageAsync(f3.ImgDir, aidlContractPath: null);
                    Assert.Equal(DeviceCapabilityState.Unknown, r.InterfaceCompatibility);
                    Assert.Equal(KernelVerificationStatus.Unknown, r.OverallStaticStatus);
                }

                // 4. Non-GKI kernel version -> KernelBinderCapability Unknown (never inferred blindly)
                var f4 = CreateFixture(Path.Combine(tempDir, "t4"), kernelVersion: "5.15.0-custom-local");
                using (var sdk = new AndroidSdkDiscoveryService(new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = f4.SdkDir }, processRunnerOverride: StubRunner))
                using (var kSvc = new KernelImageVerificationService(storageMgr, sdk))
                using (var dSvc = new DeviceDriverCompatibilityService(kSvc, sdk))
                using (var bSvc = new BinderIpcValidationService(dSvc, sdk))
                {
                    var r = await bSvc.EvaluateSystemImageAsync(f4.ImgDir, f4.AidlPath);
                    Assert.Equal(DeviceCapabilityState.Unknown, r.KernelBinderCapability);
                    Assert.Equal(KernelVerificationStatus.Unknown, r.OverallStaticStatus);
                }

                // 5. Unsupported ARM64 kernel on X64 host -> Unsupported
                var f5 = CreateFixture(Path.Combine(tempDir, "t5"), arm64Kernel: true);
                using (var sdk = new AndroidSdkDiscoveryService(new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = f5.SdkDir }, processRunnerOverride: StubRunner, hostArchitectureOverride: Architecture.X64))
                using (var kSvc = new KernelImageVerificationService(storageMgr, sdk))
                using (var dSvc = new DeviceDriverCompatibilityService(kSvc, sdk))
                using (var bSvc = new BinderIpcValidationService(dSvc, sdk))
                {
                    var r = await bSvc.EvaluateSystemImageAsync(f5.ImgDir, f5.AidlPath);
                    Assert.Equal(KernelVerificationStatus.Unsupported, r.OverallStaticStatus);
                    Assert.Equal(DeviceCapabilityState.Unavailable, r.KernelBinderCapability);
                }

                // 6. Unverified & Modified image provenance
                var f6 = CreateFixture(Path.Combine(tempDir, "t6"), withOfficialProvenance: false);
                using (var sdk = new AndroidSdkDiscoveryService(new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = f6.SdkDir }, processRunnerOverride: StubRunner))
                using (var kSvc = new KernelImageVerificationService(storageMgr, sdk))
                using (var dSvc = new DeviceDriverCompatibilityService(kSvc, sdk))
                using (var bSvc = new BinderIpcValidationService(dSvc, sdk))
                {
                    var r = await bSvc.EvaluateSystemImageAsync(f6.ImgDir, f6.AidlPath);
                    Assert.Equal(ImageProvenanceStatus.UnverifiedImage, r.ImageProvenance);
                }

                var f7 = CreateFixture(Path.Combine(tempDir, "t7"), withNonStockAux: true);
                using (var sdk = new AndroidSdkDiscoveryService(new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = f7.SdkDir }, processRunnerOverride: StubRunner))
                using (var kSvc = new KernelImageVerificationService(storageMgr, sdk))
                using (var dSvc = new DeviceDriverCompatibilityService(kSvc, sdk))
                using (var bSvc = new BinderIpcValidationService(dSvc, sdk))
                {
                    var r = await bSvc.EvaluateSystemImageAsync(f7.ImgDir, f7.AidlPath);
                    Assert.Equal(ImageProvenanceStatus.ModifiedOrUnknownProvenance, r.ImageProvenance);
                    Assert.Contains(r.Warnings, w => w.Contains("ModifiedOrUnknown", StringComparison.OrdinalIgnoreCase));
                }
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task BinderIpc_PermissionIsolationPayloadBoundsAndNamespaceEnforcement()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l3_003_perm_{Guid.NewGuid():N}");
            try
            {
                // 1. Direct permission isolation checks
                Assert.True(BinderIpcValidationService.IsAuthorizedTargetService("com.androidsynccontrol.qa.binder/.AuthorizedBinderService", out _));
                Assert.False(BinderIpcValidationService.IsAuthorizedTargetService("com.thirdparty.app/.Service", out _));
                Assert.False(BinderIpcValidationService.IsAuthorizedTargetService("android.os.IServiceManager", out _));
                Assert.False(BinderIpcValidationService.IsAuthorizedTargetService("com.androidsynccontrol.qa_evil/.Service", out _));
                Assert.False(BinderIpcValidationService.IsAuthorizedTargetService("   ", out _));

                // 2. Unauthorized target service rejected end-to-end
                var (sdkDir, imgDir, aidlPath) = CreateFixture(tempDir);
                var storageMgr = new SnapshotIntegrityManager();
                using var sdk = new AndroidSdkDiscoveryService(new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = sdkDir }, processRunnerOverride: StubRunner);
                using var kSvc = new KernelImageVerificationService(storageMgr, sdk);
                using var dSvc = new DeviceDriverCompatibilityService(kSvc, sdk);
                using var bSvc = new BinderIpcValidationService(dSvc, sdk);

                var denied = await bSvc.EvaluateSystemImageAsync(imgDir, aidlPath, targetServiceName: "com.thirdparty.app/.Service");
                Assert.False(denied.PermissionIsolationEnforced);
                Assert.Equal(DeviceCapabilityState.Unavailable, denied.AuthorizedServiceAvailability);
                Assert.Equal(KernelVerificationStatus.Invalid, denied.OverallStaticStatus);
                Assert.Contains(denied.Errors, e => e.Contains("Permission denied", StringComparison.OrdinalIgnoreCase));

                // 3. Payload size cap violation (> 64 KB) rejected
                var oversized = BinderIpcValidationService.ValidateAidlContractFile(aidlPath, configuredMaxPayloadBytes: 256 * 1024);
                Assert.False(oversized.IsValid);
                Assert.False(oversized.HasBoundedPayloadPolicy);

                // 4. Unauthorized AIDL namespace (including spoofed prefix) rejected
                var badNs = CreateFixture(Path.Combine(tempDir, "badns"), aidlPackage: "com.androidsynccontrol.qa_evil.binder");
                var badAidlRes = BinderIpcValidationService.ValidateAidlContractFile(badNs.AidlPath);
                Assert.False(badAidlRes.IsValid);
                Assert.False(badAidlRes.EnforcesAuthorizedNamespace);

                // 5. Missing AIDL file rejected cleanly
                var missingRes = BinderIpcValidationService.ValidateAidlContractFile(Path.Combine(tempDir, "missing.aidl"));
                Assert.False(missingRes.IsValid);
                Assert.Equal(DeviceCapabilityState.Unavailable, missingRes.InterfaceState);
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task BinderIpc_ConcurrencyCacheInvalidationCancellationLowMemoryDeferralAndDiagnostics()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l3_003_conc_{Guid.NewGuid():N}");
            try
            {
                var (sdkDir, imgDir, aidlPath) = CreateFixture(tempDir, withNonStockAux: false);
                var policy = new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = sdkDir };

                var lowRamHost = new HostHardwareSnapshot(
                    "Windows 11", "X64", 12,
                    8L * 1024 * 1024 * 1024, 500L * 1024 * 1024,
                    new List<HostGpuAdapter> { new("Test GPU", "31.0", 4096L * 1024 * 1024, true, GpuClass.Discrete, true, IsDxgiVerified: true) },
                    new HostDiskInfo("C:\\", 500L * 1024 * 1024 * 1024, 100L * 1024 * 1024 * 1024),
                    DateTimeOffset.UtcNow,
                    new HostMemoryInfo(true, 8L * 1024 * 1024 * 1024, 500L * 1024 * 1024, 94),
                    new HostCpuInfo("X64", 6, 12, true));
                var whpx = new HypervisorCapabilityReport(HypervisorBackend.Whpx, true, false, true, "WHPX active", WhpxApiDllPresent: true);

                using var ctrl = new HostInfrastructureController(
                    Path.Combine(tempDir, "host.json"), tempDir,
                    hardwareProbeOverride: _ => Task.FromResult(lowRamHost),
                    hypervisorProbeOverride: _ => Task.FromResult(whpx));
                await ctrl.InitializeAsync();

                using var sdk = new AndroidSdkDiscoveryService(policy, hostController: ctrl, processRunnerOverride: StubRunner);
                using var kSvc = new KernelImageVerificationService(ctrl.StorageManager, sdk, ctrl);
                using var dSvc = new DeviceDriverCompatibilityService(kSvc, sdk, hostController: ctrl);
                using var bSvc = new BinderIpcValidationService(dSvc, sdk, hostController: ctrl);

                // 1. Cancellation propagates cleanly
                using (var cts = new CancellationTokenSource())
                {
                    cts.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => bSvc.EvaluateSystemImageAsync(imgDir, aidlPath, ct: cts.Token));
                }

                // 2. Low-memory background deferral
                var deferred = await bSvc.EvaluateSystemImageAsync(imgDir, aidlPath, isBackgroundOperation: true);
                Assert.True(deferred.BackgroundWorkDeferred);
                Assert.True(deferred.LowMemoryBackpressureActive);
                Assert.Equal(KernelVerificationStatus.NotTested, deferred.OverallStaticStatus);

                // 3. 24 concurrent evaluations -> single-flight + explicit cache invalidation
                var tasks = Enumerable.Range(0, 24).Select(_ => bSvc.EvaluateSystemImageAsync(imgDir, aidlPath)).ToArray();
                var results = await Task.WhenAll(tasks);
                Assert.Equal(1, bSvc.EvaluationsExecuted);
                Assert.Equal(23, bSvc.CacheHits);
                Assert.All(results, r => Assert.Same(results[0], r));

                bSvc.InvalidateCache();
                var refreshed = await bSvc.EvaluateSystemImageAsync(imgDir, aidlPath);
                Assert.Equal(2, bSvc.EvaluationsExecuted);
                Assert.NotSame(results[0], refreshed);

                // 4. RuntimeDiagnosticService integration: clean stock image still reports BinderCompatibilityReadiness = NotTested (never falsely Ready!)
                string avdHome = Path.Combine(tempDir, "avd");
                string avdData = Path.Combine(avdHome, "BinderAvd.avd");
                Directory.CreateDirectory(avdData);
                string rootIni = Path.Combine(avdHome, "BinderAvd.ini");
                File.WriteAllText(rootIni, $"path={avdData}\ntarget=android-33\n");
                File.WriteAllText(Path.Combine(avdData, "config.ini"), "abi.type=x86_64\nhw.ramSize=4096\nhw.cpu.ncore=4\nimage.sysdir.1=system-images/android-33/google_apis/x86_64/\n");

                var avdSvc = new AvdConfigurationService(sdk, ctrl);
                using var accel = new HardwareAccelerationVerifier(policy, new HypervisorCapabilityService(), sdk, avdSvc, processRunnerOverride: StubRunner, hypervisorProbeOverride: _ => Task.FromResult(whpx));
                using var vStor = new VirtualStorageService(ctrl.StorageManager, sdk, avdSvc, ctrl);
                using var gfx = new AdaptiveGraphicsService(policy, ctrl.Config.ResourcePolicy, ctrl, avdSvc, apiProbeOverride: () => new HostGraphicsApiSupport(true, true, true));
                using var diag = new RuntimeDiagnosticService(ctrl, sdk, avdSvc, accel, vStor, gfx, kernelVerifier: kSvc, driverCompatibility: dSvc, binderValidator: bSvc);

                var diagRep = await diag.RunDiagnosticsAsync(rootIni, forceRefresh: true);
                Assert.Equal(ReadinessState.NotTested, diagRep.BinderCompatibilityReadiness);
                Assert.Contains(diagRep.Findings, f => f.ErrorCode == "L3_BINDER_INTERFACE_UNKNOWN");
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task BinderIpc_LiveHostSystemImagesAndProjectAidlFixtureReadOnlyBenchmark()
        {
            string? repoRoot = FindRepoRoot();
            Assert.NotNull(repoRoot);

            string fixtureRoot = Path.Combine(repoRoot!, "tests", "AndroidBinderFixture");
            string aidlPath = Path.Combine(fixtureRoot, "aidl", "com", "androidsynccontrol", "qa", "binder", "IAuthorizedDiagnosticsService.aidl");
            Assert.True(File.Exists(aidlPath), $"Project-owned AIDL fixture missing at {aidlPath}");
            Assert.True(File.Exists(Path.Combine(fixtureRoot, "AndroidManifest.xml")));
            Assert.True(File.Exists(Path.Combine(fixtureRoot, "src", "com", "androidsynccontrol", "qa", "binder", "AuthorizedBinderService.java")));
            Assert.True(File.Exists(Path.Combine(fixtureRoot, "src", "com", "androidsynccontrol", "qa", "binder", "AuthorizedBinderContractTest.java")));

            var aidlRes = BinderIpcValidationService.ValidateAidlContractFile(aidlPath);
            Assert.True(aidlRes.IsValid);
            Assert.True(aidlRes.EnforcesAuthorizedNamespace);
            Assert.True(aidlRes.HasBoundedPayloadPolicy);
            Assert.Equal(4, aidlRes.DeclaredMethods.Count);
            Assert.Equal(new[] { "ping", "echoBoundedPayload", "getServiceGeneration", "releaseSession" }, aidlRes.DeclaredMethods);
            _output.WriteLine($"[L3-003-AIDL] {aidlRes.Evidence} | Methods=[{string.Join(", ", aidlRes.DeclaredMethods)}]");

            string tempDir = Path.Combine(Path.GetTempPath(), $"l3_003_live_{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(tempDir);
                using var ctrl = new HostInfrastructureController(Path.Combine(tempDir, "host-l303.json"), tempDir);
                await ctrl.InitializeAsync();

                var swCold = Stopwatch.StartNew();
                var reports = await ctrl.BinderValidator.EvaluateAllInstalledSystemImagesAsync(aidlContractPath: aidlPath, forceRefresh: true);
                swCold.Stop();

                var swCached = Stopwatch.StartNew();
                for (int i = 0; i < 100; i++)
                    await ctrl.BinderValidator.EvaluateAllInstalledSystemImagesAsync(aidlContractPath: aidlPath, forceRefresh: false);
                swCached.Stop();

                _output.WriteLine($"[L3-003-LIVE] EvaluatedImages={reports.Count} | ColdMs={swCold.Elapsed.TotalMilliseconds:F2} | CachedMs={swCached.Elapsed.TotalMilliseconds / 100.0:F3}");
                foreach (var r in reports)
                {
                    Assert.Equal(DeviceCapabilityState.NotTested, r.RuntimeVerificationState);
                    Assert.False(r.RuntimeBenchmark.ExecutedOnLiveGuest);
                    _output.WriteLine(
                        $"[L3-003-LIVE] Path={r.SystemImagePath} | Static={r.OverallStaticStatus} | KernelBinder={r.KernelBinderCapability} | Userspace={r.UserspaceBinderCompatibility} | AuthSvc={r.AuthorizedServiceAvailability} | Iface={r.InterfaceCompatibility} | Runtime={r.RuntimeVerificationState} | Provenance={r.ImageProvenance}");
                }
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
