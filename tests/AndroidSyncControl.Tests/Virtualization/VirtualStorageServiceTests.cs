using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Host.Discovery;
using AndroidSyncControl.Infrastructure.Host.Storage;
using AndroidSyncControl.Infrastructure.Host.Virtualization;
using AndroidSyncControl.Infrastructure.Virtualization;
using Xunit;
using Xunit.Abstractions;

namespace AndroidSyncControl.Tests.Virtualization
{
    public sealed class VirtualStorageServiceTests
    {
        private readonly ITestOutputHelper _output;

        public VirtualStorageServiceTests(ITestOutputHelper output)
        {
            _output = output;
        }

        private static void WriteValidQcow2Header(string path, long virtualCapacityBytes, int version = 3)
        {
            byte[] buf = new byte[4096];
            buf[0] = 0x51; buf[1] = 0x46; buf[2] = 0x49; buf[3] = 0xFB; // QFI\xfb
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(4, 4), (uint)version);
            BinaryPrimitives.WriteUInt64BigEndian(buf.AsSpan(24, 8), (ulong)virtualCapacityBytes);
            File.WriteAllBytes(path, buf);
        }

        private static void WriteValidExt4Header(string path, int sizeBytes = 8192)
        {
            byte[] buf = new byte[Math.Max(2048, sizeBytes)];
            buf[1080] = 0x53; buf[1081] = 0xEF; // ext2/3/4 superblock magic 0xEF53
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

        private static (string SdkDir, string AvdHome, string RootIni1, string RootIni2, string AvdData1) CreateMultiAvdFixture(string root)
        {
            string sdkDir = Path.Combine(root, "sdk");
            Directory.CreateDirectory(Path.Combine(sdkDir, "emulator"));
            File.WriteAllText(Path.Combine(sdkDir, "emulator", "emulator.exe"), "stub");
            Directory.CreateDirectory(Path.Combine(sdkDir, "platform-tools"));
            File.WriteAllText(Path.Combine(sdkDir, "platform-tools", "adb.exe"), "stub");

            // Shared read-only base system image (64 KB ext4 fixture)
            string imgDir = Path.Combine(sdkDir, "system-images", "android-34", "google_apis", "x86_64");
            Directory.CreateDirectory(imgDir);
            WriteValidExt4Header(Path.Combine(imgDir, "system.img"), 65536);

            string avdHome = Path.Combine(root, "avd");
            string avd1Data = Path.Combine(avdHome, "AvdOne.avd");
            string avd2Data = Path.Combine(avdHome, "AvdTwo.avd");
            Directory.CreateDirectory(avd1Data);
            Directory.CreateDirectory(avd2Data);

            string ini1 = Path.Combine(avdHome, "AvdOne.ini");
            string ini2 = Path.Combine(avdHome, "AvdTwo.ini");
            File.WriteAllText(ini1, $"path={avd1Data}\ntarget=android-34\n");
            File.WriteAllText(ini2, $"path={avd2Data}\ntarget=android-34\n");

            string cfg = "abi.type=x86_64\nhw.ramSize=4096\nhw.cpu.ncore=4\nimage.sysdir.1=system-images/android-34/google_apis/x86_64/\n";
            File.WriteAllText(Path.Combine(avd1Data, "config.ini"), cfg);
            File.WriteAllText(Path.Combine(avd2Data, "config.ini"), cfg);

            // Writable Copy-on-Write QCOW2 overlays (distinct per AVD)
            WriteValidQcow2Header(Path.Combine(avd1Data, "userdata-qemu.img.qcow2"), 6L * 1024 * 1024 * 1024);
            WriteValidQcow2Header(Path.Combine(avd2Data, "userdata-qemu.img.qcow2"), 6L * 1024 * 1024 * 1024);

            // Snapshot & temp files inside AvdOne (.managed_stale.tmp = managed temp; user_unowned.tmp = unowned preserved)
            Directory.CreateDirectory(Path.Combine(avd1Data, "snapshots", "snap1"));
            File.WriteAllBytes(Path.Combine(avd1Data, "snapshots", "snap1", "ram.bin"), new byte[8192]);
            string staleTmp = Path.Combine(avd1Data, ".managed_stale.tmp");
            File.WriteAllBytes(staleTmp, new byte[2048]);
            File.SetLastWriteTimeUtc(staleTmp, DateTime.UtcNow.AddHours(-2));
            string unownedTmp = Path.Combine(avd1Data, "user_unowned.tmp");
            File.WriteAllBytes(unownedTmp, new byte[1024]);
            File.SetLastWriteTimeUtc(unownedTmp, DateTime.UtcNow.AddHours(-2));

            return (sdkDir, avdHome, ini1, ini2, avd1Data);
        }

        [Fact]
        public async Task VirtualStorage_FormatsDeduplicatedAccountingAndOwnershipCleanup()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l2_004_dedup_{Guid.NewGuid():N}");
            try
            {
                var (sdkDir, avdHome, ini1, _, avd1Data) = CreateMultiAvdFixture(tempDir);
                var policy = new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = sdkDir, ConfiguredAvdHome = avdHome };
                var storageMgr = new SnapshotIntegrityManager();

                using var sdk = new AndroidSdkDiscoveryService(policy, processRunnerOverride: StubRunner);
                var avdCfg = new AvdConfigurationService(sdk);
                using var svc = new VirtualStorageService(storageMgr, sdk, avdCfg);

                // 1. Multi-AVD accounting deduplicates shared read-only base system.img (counted ONCE, not 2x)
                var summary = await svc.InspectAllDiscoveredAvdsAsync(VirtualStorageVerificationMode.MetadataOnly);
                Assert.Equal(2, summary.AvdCount);
                Assert.Equal(1, summary.UniqueSharedBaseImageCount);
                Assert.Equal(65536, summary.DeduplicatedSharedBaseLogicalBytes);
                Assert.Equal(8192, summary.TotalInstanceWritableLogicalBytes); // 2 x 4096-byte QCOW2 overlays
                Assert.Equal(3072, summary.TotalTempBytes);

                var avd1Rep = summary.PerAvdReports.Single(r => r.AvdName == "AvdOne");
                Assert.Equal(VirtualStorageStatus.Valid, avd1Rep.Status);
                Assert.Single(avd1Rep.SharedBaseImages);
                Assert.Equal(VirtualDiskFormat.RawExt4, avd1Rep.SharedBaseImages[0].Format);
                Assert.True(avd1Rep.SharedBaseImages[0].IsReadOnlySharedBase);
                Assert.Single(avd1Rep.WritableDisks);
                Assert.Equal(VirtualDiskFormat.Qcow2, avd1Rep.WritableDisks[0].Format);
                Assert.Equal(3, avd1Rep.WritableDisks[0].Qcow2Version);
                Assert.Equal(6L * 1024 * 1024 * 1024, avd1Rep.WritableDisks[0].VirtualCapacityBytes);

                // 2. Ownership enforcement on safe cleanup: rejects unowned AVD, cleans stale .tmp on owned AVD without touching QCOW2
                Assert.Throws<UnauthorizedAccessException>(() =>
                    svc.SafeCleanupOwnedTempFiles("AvdOne", avd1Data, new[] { "OtherAvd" }));
                var cleaned = svc.SafeCleanupOwnedTempFiles("AvdOne", avd1Data, new[] { "AvdOne" }, minAge: TimeSpan.FromMinutes(10));
                Assert.Equal(1, cleaned.DeletedCount);
                Assert.Equal(1, cleaned.SkippedLockedOrProtectedCount);
                Assert.True(File.Exists(Path.Combine(avd1Data, "user_unowned.tmp")));
                Assert.True(File.Exists(Path.Combine(avd1Data, "userdata-qemu.img.qcow2")));
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task VirtualStorage_MissingCorruptedUnsupportedFormatInsufficientSpaceAndCancellation()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l2_004_neg_{Guid.NewGuid():N}");
            try
            {
                var (sdkDir, avdHome, ini1, ini2, avd1Data) = CreateMultiAvdFixture(tempDir);
                var policy = new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = sdkDir, ConfiguredAvdHome = avdHome };
                var storageMgr = new SnapshotIntegrityManager();

                using var sdk = new AndroidSdkDiscoveryService(policy, processRunnerOverride: StubRunner);
                var avdCfg = new AvdConfigurationService(sdk);
                using var svc = new VirtualStorageService(storageMgr, sdk, avdCfg);

                // 1. Invalid path rejected
                await Assert.ThrowsAsync<ArgumentException>(() => svc.InspectAvdStorageAsync("invalid|path\0.ini"));

                // 2. Cancellation propagates cleanly
                using (var cts = new CancellationTokenSource())
                {
                    cts.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => svc.InspectAvdStorageAsync(ini1, ct: cts.Token));
                }

                // 3. Insufficient disk capacity -> InsufficientSpace
                var lowDisk = await svc.InspectAvdStorageAsync(
                    ini1,
                    overrideFreeDiskBytesForTesting: 256L * 1024 * 1024,
                    overrideTotalDiskBytesForTesting: 100L * 1024 * 1024 * 1024);
                Assert.Equal(VirtualStorageStatus.InsufficientSpace, lowDisk.Status);
                Assert.Equal(StorageAdmissionDecision.RejectedInsufficientSpace, lowDisk.StorageAdmission!.Decision);

                // 4. Unsupported virtual disk format (.vmdk)
                string vmdk = Path.Combine(avd1Data, "foreign.vmdk");
                File.WriteAllBytes(vmdk, new byte[512]);
                svc.InvalidateCache();
                var unsup = await svc.InspectAvdStorageAsync(ini1, forceRefresh: true);
                Assert.Equal(VirtualStorageStatus.UnsupportedFormat, unsup.Status);
                File.Delete(vmdk);

                // 5. Corrupted QCOW2 header (bad magic)
                File.WriteAllText(Path.Combine(avd1Data, "userdata-qemu.img.qcow2"), "NOT_A_QCOW2_FILE");
                var badQcow = await svc.InspectAvdStorageAsync(ini1, forceRefresh: true);
                Assert.Equal(VirtualStorageStatus.UnsupportedFormat, badQcow.Status);

                // 6. Corrupted 0-byte system.img -> Corrupted
                string sysImg = Path.Combine(sdkDir, "system-images", "android-34", "google_apis", "x86_64", "system.img");
                File.WriteAllBytes(sysImg, Array.Empty<byte>());
                var emptyImg = await svc.InspectAvdStorageAsync(ini2, forceRefresh: true);
                Assert.Equal(VirtualStorageStatus.Corrupted, emptyImg.Status);

                // 7. Missing system.img -> Missing
                File.Delete(sysImg);
                var missingImg = await svc.InspectAvdStorageAsync(ini2, forceRefresh: true);
                Assert.Equal(VirtualStorageStatus.Missing, missingImg.Status);
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task VirtualStorage_LowMemoryHostBackpressureDemandDrivenLazyInitAndConcurrency()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l2_004_lowmem_{Guid.NewGuid():N}");
            try
            {
                var (sdkDir, avdHome, ini1, _, _) = CreateMultiAvdFixture(tempDir);

                var lowRamHost = new HostHardwareSnapshot(
                    "Windows 11", "X64", 12,
                    8L * 1024 * 1024 * 1024, 500L * 1024 * 1024,
                    new List<HostGpuAdapter> { new("NVIDIA RTX 3050", "31.0", 4L * 1024 * 1024 * 1024, true, GpuClass.Discrete, true) },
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

                // 1. Demand-driven lazy init: L2 is NOT allocated during L1-only initialization!
                Assert.False(ctrl.IsVirtualizationLayerInitialized);
                _ = ctrl.VirtualStorage;
                Assert.True(ctrl.IsVirtualizationLayerInitialized);

                // 2. Low-memory host defers background FullIntegrity scan without crashing or forcing load
                var policy = new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = sdkDir, ConfiguredAvdHome = avdHome };
                using var sdk = new AndroidSdkDiscoveryService(policy, hostController: ctrl, processRunnerOverride: StubRunner);
                var avdCfg = new AvdConfigurationService(sdk, ctrl);
                using var svc = new VirtualStorageService(ctrl.StorageManager, sdk, avdCfg, ctrl);

                var deferred = await svc.InspectAvdStorageAsync(ini1, VirtualStorageVerificationMode.FullIntegrity, isBackgroundOperation: true);
                Assert.Equal(VirtualStorageStatus.DeferredLowMemory, deferred.Status);
                Assert.True(deferred.BackgroundWorkDeferred);
                Assert.True(deferred.LowMemoryBackpressureActive);

                // 3. Concurrent foreground MetadataOnly validations reuse bounded metadata cache cleanly
                var tasks = Enumerable.Range(0, 16).Select(_ => svc.InspectAvdStorageAsync(ini1, VirtualStorageVerificationMode.MetadataOnly)).ToArray();
                var results = await Task.WhenAll(tasks);
                Assert.All(results, r => Assert.Equal(VirtualStorageStatus.Valid, r.Status));
                Assert.All(results, r => Assert.True(r.LowMemoryBackpressureActive));
                Assert.True(svc.CacheHits >= 14, $"Expected high cache hit reuse, got {svc.CacheHits}");
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task VirtualStorage_BeforeAfterFootprintAndLiveHostBenchmark()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l2_004_bench_{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(tempDir);

                // 1. Controlled Before vs After managed allocation benchmark on a 16 MB file (NO GC.Collect)
                string testFile = Path.Combine(tempDir, "disk_16mb.img");
                byte[] block = new byte[1024 * 1024];
                new Random(42).NextBytes(block);
                using (var fs = File.Create(testFile))
                {
                    for (int i = 0; i < 16; i++) fs.Write(block, 0, block.Length);
                }

                var mgr = new SnapshotIntegrityManager();

                // Warm-up both paths
                _ = ComputeSha256LegacyNonPooled(testFile, 64 * 1024);
                _ = SnapshotIntegrityManager.ComputeFileSha256(testFile, 64 * 1024);
                _ = await mgr.ComputeFileSha256Async(testFile);

                // Measure BEFORE (new byte[64KB] per file hash, same thread for exact GC.GetAllocatedBytesForCurrentThread)
                long allocBeforeStart = GC.GetAllocatedBytesForCurrentThread();
                var swLegacy = Stopwatch.StartNew();
                for (int i = 0; i < 5; i++) _ = ComputeSha256LegacyNonPooled(testFile, 64 * 1024);
                swLegacy.Stop();
                long legacyAllocPerRun = (GC.GetAllocatedBytesForCurrentThread() - allocBeforeStart) / 5;

                // Measure AFTER (ArrayPool<byte>.Shared streaming in SnapshotIntegrityManager, same thread)
                long allocAfterStart = GC.GetAllocatedBytesForCurrentThread();
                var swPooled = Stopwatch.StartNew();
                for (int i = 0; i < 5; i++) _ = SnapshotIntegrityManager.ComputeFileSha256(testFile, 64 * 1024);
                swPooled.Stop();
                long pooledAllocPerRun = (GC.GetAllocatedBytesForCurrentThread() - allocAfterStart) / 5;

                // Measure async streaming SHA-256 latency across 5 runs
                var swAsync = Stopwatch.StartNew();
                for (int i = 0; i < 5; i++) _ = await mgr.ComputeFileSha256Async(testFile);
                swAsync.Stop();

                // Metadata-only header inspection (100 runs, same thread)
                long metaAllocStart = GC.GetAllocatedBytesForCurrentThread();
                var swMeta = Stopwatch.StartNew();
                for (int i = 0; i < 100; i++) _ = VirtualStorageService.InspectDiskArtifactMetadata(testFile, false);
                swMeta.Stop();
                long metaAllocPerRun = (GC.GetAllocatedBytesForCurrentThread() - metaAllocStart) / 100;

                // 2. Live Host AVD Storage Accounting (read-only, zero mutation, zero AVD launch)
                using var ctrl = new HostInfrastructureController(Path.Combine(tempDir, "host-l204.json"), tempDir);
                await ctrl.InitializeAsync();
                bool lazyBefore = ctrl.IsVirtualizationLayerInitialized;

                var swLive = Stopwatch.StartNew();
                var liveSummary = await ctrl.VirtualStorage.InspectAllDiscoveredAvdsAsync(VirtualStorageVerificationMode.MetadataOnly, forceRefresh: true);
                swLive.Stop();

                var swLiveCached = Stopwatch.StartNew();
                for (int i = 0; i < 50; i++)
                    await ctrl.VirtualStorage.InspectAllDiscoveredAvdsAsync(VirtualStorageVerificationMode.MetadataOnly, forceRefresh: false);
                swLiveCached.Stop();

                long wsMb = Process.GetCurrentProcess().WorkingSet64 / (1024L * 1024L);

                _output.WriteLine($"[L2-004-BENCH] LazyInitBeforeL2Access={lazyBefore} | After={ctrl.IsVirtualizationLayerInitialized}");
                _output.WriteLine($"[L2-004-BENCH] 16MB SHA-256 BEFORE(non-pooled): {swLegacy.Elapsed.TotalMilliseconds / 5.0:F2}ms, Alloc={legacyAllocPerRun} B/run");
                _output.WriteLine($"[L2-004-BENCH] 16MB SHA-256 AFTER(ArrayPool):   {swPooled.Elapsed.TotalMilliseconds / 5.0:F2}ms, Alloc={pooledAllocPerRun} B/run | Async={swAsync.Elapsed.TotalMilliseconds / 5.0:F2}ms");
                _output.WriteLine($"[L2-004-BENCH] MetadataHeaderInspect (16MB):   {swMeta.Elapsed.TotalMilliseconds / 100.0:F3}ms, Alloc={metaAllocPerRun} B/run | WorkingSet={wsMb}MB");
                _output.WriteLine($"[L2-004-LIVE] Avds={liveSummary.AvdCount} | UniqueSharedBase={liveSummary.UniqueSharedBaseImageCount} | ColdScanMs={swLive.Elapsed.TotalMilliseconds:F2} | CachedScanMs={swLiveCached.Elapsed.TotalMilliseconds / 50.0:F3}");
                _output.WriteLine($"[L2-004-LIVE] DedupBaseLogical={liveSummary.DeduplicatedSharedBaseLogicalBytes / (1024 * 1024)}MB Phys={liveSummary.DeduplicatedSharedBasePhysicalBytes / (1024 * 1024)}MB | InstWritableLogical={liveSummary.TotalInstanceWritableLogicalBytes / (1024 * 1024)}MB Phys={liveSummary.TotalInstanceWritablePhysicalBytes / (1024 * 1024)}MB | SnapPhys={liveSummary.TotalSnapshotPhysicalBytes / (1024 * 1024)}MB | Temp={liveSummary.TotalTempBytes}B");

                foreach (var r in liveSummary.PerAvdReports)
                {
                    _output.WriteLine($"[L2-004-LIVE]   AVD={r.AvdName} Status={r.Status} LowMemBP={r.LowMemoryBackpressureActive} BaseImgs={r.SharedBaseImages.Count} WritableDisks={r.WritableDisks.Count} VolFree={r.Accounting.VolumeAvailableBytes / (1024L * 1024 * 1024)}GB");
                    foreach (var d in r.WritableDisks)
                        _output.WriteLine($"[L2-004-LIVE]     Disk: {d.RelativeName} Format={d.Format} CoW={d.IsCopyOnWriteOverlay} Logical={d.LogicalSizeBytes / (1024 * 1024)}MB Phys={d.PhysicalSizeBytes / (1024 * 1024)}MB VirtCap={(d.VirtualCapacityBytes ?? 0) / (1024 * 1024)}MB");
                }

                Assert.False(lazyBefore);
                Assert.True(pooledAllocPerRun < legacyAllocPerRun, $"Expected ArrayPool alloc ({pooledAllocPerRun}B) < legacy alloc ({legacyAllocPerRun}B)");
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        private static string ComputeSha256LegacyNonPooled(string path, int bufferBytes)
        {
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferBytes, FileOptions.SequentialScan);
            byte[] buffer = new byte[bufferBytes];
            int read;
            while ((read = fs.Read(buffer, 0, buffer.Length)) > 0)
                hasher.AppendData(buffer, 0, read);
            return Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
        }
    }
}

