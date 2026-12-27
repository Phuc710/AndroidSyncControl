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
using AndroidSyncControl.Infrastructure.Host.Storage;
using AndroidSyncControl.Infrastructure.Host.Virtualization;
using AndroidSyncControl.Infrastructure.Kernel;
using AndroidSyncControl.Infrastructure.Virtualization;
using Xunit;
using Xunit.Abstractions;

namespace AndroidSyncControl.Tests.Kernel
{
    /// <summary>
    /// Host-side C# unit, contract, ownership, and read-only real image tests for L3.5 GuestFilesystemCompatibilityService.
    /// Live Android Guest mount/statvfs/app-I/O tests reside in tests/AndroidFilesystemFixture/
    /// and remain BLOCKED / NOT TESTED while Host Admission rejects live AVD startup.
    /// </summary>
    public sealed class GuestFilesystemCompatibilityTests
    {
        private readonly ITestOutputHelper _output;

        public GuestFilesystemCompatibilityTests(ITestOutputHelper output)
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

        private static void WriteExt4Header(string path)
        {
            byte[] buf = new byte[4096];
            buf[1080] = 0x53; buf[1081] = 0xEF; // EXT magic 0xEF53
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(1120, 4), 0x0040u); // EXT4_FEATURE_INCOMPAT_EXTENTS
            File.WriteAllBytes(path, buf);
        }

        private static void WriteErofsHeader(string path)
        {
            byte[] buf = new byte[4096];
            buf[1024] = 0xE2; buf[1025] = 0xE1; buf[1026] = 0xF5; buf[1027] = 0xE0; // EROFS 0xE0F5E1E2 LE
            File.WriteAllBytes(path, buf);
        }

        private static void WriteF2fsHeader(string path)
        {
            byte[] buf = new byte[4096];
            buf[1024] = 0x10; buf[1025] = 0x20; buf[1026] = 0xF5; buf[1027] = 0xF2; // F2FS 0xF2F52010 LE
            File.WriteAllBytes(path, buf);
        }

        private static void WriteGptHeader(string path)
        {
            byte[] buf = new byte[4096];
            buf[0x1FE] = 0x55; buf[0x1FF] = 0xAA;
            Encoding.ASCII.GetBytes("EFI PART").CopyTo(buf, 512);
            File.WriteAllBytes(path, buf);
        }

        private static void WriteGzipHeader(string path)
        {
            byte[] buf = new byte[1024];
            buf[0] = 0x1F; buf[1] = 0x8B; buf[2] = 0x08;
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

        private static (string SdkDir, string ImgDir) CreateSystemImageFixture(
            string root,
            bool withSystemImg = true,
            bool withOfficialProvenance = true,
            bool withNonStockAux = false,
            string systemImgKind = "ext4")
        {
            string sdkDir = Path.Combine(root, "sdk");
            Directory.CreateDirectory(Path.Combine(sdkDir, "emulator"));
            File.WriteAllText(Path.Combine(sdkDir, "emulator", "emulator.exe"), "stub");
            Directory.CreateDirectory(Path.Combine(sdkDir, "platform-tools"));
            File.WriteAllText(Path.Combine(sdkDir, "platform-tools", "adb.exe"), "stub");

            string imgDir = Path.Combine(sdkDir, "system-images", "android-33", "google_apis", "x86_64");
            Directory.CreateDirectory(imgDir);

            if (withSystemImg)
            {
                string sysPath = Path.Combine(imgDir, "system.img");
                switch (systemImgKind)
                {
                    case "ext4": WriteExt4Header(sysPath); break;
                    case "erofs": WriteErofsHeader(sysPath); break;
                    case "gpt": WriteGptHeader(sysPath); break;
                    case "empty": File.WriteAllBytes(sysPath, Array.Empty<byte>()); break;
                    case "ntfs":
                        byte[] ntfs = new byte[4096];
                        Encoding.ASCII.GetBytes("NTFS    ").CopyTo(ntfs, 3);
                        File.WriteAllBytes(sysPath, ntfs);
                        break;
                }
            }

            WriteErofsHeader(Path.Combine(imgDir, "vendor.img"));
            WriteGzipHeader(Path.Combine(imgDir, "ramdisk.img"));
            WriteBzImage(Path.Combine(imgDir, "kernel-ranchu"), "5.15.119-android13-8-00001-g1234");
            File.WriteAllText(Path.Combine(imgDir, "source.properties"),
                "Pkg.Revision=14\nPkg.Dependencies=emulator#34.2.16\nAndroidVersion.ApiLevel=33\nSystemImage.Abi=x86_64\nSystemImage.TagId=google_apis\nAddon.VendorDisplay=Google Inc.\n");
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

            return (sdkDir, imgDir);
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
        public async Task Filesystem_SupportedFormatsBinaryHeaderDetectionAndStorageAccountingSeparation()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l3_005_valid_{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(tempDir);

                // Direct header magic detection (independent of file extension!)
                string ext4File = Path.Combine(tempDir, "a.dat"); WriteExt4Header(ext4File);
                string erofsFile = Path.Combine(tempDir, "b.dat"); WriteErofsHeader(erofsFile);
                string f2fsFile = Path.Combine(tempDir, "c.dat"); WriteF2fsHeader(f2fsFile);
                string gptFile = Path.Combine(tempDir, "d.dat"); WriteGptHeader(gptFile);
                string gzipFile = Path.Combine(tempDir, "e.dat"); WriteGzipHeader(gzipFile);
                string vmdkFile = Path.Combine(tempDir, "f.img"); File.WriteAllBytes(vmdkFile, Encoding.ASCII.GetBytes("KDMV\0\0\0\0\0\0\0\0"));

                Assert.Equal(GuestFilesystemFormat.Ext4, GuestFilesystemCompatibilityService.DetectFilesystemFormatFromHeader(ext4File).Format);
                Assert.Equal(GuestFilesystemFormat.Erofs, GuestFilesystemCompatibilityService.DetectFilesystemFormatFromHeader(erofsFile).Format);
                Assert.Equal(GuestFilesystemFormat.F2fs, GuestFilesystemCompatibilityService.DetectFilesystemFormatFromHeader(f2fsFile).Format);
                Assert.Equal(GuestFilesystemFormat.GptAndroidDynamicDisk, GuestFilesystemCompatibilityService.DetectFilesystemFormatFromHeader(gptFile).Format);
                Assert.Equal(GuestFilesystemFormat.RamdiskArchive, GuestFilesystemCompatibilityService.DetectFilesystemFormatFromHeader(gzipFile).Format);
                Assert.Equal(GuestFilesystemFormat.Unsupported, GuestFilesystemCompatibilityService.DetectFilesystemFormatFromHeader(vmdkFile).Format);

                // Full system image evaluation (MetadataOnly & FullIntegrity)
                var (sdkDir, imgDir) = CreateSystemImageFixture(Path.Combine(tempDir, "case1"));
                var storageMgr = new SnapshotIntegrityManager();
                var policy = new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = sdkDir };
                using var sdk = new AndroidSdkDiscoveryService(policy, processRunnerOverride: StubRunner, hostArchitectureOverride: Architecture.X64);
                using var kSvc = new KernelImageVerificationService(storageMgr, sdk);
                using var dSvc = new DeviceDriverCompatibilityService(kSvc, sdk);
                using var fsSvc = new GuestFilesystemCompatibilityService(storageMgr, dSvc, sdk);

                var metaRep = await fsSvc.EvaluateSystemImageAsync(imgDir, VirtualStorageVerificationMode.MetadataOnly);
                Assert.Equal(KernelVerificationStatus.Valid, metaRep.OverallStaticStatus);
                Assert.Equal(ImageProvenanceStatus.VerifiedOfficialImage, metaRep.ImageProvenance);
                Assert.True(metaRep.IsApprovedCleanBaseline);
                Assert.Equal(DeviceCapabilityState.NotTested, metaRep.RuntimeVerificationState);
                Assert.All(metaRep.Partitions, p => Assert.Equal(DeviceCapabilityState.NotTested, p.RuntimeMountState));
                Assert.Equal(GuestFilesystemFormat.Ext4, metaRep.Partitions.Single(p => p.Role == PartitionRole.System).DetectedFormat);
                Assert.Equal(GuestFilesystemFormat.Erofs, metaRep.Partitions.Single(p => p.Role == PartitionRole.Vendor).DetectedFormat);
                Assert.Equal(GuestFilesystemFormat.RamdiskArchive, metaRep.Partitions.Single(p => p.Role == PartitionRole.Ramdisk).DetectedFormat);
                Assert.Equal(PartitionIntegrityStatus.ValidMetadata, metaRep.Partitions.Single(p => p.Role == PartitionRole.System).IntegrityStatus);

                // Storage Accounting: Host physical & virtual logical Available; Guest capacity/free/app strictly Unavailable!
                Assert.False(metaRep.StorageAccounting.LiveGuestStorageMetricsAvailable);
                Assert.Equal(MetricAvailability.Available, metaRep.StorageAccounting.HostPhysicalDiskUsage.Availability);
                Assert.Equal(MetricAvailability.Available, metaRep.StorageAccounting.VirtualDiskLogicalCapacity.Availability);
                Assert.Equal(MetricAvailability.Unavailable, metaRep.StorageAccounting.GuestFilesystemCapacity.Availability);
                Assert.Null(metaRep.StorageAccounting.GuestFilesystemCapacity.Value);
                Assert.Equal(MetricAvailability.Unavailable, metaRep.StorageAccounting.GuestAvailableSpace.Availability);
                Assert.Null(metaRep.StorageAccounting.GuestAvailableSpace.Value);
                Assert.Equal(MetricAvailability.Unavailable, metaRep.StorageAccounting.ApplicationStorageUsage.Availability);
                Assert.Null(metaRep.StorageAccounting.ApplicationStorageUsage.Value);

                // FullIntegrity computes streaming SHA-256 and promotes ValidMetadata -> VerifiedIntegrity
                var fullRep = await fsSvc.EvaluateSystemImageAsync(imgDir, VirtualStorageVerificationMode.FullIntegrity);
                var sysPart = fullRep.Partitions.Single(p => p.Role == PartitionRole.System);
                Assert.Equal(PartitionIntegrityStatus.VerifiedIntegrity, sysPart.IntegrityStatus);
                Assert.NotNull(sysPart.Sha256);
                Assert.Equal(64, sysPart.Sha256!.Length);
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task Filesystem_MissingImageCorruptedUnsupportedIntegrityMismatchInvalidPathAndUnauthorizedAccess()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l3_005_neg_{Guid.NewGuid():N}");
            try
            {
                var storageMgr = new SnapshotIntegrityManager();

                // 1. Missing required system.img -> MissingPartitionArtifact
                var f1 = CreateSystemImageFixture(Path.Combine(tempDir, "t1"), withSystemImg: false);
                using (var sdk = new AndroidSdkDiscoveryService(new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = f1.SdkDir }, processRunnerOverride: StubRunner))
                using (var kSvc = new KernelImageVerificationService(storageMgr, sdk))
                using (var dSvc = new DeviceDriverCompatibilityService(kSvc, sdk))
                using (var fsSvc = new GuestFilesystemCompatibilityService(storageMgr, dSvc, sdk))
                {
                    var r = await fsSvc.EvaluateSystemImageAsync(f1.ImgDir);
                    Assert.Equal(KernelVerificationStatus.Invalid, r.OverallStaticStatus);
                    Assert.Equal(FilesystemErrorCategory.MissingPartitionArtifact, r.PrimaryErrorCategory);

                    // Invalid path chars throw ArgumentException; missing dir returns MissingPartitionArtifact
                    await Assert.ThrowsAsync<ArgumentException>(() => fsSvc.EvaluateSystemImageAsync("   "));
                    var missingDirRep = await fsSvc.EvaluateSystemImageAsync(Path.Combine(tempDir, "does_not_exist"));
                    Assert.Equal(FilesystemErrorCategory.MissingPartitionArtifact, missingDirRep.PrimaryErrorCategory);
                }

                // 2. Corrupted 0-byte & Unsupported NTFS filesystem -> UnsupportedFilesystemFormat
                var f2 = CreateSystemImageFixture(Path.Combine(tempDir, "t2"), systemImgKind: "empty");
                using (var sdk = new AndroidSdkDiscoveryService(new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = f2.SdkDir }, processRunnerOverride: StubRunner))
                using (var kSvc = new KernelImageVerificationService(storageMgr, sdk))
                using (var dSvc = new DeviceDriverCompatibilityService(kSvc, sdk))
                using (var fsSvc = new GuestFilesystemCompatibilityService(storageMgr, dSvc, sdk))
                {
                    var r = await fsSvc.EvaluateSystemImageAsync(f2.ImgDir);
                    Assert.Equal(KernelVerificationStatus.Unsupported, r.OverallStaticStatus);
                    Assert.Equal(FilesystemErrorCategory.UnsupportedFilesystemFormat, r.PrimaryErrorCategory);
                }

                var f3 = CreateSystemImageFixture(Path.Combine(tempDir, "t3"), systemImgKind: "ntfs");
                using (var sdk = new AndroidSdkDiscoveryService(new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = f3.SdkDir }, processRunnerOverride: StubRunner))
                using (var kSvc = new KernelImageVerificationService(storageMgr, sdk))
                using (var dSvc = new DeviceDriverCompatibilityService(kSvc, sdk))
                using (var fsSvc = new GuestFilesystemCompatibilityService(storageMgr, dSvc, sdk))
                {
                    var r = await fsSvc.EvaluateSystemImageAsync(f3.ImgDir);
                    Assert.Equal(KernelVerificationStatus.Unsupported, r.OverallStaticStatus);
                    Assert.Equal(FilesystemErrorCategory.UnsupportedFilesystemFormat, r.PrimaryErrorCategory);
                }

                // 3. SHA-256 integrity mismatch & insufficient host storage
                var f4 = CreateSystemImageFixture(Path.Combine(tempDir, "t4"), systemImgKind: "ext4");
                using (var sdk = new AndroidSdkDiscoveryService(new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = f4.SdkDir }, processRunnerOverride: StubRunner))
                using (var kSvc = new KernelImageVerificationService(storageMgr, sdk))
                using (var dSvc = new DeviceDriverCompatibilityService(kSvc, sdk))
                using (var fsSvc = new GuestFilesystemCompatibilityService(storageMgr, dSvc, sdk))
                {
                    var mismatch = await fsSvc.EvaluateSystemImageAsync(f4.ImgDir, expectedSystemImgSha256: new string('0', 64));
                    Assert.Equal(FilesystemErrorCategory.IntegrityMismatch, mismatch.PrimaryErrorCategory);
                    Assert.Equal(KernelVerificationStatus.Invalid, mismatch.OverallStaticStatus);

                    var lowDisk = await fsSvc.EvaluateSystemImageAsync(
                        f4.ImgDir,
                        overrideFreeDiskBytesForTesting: 64L * 1024 * 1024,
                        overrideTotalDiskBytesForTesting: 100L * 1024 * 1024 * 1024);
                    Assert.Equal(FilesystemErrorCategory.InsufficientStorage, lowDisk.PrimaryErrorCategory);
                }

                // 4. Ownership & permission boundary enforcement
                string sysRoot = f4.ImgDir;
                string projTemp = Path.Combine(tempDir, "proj_temp");
                Assert.False(GuestFilesystemCompatibilityService.ValidateStorageAccessBoundary(Path.Combine(sysRoot, "system.img"), sysRoot, projTemp, writeRequested: true, out var mode1, out _));
                Assert.Equal(PartitionAccessMode.ReadOnlyImmutable, mode1);
                Assert.True(GuestFilesystemCompatibilityService.ValidateStorageAccessBoundary(Path.Combine(sysRoot, "system.img"), sysRoot, projTemp, writeRequested: false, out _, out _));

                Assert.False(GuestFilesystemCompatibilityService.ValidateStorageAccessBoundary("/data/data/com.thirdparty.app/files/private.db", sysRoot, projTemp, writeRequested: false, out _, out _));
                Assert.False(GuestFilesystemCompatibilityService.ValidateStorageAccessBoundary("/system/priv-app/test.apk", sysRoot, projTemp, writeRequested: true, out _, out _));
                Assert.True(GuestFilesystemCompatibilityService.ValidateStorageAccessBoundary("/data/data/com.androidsynccontrol.qa.storage/files/qa_storage_probe/test.bin", sysRoot, projTemp, writeRequested: true, out var modeApp, out _));
                Assert.Equal(PartitionAccessMode.ProjectOwnedAppStorage, modeApp);

                Assert.True(GuestFilesystemCompatibilityService.ValidateStorageAccessBoundary(Path.Combine(projTemp, "a.tmp"), sysRoot, projTemp, writeRequested: true, out var modeTmp, out _));
                Assert.Equal(PartitionAccessMode.TemporaryTestArtifact, modeTmp);
                Assert.False(GuestFilesystemCompatibilityService.ValidateStorageAccessBoundary(Path.Combine(tempDir, "user_owned.txt"), sysRoot, projTemp, writeRequested: true, out _, out _));
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task Filesystem_FixtureConcurrencyCacheInvalidationCancellationDeferralCleanupAndDiagnostics()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l3_005_conc_{Guid.NewGuid():N}");
            try
            {
                // 1. Validate project-owned AndroidFilesystemFixture
                string? repoRoot = FindRepoRoot();
                Assert.NotNull(repoRoot);
                string fixtureJava = Path.Combine(repoRoot!, "tests", "AndroidFilesystemFixture", "src", "com", "androidsynccontrol", "qa", "storage", "BoundedStorageProbeService.java");
                Assert.True(File.Exists(fixtureJava));
                Assert.True(File.Exists(Path.Combine(repoRoot!, "tests", "AndroidFilesystemFixture", "AndroidManifest.xml")));
                Assert.True(File.Exists(Path.Combine(repoRoot!, "tests", "AndroidFilesystemFixture", "src", "com", "androidsynccontrol", "qa", "storage", "BoundedStorageContractTest.java")));

                var fixRes = GuestFilesystemCompatibilityService.ValidateStorageFixtureSource(fixtureJava);
                Assert.True(fixRes.IsValid, fixRes.Evidence);
                Assert.True(fixRes.EnforcesBoundedSizeCaps);
                Assert.True(fixRes.EnforcesAppScopedStorage);
                Assert.True(fixRes.ImplementsDeterministicCleanup);

                var (sdkDir, imgDir) = CreateSystemImageFixture(tempDir, withNonStockAux: true);
                var policy = new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = sdkDir };
                var lowHost = new HostHardwareSnapshot(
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
                    hardwareProbeOverride: _ => Task.FromResult(lowHost),
                    hypervisorProbeOverride: _ => Task.FromResult(whpx));
                await ctrl.InitializeAsync();

                using var sdk = new AndroidSdkDiscoveryService(policy, hostController: ctrl, processRunnerOverride: StubRunner);
                using var kSvc = new KernelImageVerificationService(ctrl.StorageManager, sdk, ctrl);
                using var dSvc = new DeviceDriverCompatibilityService(kSvc, sdk, hostController: ctrl);
                using var fsSvc = new GuestFilesystemCompatibilityService(ctrl.StorageManager, dSvc, sdk, hostController: ctrl);

                // Cancellation
                using (var cts = new CancellationTokenSource())
                {
                    cts.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fsSvc.EvaluateSystemImageAsync(imgDir, ct: cts.Token));
                }

                // Low-memory background deferral
                var deferred = await fsSvc.EvaluateSystemImageAsync(imgDir, isBackgroundOperation: true);
                Assert.True(deferred.BackgroundWorkDeferred);
                Assert.True(deferred.LowMemoryBackpressureActive);
                Assert.Equal(KernelVerificationStatus.NotTested, deferred.OverallStaticStatus);

                // 24 concurrent validations -> single-flight + cache invalidation
                var tasks = Enumerable.Range(0, 24).Select(_ => fsSvc.EvaluateSystemImageAsync(imgDir, storageFixtureJavaPath: fixtureJava)).ToArray();
                var results = await Task.WhenAll(tasks);
                Assert.Equal(1, fsSvc.InspectionsExecuted);
                Assert.Equal(23, fsSvc.CacheHits);
                Assert.All(results, r => Assert.Same(results[0], r));

                fsSvc.InvalidateCache();
                var refreshed = await fsSvc.EvaluateSystemImageAsync(imgDir, storageFixtureJavaPath: fixtureJava);
                Assert.Equal(2, fsSvc.InspectionsExecuted);
                Assert.NotSame(results[0], refreshed);

                // Safe temp file cleanup without touching real artifacts
                string cleanupDir = Path.Combine(tempDir, "cleanup_test");
                Directory.CreateDirectory(cleanupDir);
                string dotTmp = Path.Combine(cleanupDir, ".stale_probe.tmp");
                string keepFile = Path.Combine(cleanupDir, "important.img");
                File.WriteAllBytes(dotTmp, new byte[4096]);
                File.WriteAllBytes(keepFile, new byte[4096]);
                var cleanRep = ctrl.StorageManager.CleanupStaleTempFiles(cleanupDir, TimeSpan.Zero);
                Assert.Equal(1, cleanRep.DeletedCount);
                Assert.False(File.Exists(dotTmp));
                Assert.True(File.Exists(keepFile));

                // Diagnostic integration: modified provenance -> Degraded + L3_FS_PROVENANCE_UNVERIFIED
                string avdHome = Path.Combine(tempDir, "avd");
                string avdData = Path.Combine(avdHome, "FsAvd.avd");
                Directory.CreateDirectory(avdData);
                string rootIni = Path.Combine(avdHome, "FsAvd.ini");
                File.WriteAllText(rootIni, $"path={avdData}\ntarget=android-33\n");
                File.WriteAllText(Path.Combine(avdData, "config.ini"), "abi.type=x86_64\nhw.ramSize=2048\nhw.cpu.ncore=2\nimage.sysdir.1=system-images/android-33/google_apis/x86_64/\n");

                var avdSvc = new AvdConfigurationService(sdk, ctrl);
                using var accel = new HardwareAccelerationVerifier(policy, new HypervisorCapabilityService(), sdk, avdSvc, processRunnerOverride: StubRunner, hypervisorProbeOverride: _ => Task.FromResult(whpx));
                using var vStor = new VirtualStorageService(ctrl.StorageManager, sdk, avdSvc, ctrl);
                using var gfx = new AdaptiveGraphicsService(policy, ctrl.Config.ResourcePolicy, ctrl, avdSvc, apiProbeOverride: () => new HostGraphicsApiSupport(true, true, true));
                using var diag = new RuntimeDiagnosticService(ctrl, sdk, avdSvc, accel, vStor, gfx, kernelVerifier: kSvc, driverCompatibility: dSvc, filesystemValidator: fsSvc);

                var diagRep = await diag.RunDiagnosticsAsync(rootIni, forceRefresh: true);
                Assert.Equal(ReadinessState.Degraded, diagRep.FilesystemCompatibilityReadiness);
                Assert.Contains(diagRep.Findings, f => f.ErrorCode == "L3_FS_PROVENANCE_UNVERIFIED");
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task Filesystem_LiveHostSystemImagesReadOnlyAndPerformanceBenchmark()
        {
            string? repoRoot = FindRepoRoot();
            Assert.NotNull(repoRoot);
            string fixtureJava = Path.Combine(repoRoot!, "tests", "AndroidFilesystemFixture", "src", "com", "androidsynccontrol", "qa", "storage", "BoundedStorageProbeService.java");

            string tempDir = Path.Combine(Path.GetTempPath(), $"l3_005_live_{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(tempDir);
                using var ctrl = new HostInfrastructureController(Path.Combine(tempDir, "host-l305.json"), tempDir);
                await ctrl.InitializeAsync();

                // 1. Cold real system images inspection (read-only MetadataOnly)
                long tCold0 = Stopwatch.GetTimestamp();
                var reports = await ctrl.FilesystemValidator.EvaluateAllInstalledSystemImagesAsync(
                    VirtualStorageVerificationMode.MetadataOnly,
                    storageFixtureJavaPath: fixtureJava,
                    forceRefresh: true);
                double coldMs = Stopwatch.GetElapsedTime(tCold0).TotalMilliseconds;

                // 2. 100-run cached inspection + warmed managed allocation
                long allocBefore = GC.GetAllocatedBytesForCurrentThread();
                long tCache0 = Stopwatch.GetTimestamp();
                for (int i = 0; i < 100; i++)
                    await ctrl.FilesystemValidator.EvaluateAllInstalledSystemImagesAsync(VirtualStorageVerificationMode.MetadataOnly, storageFixtureJavaPath: fixtureJava, forceRefresh: false);
                double cachedMs = Stopwatch.GetElapsedTime(tCache0).TotalMilliseconds / 100.0;
                long avgCachedAllocB = (GC.GetAllocatedBytesForCurrentThread() - allocBefore) / 100;

                // 3. 24-way concurrent cached inspection
                long tConc0 = Stopwatch.GetTimestamp();
                if (reports.Count > 0)
                {
                    var concTasks = Enumerable.Range(0, 24)
                        .Select(_ => ctrl.FilesystemValidator.EvaluateSystemImageAsync(reports[0].SystemImagePath, storageFixtureJavaPath: fixtureJava))
                        .ToArray();
                    await Task.WhenAll(concTasks);
                }
                double conc24Ms = Stopwatch.GetElapsedTime(tConc0).TotalMilliseconds;

                // 4. Streaming SHA-256 I/O benchmark on bounded 8 MB synthetic temp file + safe cleanup latency
                string ioDir = Path.Combine(tempDir, "io_bench");
                Directory.CreateDirectory(ioDir);
                string benchFile = Path.Combine(ioDir, ".bench_8mb.tmp");
                byte[] chunk = new byte[64 * 1024];
                new Random(42).NextBytes(chunk);
                using (var fs = new FileStream(benchFile, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024))
                {
                    for (int i = 0; i < 128; i++) fs.Write(chunk, 0, chunk.Length); // 8 MB
                }

                long tStream0 = Stopwatch.GetTimestamp();
                string sha = await ctrl.StorageManager.ComputeFileSha256Async(benchFile);
                double stream8MbMs = Stopwatch.GetElapsedTime(tStream0).TotalMilliseconds;
                Assert.Equal(64, sha.Length);

                long tClean0 = Stopwatch.GetTimestamp();
                var cleanRep = ctrl.StorageManager.CleanupStaleTempFiles(ioDir, TimeSpan.Zero);
                double cleanupMs = Stopwatch.GetElapsedTime(tClean0).TotalMilliseconds;
                Assert.Equal(1, cleanRep.DeletedCount);

                _output.WriteLine($"[L3-005-BENCH] Images={reports.Count} | ColdMetaMs={coldMs:F2} | CachedMs={cachedMs:F4} | AvgCachedAllocB={avgCachedAllocB} | Conc24Ms={conc24Ms:F3} | Stream8MbSha256Ms={stream8MbMs:F2} | CleanupMs={cleanupMs:F3}");
                foreach (var r in reports)
                {
                    Assert.Equal(DeviceCapabilityState.NotTested, r.RuntimeVerificationState);
                    Assert.False(r.StorageAccounting.LiveGuestStorageMetricsAvailable);
                    Assert.Null(r.StorageAccounting.GuestAvailableSpace.Value);

                    long physMb = (r.StorageAccounting.HostPhysicalDiskUsage.Value ?? 0) / (1024L * 1024L);
                    long logMb = (r.StorageAccounting.VirtualDiskLogicalCapacity.Value ?? 0) / (1024L * 1024L);
                    _output.WriteLine($"[L3-005-LIVE] Path={r.SystemImagePath} | Static={r.OverallStaticStatus} | Provenance={r.ImageProvenance} | CleanBaseline={r.IsApprovedCleanBaseline} | Runtime={r.RuntimeVerificationState} | HostPhys={physMb}MB | VirtLogical={logMb}MB");
                    foreach (var p in r.Partitions)
                    {
                        _output.WriteLine($"[L3-005-LIVE]   Part={p.RelativeName} ({p.Role}) | Format={p.DetectedFormat} | Container={p.ContainerFormat} | Integrity={p.IntegrityStatus} | Mount={p.RuntimeMountState} | Logical={p.LogicalSizeBytes / (1024L * 1024L)}MB | Physical={p.PhysicalSizeBytes / (1024L * 1024L)}MB | {p.Evidence}");
                    }
                }
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
