using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Host.Resources;
using AndroidSyncControl.Infrastructure.Host.Storage;

namespace AndroidSyncControl.Infrastructure.Virtualization
{
    public enum VirtualDiskFormat
    {
        Unknown = 0,
        Qcow2 = 1,
        RawExt4 = 2,
        RawAndroidSparse = 3,
        RawImage = 4,
        Unsupported = 5,
    }

    public enum VirtualStorageVerificationMode
    {
        MetadataOnly = 0,
        FullIntegrity = 1,
    }

    public enum VirtualStorageStatus
    {
        Unknown = 0,
        Valid = 1,
        Corrupted = 2,
        Missing = 3,
        UnsupportedFormat = 4,
        InsufficientSpace = 5,
        DeferredLowMemory = 6,
    }

    public sealed record VirtualDiskArtifactInfo(
        string RelativeName,
        string FullPath,
        bool IsReadOnlySharedBase,
        bool IsCopyOnWriteOverlay,
        VirtualDiskFormat Format,
        int? Qcow2Version,
        long LogicalSizeBytes,
        long PhysicalSizeBytes,
        long? VirtualCapacityBytes,
        bool Exists,
        string? Sha256,
        string? Diagnostic);

    public sealed record VirtualStorageAccounting(
        long SharedBaseLogicalBytes,
        long SharedBasePhysicalBytes,
        long InstanceWritableLogicalBytes,
        long InstanceWritablePhysicalBytes,
        long SnapshotLogicalBytes,
        long SnapshotPhysicalBytes,
        long TempStorageBytes,
        long VolumeTotalBytes,
        long VolumeAvailableBytes,
        string VolumeRoot);

    public sealed record AvdVirtualStorageReport(
        string AvdName,
        VirtualStorageStatus Status,
        bool IsOwned,
        bool LowMemoryBackpressureActive,
        bool BackgroundWorkDeferred,
        VirtualStorageAccounting Accounting,
        StorageAdmissionReport? StorageAdmission,
        IReadOnlyList<VirtualDiskArtifactInfo> SharedBaseImages,
        IReadOnlyList<VirtualDiskArtifactInfo> WritableDisks,
        IReadOnlyList<string> Warnings,
        IReadOnlyList<string> Errors,
        DateTimeOffset InspectedAtUtc,
        long InspectionDurationMs);

    public sealed record MultiInstanceStorageSummary(
        int AvdCount,
        int UniqueSharedBaseImageCount,
        long DeduplicatedSharedBaseLogicalBytes,
        long DeduplicatedSharedBasePhysicalBytes,
        long TotalInstanceWritableLogicalBytes,
        long TotalInstanceWritablePhysicalBytes,
        long TotalSnapshotPhysicalBytes,
        long TotalTempBytes,
        IReadOnlyList<AvdVirtualStorageReport> PerAvdReports);

    /// <summary>
    /// L2.4 — Virtual Storage &amp; Resource Footprint Optimization Service.
    /// Composes L1 SnapshotIntegrityManager (streaming ArrayPool SHA-256, Win32 physical sizing,
    /// storage admission, safe cleanup) and L2 AvdConfigurationService / AndroidSdkDiscoveryService.
    /// Never duplicates storage primitives, never loads virtual disks into RAM, deduplicates shared
    /// read-only base images across instances, and applies low-memory backpressure automatically.
    /// </summary>
    public sealed class VirtualStorageService : IDisposable
    {
        private const int MaxMetadataCacheEntries = 64;
        private static readonly HashSet<string> SupportedDiskExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".img", ".qcow2", ".bin",
        };
        private static readonly HashSet<string> UnsupportedDiskExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".vmdk", ".vhd", ".vhdx", ".vdi", ".iso",
        };
        private static readonly string[] SharedBaseImageFileNames =
        {
            "system.img", "vendor.img", "ramdisk.img", "kernel-ranchu", "kernel-ranchu-64", "encryptionkey.img",
        };
        private static readonly EnumerationOptions SafeEnumOptions = new()
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };

        private readonly SnapshotIntegrityManager _storageManager;
        private readonly AndroidSdkDiscoveryService _sdkDiscovery;
        private readonly AvdConfigurationService _avdConfiguration;
        private readonly HostInfrastructureController? _hostController;

        private readonly SemaphoreSlim _normalConcurrencyGate;
        private readonly SemaphoreSlim _lowMemoryConcurrencyGate = new(1, 1);
        private readonly ConcurrentDictionary<string, (string VersionKey, AvdVirtualStorageReport Report)> _metadataCache =
            new(StringComparer.OrdinalIgnoreCase);

        private int _inspectionsExecuted;
        private int _cacheHits;
        private int _disposed;

        public int InspectionsExecuted => Volatile.Read(ref _inspectionsExecuted);
        public int CacheHits => Volatile.Read(ref _cacheHits);
        public int MetadataCacheCount => _metadataCache.Count;

        public VirtualStorageService(
            SnapshotIntegrityManager storageManager,
            AndroidSdkDiscoveryService sdkDiscovery,
            AvdConfigurationService avdConfiguration,
            HostInfrastructureController? hostController = null)
        {
            _storageManager = storageManager ?? throw new ArgumentNullException(nameof(storageManager));
            _sdkDiscovery = sdkDiscovery ?? throw new ArgumentNullException(nameof(sdkDiscovery));
            _avdConfiguration = avdConfiguration ?? throw new ArgumentNullException(nameof(avdConfiguration));
            _hostController = hostController;
            _normalConcurrencyGate = new SemaphoreSlim(
                _storageManager.Policy.MaxConcurrentStorageValidations,
                _storageManager.Policy.MaxConcurrentStorageValidations);
        }

        public void InvalidateCache() => _metadataCache.Clear();

        /// <summary>
        /// Inspects virtual disk header (at most 1,100 bytes — never loads disk into RAM).
        /// Identifies QCOW2 (with virtual capacity from header), Android Sparse, Raw Ext4, Raw Image, or Unsupported.
        /// </summary>
        public static VirtualDiskArtifactInfo InspectDiskArtifactMetadata(
            string filePath,
            bool isReadOnlySharedBase,
            string? sha256 = null)
        {
            string name = Path.GetFileName(filePath);
            if (string.IsNullOrWhiteSpace(filePath) || filePath.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            {
                return new VirtualDiskArtifactInfo(name, filePath, isReadOnlySharedBase, false,
                    VirtualDiskFormat.Unknown, null, 0, 0, null, false, null, "Invalid file path.");
            }

            if (!File.Exists(filePath))
            {
                return new VirtualDiskArtifactInfo(name, filePath, isReadOnlySharedBase, false,
                    VirtualDiskFormat.Unknown, null, 0, 0, null, false, null, $"Missing disk artifact: '{name}'.");
            }

            string ext = Path.GetExtension(filePath);
            long logicalBytes = new FileInfo(filePath).Length;
            long physicalBytes = SnapshotIntegrityManager.GetPhysicalFileSizeBytes(filePath);
            bool isCow = filePath.EndsWith(".qcow2", StringComparison.OrdinalIgnoreCase);

            if (UnsupportedDiskExtensions.Contains(ext))
            {
                return new VirtualDiskArtifactInfo(name, Path.GetFullPath(filePath), isReadOnlySharedBase, false,
                    VirtualDiskFormat.Unsupported, null, logicalBytes, physicalBytes, null, true, sha256,
                    $"Unsupported virtual disk container format '{ext}'.");
            }

            if (logicalBytes == 0)
            {
                return new VirtualDiskArtifactInfo(name, Path.GetFullPath(filePath), isReadOnlySharedBase, isCow,
                    VirtualDiskFormat.Unknown, null, 0, physicalBytes, null, true, sha256,
                    $"Disk artifact '{name}' is empty (0 bytes) and likely corrupted.");
            }

            // Read bounded header only (<= 1,100 bytes; zero large allocation)
            Span<byte> header = stackalloc byte[1100];
            int bytesRead;
            try
            {
                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, FileOptions.SequentialScan);
                bytesRead = fs.Read(header);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new VirtualDiskArtifactInfo(name, Path.GetFullPath(filePath), isReadOnlySharedBase, isCow,
                    VirtualDiskFormat.Unknown, null, logicalBytes, physicalBytes, null, true, sha256,
                    $"Unable to inspect header: {ex.Message}");
            }

            // 1. QCOW2 magic: 'Q', 'F', 'I', 0xFB
            if (bytesRead >= 32 && header[0] == 0x51 && header[1] == 0x46 && header[2] == 0x49 && header[3] == 0xFB)
            {
                int qcowVer = (int)BinaryPrimitives.ReadUInt32BigEndian(header.Slice(4, 4));
                long virtualSize = (long)BinaryPrimitives.ReadUInt64BigEndian(header.Slice(24, 8));
                if (qcowVer is < 2 or > 3 || virtualSize <= 0)
                {
                    return new VirtualDiskArtifactInfo(name, Path.GetFullPath(filePath), isReadOnlySharedBase, true,
                        VirtualDiskFormat.Unsupported, qcowVer, logicalBytes, physicalBytes, virtualSize, true, sha256,
                        $"Invalid or unsupported QCOW2 header (version={qcowVer}, virtualSize={virtualSize}).");
                }
                return new VirtualDiskArtifactInfo(name, Path.GetFullPath(filePath), isReadOnlySharedBase, true,
                    VirtualDiskFormat.Qcow2, qcowVer, logicalBytes, physicalBytes, virtualSize, true, sha256, null);
            }

            // File claims .qcow2 extension but lacks QCOW2 magic -> corrupted header!
            if (isCow)
            {
                return new VirtualDiskArtifactInfo(name, Path.GetFullPath(filePath), isReadOnlySharedBase, true,
                    VirtualDiskFormat.Unsupported, null, logicalBytes, physicalBytes, null, true, sha256,
                    $"File '{name}' has .qcow2 extension but invalid QCOW2 magic signature.");
            }

            // 2. Android Sparse Image magic: 0xED26FF3A (little-endian: 3A FF 26 ED)
            if (bytesRead >= 28 && header[0] == 0x3A && header[1] == 0xFF && header[2] == 0x26 && header[3] == 0xED)
            {
                return new VirtualDiskArtifactInfo(name, Path.GetFullPath(filePath), isReadOnlySharedBase, false,
                    VirtualDiskFormat.RawAndroidSparse, null, logicalBytes, physicalBytes, null, true, sha256, null);
            }

            // 3. Ext2/3/4 superblock magic at offset 0x438 (1080): 0x53 0xEF (little-endian 0xEF53)
            if (bytesRead >= 1082 && header[1080] == 0x53 && header[1081] == 0xEF)
            {
                return new VirtualDiskArtifactInfo(name, Path.GetFullPath(filePath), isReadOnlySharedBase, false,
                    VirtualDiskFormat.RawExt4, null, logicalBytes, physicalBytes, logicalBytes, true, sha256, null);
            }

            if (SupportedDiskExtensions.Contains(ext) || name.StartsWith("kernel-", StringComparison.OrdinalIgnoreCase))
            {
                return new VirtualDiskArtifactInfo(name, Path.GetFullPath(filePath), isReadOnlySharedBase, false,
                    VirtualDiskFormat.RawImage, null, logicalBytes, physicalBytes, logicalBytes, true, sha256, null);
            }

            return new VirtualDiskArtifactInfo(name, Path.GetFullPath(filePath), isReadOnlySharedBase, false,
                VirtualDiskFormat.Unsupported, null, logicalBytes, physicalBytes, null, true, sha256,
                $"Unrecognized virtual disk format for '{name}'.");
        }

        /// <summary>
        /// Inspects virtual storage for a single AVD using metadata-first validation, version-aware caching,
        /// and automatic low-memory backpressure. Never modifies read-only base images or AVD configs.
        /// </summary>
        public async Task<AvdVirtualStorageReport> InspectAvdStorageAsync(
            string avdRootIniPath,
            VirtualStorageVerificationMode mode = VirtualStorageVerificationMode.MetadataOnly,
            IReadOnlyCollection<string>? ownedAvdNames = null,
            bool isBackgroundOperation = false,
            bool forceRefresh = false,
            long? overrideFreeDiskBytesForTesting = null,
            long? overrideTotalDiskBytesForTesting = null,
            CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ct.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(avdRootIniPath) || avdRootIniPath.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
                throw new ArgumentException("Invalid AVD root .ini path.", nameof(avdRootIniPath));

            var sw = Stopwatch.StartNew();
            bool lowMemory = IsHostUnderMemoryPressure();
            string avdName = Path.GetFileNameWithoutExtension(avdRootIniPath);
            bool isOwned = ownedAvdNames is null || ownedAvdNames.Contains(avdName, StringComparer.OrdinalIgnoreCase);

            // Low-resource host policy: defer non-critical background full-integrity scans under high memory pressure
            if (isBackgroundOperation &&
                mode == VirtualStorageVerificationMode.FullIntegrity &&
                lowMemory &&
                _storageManager.Policy.DeferBackgroundStorageOnHighMemoryPressure)
            {
                sw.Stop();
                return new AvdVirtualStorageReport(
                    AvdName: avdName,
                    Status: VirtualStorageStatus.DeferredLowMemory,
                    IsOwned: isOwned,
                    LowMemoryBackpressureActive: true,
                    BackgroundWorkDeferred: true,
                    Accounting: new VirtualStorageAccounting(0, 0, 0, 0, 0, 0, 0, 0, 0, string.Empty),
                    StorageAdmission: null,
                    SharedBaseImages: Array.Empty<VirtualDiskArtifactInfo>(),
                    WritableDisks: Array.Empty<VirtualDiskArtifactInfo>(),
                    Warnings: new[] { "Background full-integrity storage scan deferred due to high host memory pressure." },
                    Errors: Array.Empty<string>(),
                    InspectedAtUtc: DateTimeOffset.UtcNow,
                    InspectionDurationMs: sw.ElapsedMilliseconds);
            }

            // Concurrency throttling: restrict to 1 concurrent I/O worker when host is under memory pressure
            SemaphoreSlim ioGate = lowMemory ? _lowMemoryConcurrencyGate : _normalConcurrencyGate;
            await ioGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ct.ThrowIfCancellationRequested();

                var avdReport = await _avdConfiguration.ValidateAvdIniPathAsync(avdRootIniPath, forceRefresh: false, ct).ConfigureAwait(false);
                var cfg = avdReport.Configuration;

                string versionKey = BuildStorageVersionKey(cfg, mode, overrideFreeDiskBytesForTesting);
                if (!forceRefresh &&
                    mode == VirtualStorageVerificationMode.MetadataOnly &&
                    _metadataCache.TryGetValue(avdRootIniPath, out var cached) &&
                    string.Equals(cached.VersionKey, versionKey, StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref _cacheHits);
                    return cached.Report;
                }

                Interlocked.Increment(ref _inspectionsExecuted);
                var warnings = new List<string>();
                var errors = new List<string>();

                if (lowMemory)
                    warnings.Add("Host memory pressure detected; concurrent storage I/O throttled to 1 worker.");

                if (string.IsNullOrWhiteSpace(cfg.DataDirPath) || !Directory.Exists(cfg.DataDirPath))
                {
                    errors.Add($"AVD storage directory is invalid or missing: '{cfg.DataDirPath ?? "(null)"}'.");
                    sw.Stop();
                    return new AvdVirtualStorageReport(
                        avdName, VirtualStorageStatus.Missing, isOwned, lowMemory, false,
                        new VirtualStorageAccounting(0, 0, 0, 0, 0, 0, 0, 0, 0, string.Empty),
                        null, Array.Empty<VirtualDiskArtifactInfo>(), Array.Empty<VirtualDiskArtifactInfo>(),
                        warnings.AsReadOnly(), errors.AsReadOnly(), DateTimeOffset.UtcNow, sw.ElapsedMilliseconds);
                }

                // 1. Inspect Read-Only Shared Base Images (SDK system-images directory)
                var baseImages = new List<VirtualDiskArtifactInfo>();
                long baseLogical = 0, basePhysical = 0;

                if (!string.IsNullOrWhiteSpace(cfg.ResolvedSystemImagePath) && Directory.Exists(cfg.ResolvedSystemImagePath))
                {
                    foreach (var imgName in SharedBaseImageFileNames)
                    {
                        ct.ThrowIfCancellationRequested();
                        string path = Path.Combine(cfg.ResolvedSystemImagePath, imgName);
                        if (!File.Exists(path)) continue;

                        string? hash = mode == VirtualStorageVerificationMode.FullIntegrity
                            ? await _storageManager.ComputeFileSha256Async(path, ct).ConfigureAwait(false)
                            : null;
                        var info = InspectDiskArtifactMetadata(path, isReadOnlySharedBase: true, sha256: hash);
                        baseImages.Add(info);
                        baseLogical += info.LogicalSizeBytes;
                        basePhysical += info.PhysicalSizeBytes;
                    }

                    if (!baseImages.Any(b => b.RelativeName.Equals("system.img", StringComparison.OrdinalIgnoreCase)))
                        errors.Add($"Required base image 'system.img' missing in '{cfg.ResolvedSystemImagePath}'.");
                }
                else
                {
                    errors.Add($"Resolved system image directory not found: '{cfg.ResolvedSystemImagePath ?? "(unresolved)"}'.");
                }

                // 2. Inspect Writable Instance Data Partitions (CoW QCOW2 & .img files in AVD data dir, top-level)
                var writableDisks = new List<VirtualDiskArtifactInfo>();
                long instLogical = 0, instPhysical = 0;

                foreach (var file in Directory.EnumerateFiles(cfg.DataDirPath, "*", SearchOption.TopDirectoryOnly))
                {
                    ct.ThrowIfCancellationRequested();
                    string ext = Path.GetExtension(file);
                    if (!SupportedDiskExtensions.Contains(ext) && !UnsupportedDiskExtensions.Contains(ext))
                        continue;

                    string? hash = mode == VirtualStorageVerificationMode.FullIntegrity
                        ? await _storageManager.ComputeFileSha256Async(file, ct).ConfigureAwait(false)
                        : null;
                    var info = InspectDiskArtifactMetadata(file, isReadOnlySharedBase: false, sha256: hash);
                    writableDisks.Add(info);
                    instLogical += info.LogicalSizeBytes;
                    instPhysical += info.PhysicalSizeBytes;
                }

                // 3. Snapshot & Temp Storage Accounting (NTFS reparse-point safe, bounded traversal)
                long snapLogical = 0, snapPhysical = 0, tempBytes = 0;
                string snapsDir = Path.Combine(cfg.DataDirPath, "snapshots");
                if (Directory.Exists(snapsDir))
                {
                    foreach (var f in Directory.EnumerateFiles(snapsDir, "*", SafeEnumOptions))
                    {
                        ct.ThrowIfCancellationRequested();
                        try
                        {
                            snapLogical += new FileInfo(f).Length;
                            snapPhysical += SnapshotIntegrityManager.GetPhysicalFileSizeBytes(f);
                        }
                        catch (IOException) { }
                        catch (UnauthorizedAccessException) { }
                    }
                }

                foreach (var f in Directory.EnumerateFiles(cfg.DataDirPath, "*.tmp", SafeEnumOptions))
                {
                    try { tempBytes += new FileInfo(f).Length; } catch { }
                }

                // 4. L1 Volume-Aware Storage Admission (reused directly from SnapshotIntegrityManager)
                var storageAdmission = _storageManager.EvaluateStorageAdmission(
                    cfg.DataDirPath,
                    additionalRequiredBytes: 0,
                    overrideFreeBytesForTesting: overrideFreeDiskBytesForTesting,
                    overrideTotalBytesForTesting: overrideTotalDiskBytesForTesting);

                if (storageAdmission.Decision != StorageAdmissionDecision.Approved)
                    errors.Add(storageAdmission.Reason);

                // 5. Evaluate Artifact Health Status
                bool hasUnsupported = baseImages.Any(x => x.Format == VirtualDiskFormat.Unsupported) ||
                                      writableDisks.Any(x => x.Format == VirtualDiskFormat.Unsupported);
                bool hasCorrupted = baseImages.Any(x => x.LogicalSizeBytes == 0 || (x.Diagnostic is not null && x.Format != VirtualDiskFormat.Unsupported)) ||
                                    writableDisks.Any(x => x.LogicalSizeBytes == 0 || (x.Diagnostic is not null && x.Format != VirtualDiskFormat.Unsupported));

                foreach (var art in baseImages.Concat(writableDisks).Where(a => !string.IsNullOrWhiteSpace(a.Diagnostic)))
                    errors.Add(art.Diagnostic!);

                VirtualStorageStatus status;
                if (hasUnsupported)
                    status = VirtualStorageStatus.UnsupportedFormat;
                else if (hasCorrupted)
                    status = VirtualStorageStatus.Corrupted;
                else if (errors.Any(e => e.Contains("missing", StringComparison.OrdinalIgnoreCase) || e.Contains("not found", StringComparison.OrdinalIgnoreCase)))
                    status = VirtualStorageStatus.Missing;
                else if (storageAdmission.Decision != StorageAdmissionDecision.Approved)
                    status = VirtualStorageStatus.InsufficientSpace;
                else
                    status = VirtualStorageStatus.Valid;

                var accounting = new VirtualStorageAccounting(
                    SharedBaseLogicalBytes: baseLogical,
                    SharedBasePhysicalBytes: basePhysical,
                    InstanceWritableLogicalBytes: instLogical,
                    InstanceWritablePhysicalBytes: instPhysical,
                    SnapshotLogicalBytes: snapLogical,
                    SnapshotPhysicalBytes: snapPhysical,
                    TempStorageBytes: tempBytes,
                    VolumeTotalBytes: storageAdmission.VolumeTotalBytes,
                    VolumeAvailableBytes: storageAdmission.VolumeFreeBytes,
                    VolumeRoot: storageAdmission.VolumeRoot);

                sw.Stop();
                var report = new AvdVirtualStorageReport(
                    AvdName: avdName,
                    Status: status,
                    IsOwned: isOwned,
                    LowMemoryBackpressureActive: lowMemory,
                    BackgroundWorkDeferred: false,
                    Accounting: accounting,
                    StorageAdmission: storageAdmission,
                    SharedBaseImages: baseImages.AsReadOnly(),
                    WritableDisks: writableDisks.AsReadOnly(),
                    Warnings: warnings.AsReadOnly(),
                    Errors: errors.AsReadOnly(),
                    InspectedAtUtc: DateTimeOffset.UtcNow,
                    InspectionDurationMs: sw.ElapsedMilliseconds);

                if (mode == VirtualStorageVerificationMode.MetadataOnly)
                {
                    if (_metadataCache.Count >= MaxMetadataCacheEntries)
                        _metadataCache.Clear();
                    _metadataCache[avdRootIniPath] = (versionKey, report);
                }

                return report;
            }
            finally
            {
                ioGate.Release();
            }
        }

        /// <summary>
        /// Inspects all discovered AVDs and deduplicates shared read-only base system images so
        /// shared base storage is NEVER double-counted across multiple AVDs.
        /// </summary>
        public async Task<MultiInstanceStorageSummary> InspectAllDiscoveredAvdsAsync(
            VirtualStorageVerificationMode mode = VirtualStorageVerificationMode.MetadataOnly,
            bool forceRefresh = false,
            CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ct.ThrowIfCancellationRequested();

            var caps = await _sdkDiscovery.DiscoverAsync(forceRefresh: false, ct: ct).ConfigureAwait(false);
            var perAvd = new List<AvdVirtualStorageReport>(caps.AvailableAvds.Count);
            var seenBasePaths = new Dictionary<string, (long Logical, long Physical)>(StringComparer.OrdinalIgnoreCase);

            long totalInstLogical = 0, totalInstPhysical = 0, totalSnapPhysical = 0, totalTemp = 0;

            foreach (var avd in caps.AvailableAvds)
            {
                ct.ThrowIfCancellationRequested();
                var rep = await InspectAvdStorageAsync(avd.IniPath, mode, forceRefresh: forceRefresh, ct: ct).ConfigureAwait(false);
                perAvd.Add(rep);

                foreach (var baseImg in rep.SharedBaseImages)
                {
                    if (!string.IsNullOrWhiteSpace(baseImg.FullPath) && !seenBasePaths.ContainsKey(baseImg.FullPath))
                        seenBasePaths[baseImg.FullPath] = (baseImg.LogicalSizeBytes, baseImg.PhysicalSizeBytes);
                }

                totalInstLogical += rep.Accounting.InstanceWritableLogicalBytes;
                totalInstPhysical += rep.Accounting.InstanceWritablePhysicalBytes;
                totalSnapPhysical += rep.Accounting.SnapshotPhysicalBytes;
                totalTemp += rep.Accounting.TempStorageBytes;
            }

            long dedupBaseLogical = seenBasePaths.Values.Sum(x => x.Logical);
            long dedupBasePhysical = seenBasePaths.Values.Sum(x => x.Physical);

            return new MultiInstanceStorageSummary(
                AvdCount: perAvd.Count,
                UniqueSharedBaseImageCount: seenBasePaths.Count,
                DeduplicatedSharedBaseLogicalBytes: dedupBaseLogical,
                DeduplicatedSharedBasePhysicalBytes: dedupBasePhysical,
                TotalInstanceWritableLogicalBytes: totalInstLogical,
                TotalInstanceWritablePhysicalBytes: totalInstPhysical,
                TotalSnapshotPhysicalBytes: totalSnapPhysical,
                TotalTempBytes: totalTemp,
                PerAvdReports: perAvd.AsReadOnly());
        }

        /// <summary>
        /// Safely cleans stale temporary files ONLY for explicitly owned AVDs; never deletes read-only base images
        /// or active/unmanaged files. Delegates directly to L1 SnapshotIntegrityManager.CleanupTemporaryFiles.
        /// </summary>
        public CleanupReport SafeCleanupOwnedTempFiles(
            string avdName,
            string avdDataDir,
            IReadOnlyCollection<string> ownedAvdNames,
            TimeSpan? minAge = null)
        {
            if (ownedAvdNames is null || !ownedAvdNames.Contains(avdName, StringComparer.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException($"AVD '{avdName}' is outside managed ownership scope; cleanup denied.");

            var report = _storageManager.CleanupStaleTempFiles(avdDataDir, minAge ?? TimeSpan.FromMinutes(15));
            InvalidateCache();
            return report;
        }

        private bool IsHostUnderMemoryPressure()
        {
            if (_hostController is null) return false;
            var snap = _hostController.GetStatusSnapshot();
            if (snap.LastResourceAdmission is null) return false;
            return snap.LastResourceAdmission.Admission == AdmissionDecision.Rejected ||
                   snap.LastResourceAdmission.MemoryPressure is MemoryPressureLevel.High or MemoryPressureLevel.Critical;
        }

        private static string BuildStorageVersionKey(
            ParsedAvdConfiguration cfg,
            VirtualStorageVerificationMode mode,
            long? overrideFreeBytes)
        {
            long dirTicks = (!string.IsNullOrWhiteSpace(cfg.DataDirPath) && Directory.Exists(cfg.DataDirPath))
                ? Directory.GetLastWriteTimeUtc(cfg.DataDirPath).Ticks
                : 0;
            return $"{(int)mode}|{cfg.ConfigSha256}|{dirTicks}|{cfg.ResolvedSystemImagePath}|{overrideFreeBytes}";
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _normalConcurrencyGate.Dispose();
            _lowMemoryConcurrencyGate.Dispose();
        }
    }
}
