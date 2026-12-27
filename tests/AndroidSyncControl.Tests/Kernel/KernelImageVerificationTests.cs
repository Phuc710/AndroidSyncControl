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
    public sealed class KernelImageVerificationTests
    {
        private readonly ITestOutputHelper _output;

        public KernelImageVerificationTests(ITestOutputHelper output)
        {
            _output = output;
        }

        private static void WriteSyntheticX86BzImage(string path, string versionString, bool is64Bit = true)
        {
            byte[] buf = new byte[4096];
            buf[0x1FE] = 0x55;
            buf[0x1FF] = 0xAA;
            buf[0x202] = (byte)'H';
            buf[0x203] = (byte)'d';
            buf[0x204] = (byte)'r';
            buf[0x205] = (byte)'S';
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0x206, 2), 0x020F); // protocol 2.15
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0x20E, 2), 0x0100); // version at 0x200 + 0x100 = 0x300
            if (is64Bit)
                BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0x236, 2), 0x0001); // XLF_KERNEL_64

            byte[] verBytes = Encoding.ASCII.GetBytes(versionString + "\0");
            Array.Copy(verBytes, 0, buf, 0x300, Math.Min(verBytes.Length, 256));
            File.WriteAllBytes(path, buf);
        }

        private static void WriteSyntheticArm64Image(string path)
        {
            byte[] buf = new byte[4096];
            buf[0x38] = (byte)'A';
            buf[0x39] = (byte)'R';
            buf[0x3A] = (byte)'M';
            buf[0x3B] = 0x64;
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

        private static (string SdkDir, string SysImgDir) CreateFixtureSdkWithImage(
            string root,
            bool withKernel = true,
            bool arm64Kernel = false,
            bool withSourceProps = true,
            string requiredEmuVer = "34.2.16",
            string abi = "x86_64")
        {
            string sdkDir = Path.Combine(root, "sdk");
            Directory.CreateDirectory(Path.Combine(sdkDir, "emulator"));
            File.WriteAllText(Path.Combine(sdkDir, "emulator", "emulator.exe"), "stub");
            Directory.CreateDirectory(Path.Combine(sdkDir, "platform-tools"));
            File.WriteAllText(Path.Combine(sdkDir, "platform-tools", "adb.exe"), "stub");

            string imgDir = Path.Combine(sdkDir, "system-images", "android-34", "google_apis", abi);
            Directory.CreateDirectory(imgDir);
            File.WriteAllBytes(Path.Combine(imgDir, "system.img"), new byte[4096]);
            File.WriteAllBytes(Path.Combine(imgDir, "ramdisk.img"), new byte[1024]);

            if (withKernel)
            {
                string kPath = Path.Combine(imgDir, "kernel-ranchu");
                if (arm64Kernel) WriteSyntheticArm64Image(kPath);
                else WriteSyntheticX86BzImage(kPath, "6.1.75-android14-11-g12345 (build@aosp)");
            }

            if (withSourceProps)
            {
                File.WriteAllText(Path.Combine(imgDir, "source.properties"),
                    $"Pkg.Revision=14\nPkg.Dependencies=emulator#{requiredEmuVer}\nAndroidVersion.ApiLevel=34\nSystemImage.Abi={abi}\nSystemImage.TagId=google_apis\nAddon.VendorDisplay=Google Inc.\n");
            }

            return (sdkDir, imgDir);
        }

        [Fact]
        public async Task Kernel_ValidMetadataFullIntegrityAndRuntimeAlwaysNotTested()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l3_001_valid_{Guid.NewGuid():N}");
            try
            {
                var (sdkDir, imgDir) = CreateFixtureSdkWithImage(tempDir);
                var policy = new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = sdkDir };
                var storageMgr = new SnapshotIntegrityManager();

                using var sdk = new AndroidSdkDiscoveryService(policy, processRunnerOverride: StubRunner, hostArchitectureOverride: Architecture.X64);
                using var svc = new KernelImageVerificationService(storageMgr, sdk);

                // Metadata-only verification (never hashes kernel in hot path)
                var metaRep = await svc.VerifySystemImageKernelAsync(imgDir, KernelVerificationMode.MetadataOnly);
                Assert.Equal(KernelVerificationStatus.Valid, metaRep.OverallStaticStatus);
                Assert.Equal(KernelVerificationStatus.Valid, metaRep.ArtifactAvailabilityStatus);
                Assert.Equal(KernelVerificationStatus.Valid, metaRep.ArchitectureCompatibilityStatus);
                Assert.Equal(KernelVerificationStatus.Valid, metaRep.SystemImageCompatibilityStatus);
                Assert.Equal(KernelVerificationStatus.Valid, metaRep.EmulatorCompatibilityStatus);
                Assert.Equal(KernelVerificationStatus.Valid, metaRep.IntegrityVerificationStatus);
                Assert.Equal(KernelVerificationStatus.NotTested, metaRep.RuntimeVerificationStatus);
                Assert.Equal(KernelBinaryFormat.LinuxX86BzImage, metaRep.HeaderMetadata.Format);
                Assert.Equal("x86_64", metaRep.HeaderMetadata.DetectedBinaryArchitecture);
                Assert.Equal("2.15", metaRep.HeaderMetadata.BootProtocolVersion);
                Assert.Contains("6.1.75-android14-11", metaRep.HeaderMetadata.ExtractedKernelVersion!);
                Assert.Null(metaRep.KernelSha256);

                // Full integrity verification computes SHA-256 and detects mismatch
                var fullRep = await svc.VerifySystemImageKernelAsync(imgDir, KernelVerificationMode.FullIntegrity);
                Assert.Equal(KernelVerificationStatus.Valid, fullRep.IntegrityVerificationStatus);
                Assert.False(string.IsNullOrWhiteSpace(fullRep.KernelSha256));

                var mismatchRep = await svc.VerifySystemImageKernelAsync(imgDir, KernelVerificationMode.FullIntegrity, expectedSha256: "0000badhash");
                Assert.Equal(KernelVerificationStatus.Invalid, mismatchRep.IntegrityVerificationStatus);
                Assert.Equal(KernelVerificationStatus.Invalid, mismatchRep.OverallStaticStatus);
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task Kernel_MissingCorruptedInvalidPathUnsupportedArchOldEmulatorAndUnknownProvenance()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l3_001_neg_{Guid.NewGuid():N}");
            try
            {
                var storageMgr = new SnapshotIntegrityManager();

                // 1. Missing kernel artifact & invalid path
                var f1 = CreateFixtureSdkWithImage(Path.Combine(tempDir, "t1"), withKernel: false);
                using (var sdk = new AndroidSdkDiscoveryService(new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = f1.SdkDir }, processRunnerOverride: StubRunner))
                using (var svc = new KernelImageVerificationService(storageMgr, sdk))
                {
                    await Assert.ThrowsAsync<ArgumentException>(() => svc.VerifySystemImageKernelAsync("bad|path\0"));
                    var nonExistent = await svc.VerifySystemImageKernelAsync(Path.Combine(tempDir, "does_not_exist"));
                    Assert.Equal(KernelVerificationStatus.Invalid, nonExistent.OverallStaticStatus);

                    var missing = await svc.VerifySystemImageKernelAsync(f1.SysImgDir);
                    Assert.Equal(KernelVerificationStatus.Invalid, missing.ArtifactAvailabilityStatus);
                    Assert.Equal(KernelVerificationStatus.Invalid, missing.OverallStaticStatus);
                }

                // 2. Corrupted kernel (unrecognized bytes + 0-byte)
                var f2 = CreateFixtureSdkWithImage(Path.Combine(tempDir, "t2"), withKernel: true);
                File.WriteAllText(Path.Combine(f2.SysImgDir, "kernel-ranchu"), "CORRUPTED_RANDOM_BYTES");
                using (var sdk = new AndroidSdkDiscoveryService(new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = f2.SdkDir }, processRunnerOverride: StubRunner))
                using (var svc = new KernelImageVerificationService(storageMgr, sdk))
                {
                    var badHeader = await svc.VerifySystemImageKernelAsync(f2.SysImgDir);
                    Assert.Equal(KernelVerificationStatus.Invalid, badHeader.IntegrityVerificationStatus);

                    File.WriteAllBytes(Path.Combine(f2.SysImgDir, "kernel-ranchu"), Array.Empty<byte>());
                    var emptyKernel = await svc.VerifySystemImageKernelAsync(f2.SysImgDir, forceRefresh: true);
                    Assert.Equal(KernelVerificationStatus.Invalid, emptyKernel.ArtifactAvailabilityStatus);
                }

                // 3. Unsupported ARM64 kernel on X64 host
                var f3 = CreateFixtureSdkWithImage(Path.Combine(tempDir, "t3"), withKernel: true, arm64Kernel: true, abi: "arm64-v8a");
                using (var sdk = new AndroidSdkDiscoveryService(new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = f3.SdkDir }, processRunnerOverride: StubRunner, hostArchitectureOverride: Architecture.X64))
                using (var svc = new KernelImageVerificationService(storageMgr, sdk))
                {
                    var unsup = await svc.VerifySystemImageKernelAsync(f3.SysImgDir);
                    Assert.Equal(KernelBinaryFormat.LinuxArm64Image, unsup.HeaderMetadata.Format);
                    Assert.Equal(KernelVerificationStatus.Unsupported, unsup.ArchitectureCompatibilityStatus);
                    Assert.Equal(KernelVerificationStatus.Unsupported, unsup.OverallStaticStatus);
                }

                // 4. Emulator version older than required by source.properties
                var f4 = CreateFixtureSdkWithImage(Path.Combine(tempDir, "t4"), withKernel: true, requiredEmuVer: "99.0.0");
                using (var sdk = new AndroidSdkDiscoveryService(new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = f4.SdkDir }, processRunnerOverride: StubRunner))
                using (var svc = new KernelImageVerificationService(storageMgr, sdk))
                {
                    var oldEmu = await svc.VerifySystemImageKernelAsync(f4.SysImgDir);
                    Assert.Equal(KernelVerificationStatus.Unsupported, oldEmu.EmulatorCompatibilityStatus);
                }

                // 5. Unknown provenance (missing source.properties)
                var f5 = CreateFixtureSdkWithImage(Path.Combine(tempDir, "t5"), withKernel: true, withSourceProps: false);
                using (var sdk = new AndroidSdkDiscoveryService(new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = f5.SdkDir }, processRunnerOverride: StubRunner))
                using (var svc = new KernelImageVerificationService(storageMgr, sdk))
                {
                    var unk = await svc.VerifySystemImageKernelAsync(f5.SysImgDir);
                    Assert.Equal(KernelVerificationStatus.Unknown, unk.SystemImageCompatibilityStatus);
                    Assert.Equal(KernelVerificationStatus.Unknown, unk.OverallStaticStatus);
                }
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task Kernel_ConcurrencyCacheInvalidationCancellationLowMemoryDeferralAndDiagnosticIntegration()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l3_001_conc_{Guid.NewGuid():N}");
            try
            {
                var (sdkDir, imgDir) = CreateFixtureSdkWithImage(tempDir);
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
                using var svc = new KernelImageVerificationService(ctrl.StorageManager, sdk, ctrl);

                // 1. Cancellation propagates cleanly
                using (var cts = new CancellationTokenSource())
                {
                    cts.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => svc.VerifySystemImageKernelAsync(imgDir, ct: cts.Token));
                }

                // 2. Low-memory background deferral
                var deferred = await svc.VerifySystemImageKernelAsync(imgDir, KernelVerificationMode.FullIntegrity, isBackgroundOperation: true);
                Assert.True(deferred.BackgroundWorkDeferred);
                Assert.True(deferred.LowMemoryBackpressureActive);
                Assert.Equal(KernelVerificationStatus.NotTested, deferred.OverallStaticStatus);

                // 3. 24 concurrent inspections -> single-flight (1 execution) + explicit cache invalidation
                var tasks = Enumerable.Range(0, 24).Select(_ => svc.VerifySystemImageKernelAsync(imgDir, KernelVerificationMode.MetadataOnly)).ToArray();
                var results = await Task.WhenAll(tasks);
                Assert.Equal(1, svc.VerificationsExecuted);
                Assert.All(results, r => Assert.Same(results[0], r));

                svc.InvalidateCache();
                var refreshed = await svc.VerifySystemImageKernelAsync(imgDir, KernelVerificationMode.MetadataOnly);
                Assert.Equal(2, svc.VerificationsExecuted);
                Assert.NotSame(results[0], refreshed);

                // 4. Integration with RuntimeDiagnosticService surfaces missing kernel cleanly
                File.Delete(Path.Combine(imgDir, "kernel-ranchu"));
                string avdHome = Path.Combine(tempDir, "avd");
                string avdData = Path.Combine(avdHome, "KAvd.avd");
                Directory.CreateDirectory(avdData);
                string rootIni = Path.Combine(avdHome, "KAvd.ini");
                File.WriteAllText(rootIni, $"path={avdData}\ntarget=android-34\n");
                File.WriteAllText(Path.Combine(avdData, "config.ini"), "abi.type=x86_64\nhw.ramSize=4096\nhw.cpu.ncore=4\nimage.sysdir.1=system-images/android-34/google_apis/x86_64/\n");

                var avdSvc = new AvdConfigurationService(sdk, ctrl);
                using var accel = new HardwareAccelerationVerifier(policy, new HypervisorCapabilityService(), sdk, avdSvc, processRunnerOverride: StubRunner, hypervisorProbeOverride: _ => Task.FromResult(whpx));
                using var vStor = new VirtualStorageService(ctrl.StorageManager, sdk, avdSvc, ctrl);
                using var gfx = new AdaptiveGraphicsService(policy, ctrl.Config.ResourcePolicy, ctrl, avdSvc, apiProbeOverride: () => new HostGraphicsApiSupport(true, true, true));
                using var diag = new RuntimeDiagnosticService(ctrl, sdk, avdSvc, accel, vStor, gfx, kernelVerifier: svc);

                var diagRep = await diag.RunDiagnosticsAsync(rootIni, forceRefresh: true);
                Assert.Equal(ReadinessState.Blocked, diagRep.KernelCompatibilityReadiness);
                Assert.Contains(diagRep.Findings, f => f.ErrorCode == "L3_KERNEL_MISSING");
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task KernelVerification_LiveHostSystemImagesReadOnlyAndBenchmark()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l3_001_live_{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(tempDir);
                using var ctrl = new HostInfrastructureController(Path.Combine(tempDir, "host-l301.json"), tempDir);
                await ctrl.InitializeAsync();

                var swCold = Stopwatch.StartNew();
                var reports = await ctrl.KernelVerifier.VerifyAllInstalledSystemImagesAsync(KernelVerificationMode.MetadataOnly, forceRefresh: true);
                swCold.Stop();

                // Cached benchmark (100 runs)
                var swCached = Stopwatch.StartNew();
                for (int i = 0; i < 100; i++)
                    await ctrl.KernelVerifier.VerifyAllInstalledSystemImagesAsync(KernelVerificationMode.MetadataOnly, forceRefresh: false);
                swCached.Stop();

                _output.WriteLine($"[L3-001-LIVE] InspectedSystemImages={reports.Count} | ColdMs={swCold.Elapsed.TotalMilliseconds:F2} | CachedMs={swCached.Elapsed.TotalMilliseconds / 100.0:F3}");
                foreach (var r in reports)
                {
                    Assert.Equal(KernelVerificationStatus.NotTested, r.RuntimeVerificationStatus);
                    _output.WriteLine($"[L3-001-LIVE] Image=android-{r.Provenance.DeclaredApiLevel}/{r.Provenance.DeclaredTagId}/{r.Provenance.DeclaredAbi} | Static={r.OverallStaticStatus} | Runtime={r.RuntimeVerificationStatus}");
                    _output.WriteLine($"[L3-001-LIVE]   Kernel={r.KernelArtifactName} Format={r.HeaderMetadata.Format} Arch={r.HeaderMetadata.DetectedBinaryArchitecture} Proto={r.HeaderMetadata.BootProtocolVersion} Size={r.KernelLogicalSizeBytes / (1024 * 1024)}MB (Phys={r.KernelPhysicalSizeBytes / (1024 * 1024)}MB)");
                    _output.WriteLine($"[L3-001-LIVE]   ExtractedVersion='{r.HeaderMetadata.ExtractedKernelVersion}' | Vendor='{r.Provenance.VendorDisplay}' Rev={r.Provenance.PackageRevision} ReqEmu={r.Provenance.RequiredEmulatorVersion} EmuCompat={r.EmulatorCompatibilityStatus}");
                    _output.WriteLine($"[L3-001-LIVE]   Provenance: SourceProps={r.Provenance.HasSourceProperties} PkgXml={r.Provenance.HasPackageXml} VerifiedBoot={r.Provenance.HasVerifiedBootParams} NonStockAux=[{string.Join(", ", r.Provenance.NonStockAuxiliaryFiles)}]");
                    foreach (var w in r.Warnings) _output.WriteLine($"[L3-001-LIVE]   Warn: {w}");
                    foreach (var e in r.Errors) _output.WriteLine($"[L3-001-LIVE]   Err: {e}");
                }
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}

