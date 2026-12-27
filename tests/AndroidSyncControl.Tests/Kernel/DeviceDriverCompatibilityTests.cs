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
    public sealed class DeviceDriverCompatibilityTests
    {
        private readonly ITestOutputHelper _output;

        public DeviceDriverCompatibilityTests(ITestOutputHelper output)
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

        private static (string SdkDir, string ImgDir) CreateFixture(
            string root,
            string kernelVersion = "6.1.23-android14-4-00257-g7e359",
            string apiLevel = "34",
            bool withAdvFeatures = true,
            bool withOfficialProvenance = true,
            bool withNonStockAux = false,
            bool withRamdisk = true,
            bool arm64Kernel = false)
        {
            string sdkDir = Path.Combine(root, "sdk");
            Directory.CreateDirectory(Path.Combine(sdkDir, "emulator"));
            File.WriteAllText(Path.Combine(sdkDir, "emulator", "emulator.exe"), "stub");
            Directory.CreateDirectory(Path.Combine(sdkDir, "platform-tools"));
            File.WriteAllText(Path.Combine(sdkDir, "platform-tools", "adb.exe"), "stub");

            string abi = arm64Kernel ? "arm64-v8a" : "x86_64";
            string imgDir = Path.Combine(sdkDir, "system-images", $"android-{apiLevel}", "google_apis", abi);
            Directory.CreateDirectory(imgDir);
            File.WriteAllBytes(Path.Combine(imgDir, "system.img"), new byte[4096]);
            File.WriteAllBytes(Path.Combine(imgDir, "vendor.img"), new byte[2048]);
            if (withRamdisk)
                File.WriteAllBytes(Path.Combine(imgDir, "ramdisk.img"), new byte[1024]);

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

            File.WriteAllText(Path.Combine(imgDir, "source.properties"),
                $"Pkg.Revision=14\nPkg.Dependencies=emulator#34.2.16\nAndroidVersion.ApiLevel={apiLevel}\nSystemImage.Abi={abi}\nSystemImage.TagId=google_apis\nAddon.VendorDisplay=Google Inc.\n");

            if (withOfficialProvenance)
            {
                File.WriteAllText(Path.Combine(imgDir, "package.xml"), "<package/>");
                File.WriteAllText(Path.Combine(imgDir, "VerifiedBootParams.textproto"), "major_version: 2\n");
            }
            if (withNonStockAux)
            {
                File.WriteAllBytes(Path.Combine(imgDir, "ramdisk.img.stock"), new byte[1024]);
            }
            if (withAdvFeatures)
            {
                File.WriteAllText(Path.Combine(imgDir, "advancedFeatures.ini"),
                    "DynamicPartition = on\nEncryptUserData = on\nVirtioWifi = on\nHostComposition = on\nGLDMA = on\nVirtioSndCard = on\nVirtioInput = on\nVirtioVsockPipe = on\nVirtconsoleLogcat = on\n");
            }

            return (sdkDir, imgDir);
        }

        [Fact]
        public async Task DriverCompatibility_ValidImageAssessesAll7DomainsAndEnforcesRuntimeNotTested()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l3_002_valid_{Guid.NewGuid():N}");
            try
            {
                var (sdkDir, imgDir) = CreateFixture(tempDir);
                var policy = new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = sdkDir };
                var storageMgr = new SnapshotIntegrityManager();

                using var sdk = new AndroidSdkDiscoveryService(policy, processRunnerOverride: StubRunner, hostArchitectureOverride: Architecture.X64);
                using var kSvc = new KernelImageVerificationService(storageMgr, sdk);
                using var dSvc = new DeviceDriverCompatibilityService(kSvc, sdk);

                var rep = await dSvc.EvaluateSystemImageAsync(imgDir);

                Assert.Equal(KernelVerificationStatus.Valid, rep.OverallStaticCompatibility);
                Assert.Equal(ImageProvenanceStatus.VerifiedOfficialImage, rep.ProvenanceStatus);
                Assert.True(rep.IsApprovedCleanBaseline);
                Assert.Equal(KernelVerificationStatus.Valid, rep.KmiCompatibility.Status);
                Assert.Equal("android14-6.1", rep.KmiCompatibility.ParsedGkiRelease);
                Assert.Equal(DeviceCapabilityState.NotTested, rep.RuntimeVerificationState);
                Assert.Equal(7, rep.Capabilities.Count);
                Assert.All(rep.Capabilities, c => Assert.Equal(DeviceCapabilityState.NotTested, c.RuntimeState));
                Assert.Equal(DeviceCapabilityState.Supported, rep.Capabilities.Single(c => c.Domain == DriverCapabilityDomain.VirtualNetwork).StaticState);
                Assert.Equal(DeviceCapabilityState.Supported, rep.Capabilities.Single(c => c.Domain == DriverCapabilityDomain.Audio).StaticState);
                Assert.Equal(DeviceCapabilityState.Supported, rep.Capabilities.Single(c => c.Domain == DriverCapabilityDomain.Input).StaticState);
                Assert.Equal(DeviceCapabilityState.Supported, rep.Capabilities.Single(c => c.Domain == DriverCapabilityDomain.DeviceCommunication).StaticState);
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task DriverCompatibility_MissingMetadataKmiMismatchUnknownKmiUnsupportedArchUnverifiedModifiedAndMissingDeps()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l3_002_neg_{Guid.NewGuid():N}");
            try
            {
                var storageMgr = new SnapshotIntegrityManager();

                // 1. Missing advancedFeatures.ini -> Unknown
                var f1 = CreateFixture(Path.Combine(tempDir, "t1"), withAdvFeatures: false);
                using (var sdk = new AndroidSdkDiscoveryService(new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = f1.SdkDir }, processRunnerOverride: StubRunner))
                using (var kSvc = new KernelImageVerificationService(storageMgr, sdk))
                using (var dSvc = new DeviceDriverCompatibilityService(kSvc, sdk))
                {
                    var r = await dSvc.EvaluateSystemImageAsync(f1.ImgDir);
                    Assert.Equal(KernelVerificationStatus.Unknown, r.OverallStaticCompatibility);
                    Assert.False(r.HasAdvancedFeaturesIni);
                }

                // 2. Kernel GKI KMI mismatch (android15 kernel on API 33 Android 13 image) -> Unsupported
                var f2 = CreateFixture(Path.Combine(tempDir, "t2"), kernelVersion: "6.6.10-android15-1-g1234", apiLevel: "33");
                using (var sdk = new AndroidSdkDiscoveryService(new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = f2.SdkDir }, processRunnerOverride: StubRunner))
                using (var kSvc = new KernelImageVerificationService(storageMgr, sdk))
                using (var dSvc = new DeviceDriverCompatibilityService(kSvc, sdk))
                {
                    var r = await dSvc.EvaluateSystemImageAsync(f2.ImgDir);
                    Assert.Equal(KernelVerificationStatus.Unsupported, r.KmiCompatibility.Status);
                    Assert.Equal(KernelVerificationStatus.Unsupported, r.OverallStaticCompatibility);
                }

                // 3. Unknown KMI (non-GKI version string) -> Unknown
                var f3 = CreateFixture(Path.Combine(tempDir, "t3"), kernelVersion: "6.1.0-custom-local");
                using (var sdk = new AndroidSdkDiscoveryService(new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = f3.SdkDir }, processRunnerOverride: StubRunner))
                using (var kSvc = new KernelImageVerificationService(storageMgr, sdk))
                using (var dSvc = new DeviceDriverCompatibilityService(kSvc, sdk))
                {
                    var r = await dSvc.EvaluateSystemImageAsync(f3.ImgDir);
                    Assert.Equal(KernelVerificationStatus.Unknown, r.KmiCompatibility.Status);
                    Assert.Equal(KernelVerificationStatus.Unknown, r.OverallStaticCompatibility);
                }

                // 4. Unsupported ARM64 architecture on X64 host
                var f4 = CreateFixture(Path.Combine(tempDir, "t4"), arm64Kernel: true);
                using (var sdk = new AndroidSdkDiscoveryService(new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = f4.SdkDir }, processRunnerOverride: StubRunner, hostArchitectureOverride: Architecture.X64))
                using (var kSvc = new KernelImageVerificationService(storageMgr, sdk))
                using (var dSvc = new DeviceDriverCompatibilityService(kSvc, sdk))
                {
                    var r = await dSvc.EvaluateSystemImageAsync(f4.ImgDir);
                    Assert.Equal(KernelVerificationStatus.Unsupported, r.OverallStaticCompatibility);
                }

                // 5. Unverified provenance & Modified provenance -> excluded from clean baseline
                var f5 = CreateFixture(Path.Combine(tempDir, "t5"), withOfficialProvenance: false);
                using (var sdk = new AndroidSdkDiscoveryService(new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = f5.SdkDir }, processRunnerOverride: StubRunner))
                using (var kSvc = new KernelImageVerificationService(storageMgr, sdk))
                using (var dSvc = new DeviceDriverCompatibilityService(kSvc, sdk))
                {
                    var r = await dSvc.EvaluateSystemImageAsync(f5.ImgDir);
                    Assert.Equal(ImageProvenanceStatus.UnverifiedImage, r.ProvenanceStatus);
                    Assert.False(r.IsApprovedCleanBaseline);
                }

                var f6 = CreateFixture(Path.Combine(tempDir, "t6"), withNonStockAux: true);
                using (var sdk = new AndroidSdkDiscoveryService(new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = f6.SdkDir }, processRunnerOverride: StubRunner))
                using (var kSvc = new KernelImageVerificationService(storageMgr, sdk))
                using (var dSvc = new DeviceDriverCompatibilityService(kSvc, sdk))
                {
                    var r = await dSvc.EvaluateSystemImageAsync(f6.ImgDir);
                    Assert.Equal(ImageProvenanceStatus.ModifiedOrUnknownProvenance, r.ProvenanceStatus);
                    Assert.False(r.IsApprovedCleanBaseline);
                }

                // 6. Missing ramdisk dependency -> Invalid
                var f7 = CreateFixture(Path.Combine(tempDir, "t7"), withRamdisk: false);
                using (var sdk = new AndroidSdkDiscoveryService(new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = f7.SdkDir }, processRunnerOverride: StubRunner))
                using (var kSvc = new KernelImageVerificationService(storageMgr, sdk))
                using (var dSvc = new DeviceDriverCompatibilityService(kSvc, sdk))
                {
                    var r = await dSvc.EvaluateSystemImageAsync(f7.ImgDir);
                    Assert.Equal(KernelVerificationStatus.Invalid, r.OverallStaticCompatibility);
                }
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task DriverCompatibility_ConcurrencyCacheInvalidationCancellationLowMemoryDeferralAndDiagnostics()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l3_002_conc_{Guid.NewGuid():N}");
            try
            {
                var (sdkDir, imgDir) = CreateFixture(tempDir, withNonStockAux: true);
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

                // 1. Cancellation propagates cleanly
                using (var cts = new CancellationTokenSource())
                {
                    cts.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dSvc.EvaluateSystemImageAsync(imgDir, ct: cts.Token));
                }

                // 2. Low-memory background deferral
                var deferred = await dSvc.EvaluateSystemImageAsync(imgDir, isBackgroundOperation: true);
                Assert.True(deferred.BackgroundWorkDeferred);
                Assert.True(deferred.LowMemoryBackpressureActive);
                Assert.Equal(KernelVerificationStatus.NotTested, deferred.OverallStaticCompatibility);

                // 3. 24 concurrent inspections -> single-flight + explicit cache invalidation
                var tasks = Enumerable.Range(0, 24).Select(_ => dSvc.EvaluateSystemImageAsync(imgDir)).ToArray();
                var res = await Task.WhenAll(tasks);
                Assert.Equal(1, dSvc.InspectionsExecuted);
                Assert.All(res, r => Assert.Same(res[0], r));

                dSvc.InvalidateCache();
                var refreshed = await dSvc.EvaluateSystemImageAsync(imgDir);
                Assert.Equal(2, dSvc.InspectionsExecuted);
                Assert.NotSame(res[0], refreshed);

                // 4. Integration into RuntimeDiagnosticService surfaces L3_DRV_PROVENANCE_MODIFIED
                string avdHome = Path.Combine(tempDir, "avd");
                string avdData = Path.Combine(avdHome, "DrvAvd.avd");
                Directory.CreateDirectory(avdData);
                string rootIni = Path.Combine(avdHome, "DrvAvd.ini");
                File.WriteAllText(rootIni, $"path={avdData}\ntarget=android-34\n");
                File.WriteAllText(Path.Combine(avdData, "config.ini"), "abi.type=x86_64\nhw.ramSize=4096\nhw.cpu.ncore=4\nimage.sysdir.1=system-images/android-34/google_apis/x86_64/\n");

                var avdSvc = new AvdConfigurationService(sdk, ctrl);
                using var accel = new HardwareAccelerationVerifier(policy, new HypervisorCapabilityService(), sdk, avdSvc, processRunnerOverride: StubRunner, hypervisorProbeOverride: _ => Task.FromResult(whpx));
                using var vStor = new VirtualStorageService(ctrl.StorageManager, sdk, avdSvc, ctrl);
                using var gfx = new AdaptiveGraphicsService(policy, ctrl.Config.ResourcePolicy, ctrl, avdSvc, apiProbeOverride: () => new HostGraphicsApiSupport(true, true, true));
                using var diag = new RuntimeDiagnosticService(ctrl, sdk, avdSvc, accel, vStor, gfx, kernelVerifier: kSvc, driverCompatibility: dSvc);

                var diagRep = await diag.RunDiagnosticsAsync(rootIni, forceRefresh: true);
                Assert.Equal(ReadinessState.Degraded, diagRep.DeviceDriverCompatibilityReadiness);
                Assert.Contains(diagRep.Findings, f => f.ErrorCode == "L3_DRV_PROVENANCE_MODIFIED");
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task DeviceDriverCompatibility_LiveHostSystemImagesReadOnlyAndBenchmark()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l3_002_live_{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(tempDir);
                using var ctrl = new HostInfrastructureController(Path.Combine(tempDir, "host-l302.json"), tempDir);
                await ctrl.InitializeAsync();

                var swCold = Stopwatch.StartNew();
                var reports = await ctrl.DriverCompatibility.EvaluateAllInstalledSystemImagesAsync(forceRefresh: true);
                swCold.Stop();

                var swCached = Stopwatch.StartNew();
                for (int i = 0; i < 100; i++)
                    await ctrl.DriverCompatibility.EvaluateAllInstalledSystemImagesAsync(forceRefresh: false);
                swCached.Stop();

                _output.WriteLine($"[L3-002-LIVE] EvaluatedImages={reports.Count} | ColdMs={swCold.Elapsed.TotalMilliseconds:F2} | CachedMs={swCached.Elapsed.TotalMilliseconds / 100.0:F3}");
                foreach (var r in reports)
                {
                    Assert.Equal(DeviceCapabilityState.NotTested, r.RuntimeVerificationState);
                    _output.WriteLine($"[L3-002-LIVE] Image=android-{r.KernelReport.Provenance.DeclaredApiLevel}/{r.KernelReport.Provenance.DeclaredTagId} | Static={r.OverallStaticCompatibility} | Runtime={r.RuntimeVerificationState} | Provenance={r.ProvenanceStatus} | ApprovedBaseline={r.IsApprovedCleanBaseline} | KMI={r.KmiCompatibility.Status}({r.KmiCompatibility.ParsedGkiRelease})");
                    foreach (var cap in r.Capabilities)
                        _output.WriteLine($"[L3-002-LIVE]   Domain={cap.Domain} Static={cap.StaticState} Runtime={cap.RuntimeState} Flags=[{string.Join(",", cap.DeclaredFeatureFlags)}]");
                }
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}

