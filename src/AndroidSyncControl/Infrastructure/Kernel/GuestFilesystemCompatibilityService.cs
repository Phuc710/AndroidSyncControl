using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Host.Monitoring;
using AndroidSyncControl.Infrastructure.Host.Resources;
using AndroidSyncControl.Infrastructure.Host.Storage;
using AndroidSyncControl.Infrastructure.Virtualization;

namespace AndroidSyncControl.Infrastructure.Kernel
{
    public enum GuestFilesystemFormat
    {
        Unknown = 0,
        Ext4 = 1,
        Ext2OrExt3 = 2,
        Erofs = 3,
        F2fs = 4,
        GptAndroidDynamicDisk = 5,
        AndroidSparseContainer = 6,
        RamdiskArchive = 7,
        Qcow2Overlay = 8,
        UnformattedZeroedTemplate = 9,
        Unsupported = 10,
    }

    public enum PartitionRole
    {
        System = 0,
        Vendor = 1,
        Ramdisk = 2,
        Userdata = 3,
        EncryptionKey = 4,
        Other = 5,
    }

    public enum PartitionAccessMode
    {
        ReadOnlyImmutable = 0,
        WritableInstanceData = 1,
        ProjectOwnedAppStorage = 2,
        TemporaryTestArtifact = 3,
        UserOwnedData = 4,
    }

    public enum PartitionIntegrityStatus
    {
        UnknownIntegrity = 0,
        ValidMetadata = 1,
        VerifiedIntegrity = 2,
        IncompatibleArtifact = 3,
        ModifiedOrUnknownProvenance = 4,
        MissingArtifact = 5,
    }

    public enum FilesystemErrorCategory
    {
        None = 0,
        MissingPartitionArtifact = 1,
        UnsupportedFilesystemFormat = 2,
        IntegrityMismatch = 3,
        InsufficientStorage = 4,
        UnverifiedProvenance = 5,
        PermissionFailure = 6,
        IoError = 7,
        RuntimeVerificationUnavailable = 8,
    }

    public sealed record PartitionArtifactReport(
        PartitionRole Role,
        string RelativeName,
        string FullPath,
        PartitionAccessMode AccessMode,
        GuestFilesystemFormat DetectedFormat,
        VirtualDiskFormat ContainerFormat,
        PartitionIntegrityStatus IntegrityStatus,
        bool Exists,
        long LogicalSizeBytes,
        long PhysicalSizeBytes,
        string? Sha256,
        DeviceCapabilityState RuntimeMountState,
        string Evidence);

    public sealed record GuestStorageAccountingSnapshot(
        ScopedMemoryMetric HostPhysicalDiskUsage,
        ScopedMemoryMetric VirtualDiskLogicalCapacity,
        ScopedMemoryMetric GuestFilesystemCapacity,
        ScopedMemoryMetric GuestAvailableSpace,
        ScopedMemoryMetric ApplicationStorageUsage,
        bool LiveGuestStorageMetricsAvailable,
        DateTimeOffset CapturedAtUtc);

    public sealed record StorageFixtureValidationResult(
        bool IsValid,
        string? PackageName,
        bool EnforcesBoundedSizeCaps,
        bool EnforcesAppScopedStorage,
        bool ImplementsDeterministicCleanup,
        long DeclaredMaxFileBytes,
        string Evidence,
        IReadOnlyList<string> Errors);

    public sealed record GuestFilesystemCompatibilityReport(
        string SystemImagePath,
        KernelVerificationStatus OverallStaticStatus,
        DeviceCapabilityState RuntimeVerificationState,
        ImageProvenanceStatus ImageProvenance,
        bool IsApprovedCleanBaseline,
        bool OwnershipBoundaryEnforced,
        FilesystemErrorCategory PrimaryErrorCategory,
        IReadOnlyList<PartitionArtifactReport> Partitions,
        GuestStorageAccountingSnapshot StorageAccounting,
        StorageAdmissionReport? HostStorageAdmission,
        StorageFixtureValidationResult? FixtureValidation,
        bool LowMemoryBackpressureActive,
        bool BackgroundWorkDeferred,
        IReadOnlyList<string> Warnings,
        IReadOnlyList<string> Errors,
        DateTimeOffset VerifiedAtUtc,
        long VerificationDurationMs);

    /// <summary>
    /// L3.5 — Guest Filesystem &amp; Storage Compatibility Verification Service.
    /// Reuses L1 SnapshotIntegrityManager (ArrayPool streaming SHA-256, Win32 physical file size, storage admission),
    /// L2 VirtualStorageService (container inspection), and L3.2 DeviceDriverCompatibilityService (provenance).
    /// Inspects real binary filesystem headers (EXT4/EXT2/3, EROFS, F2FS, GPT/Android dynamic disk, Android Sparse,
    /// QCOW2, Gzip/LZ4/CPIO ramdisk) using bounded 4 KB reads — never infers format from file extension alone and
    /// never claims a filesystem is mounted until verified inside a live Android Guest.
    /// </summary>
    public sealed class GuestFilesystemCompatibilityService : IDisposable
    {
        public const string AuthorizedStorageFixturePackagePrefix = "com.androidsynccontrol.qa.";
        public const long MaxSafeFixtureFileBytes = 16L * 1024 * 1024; // 16 MB hard ceiling for QA storage fixtures
        private const int HeaderProbeBytes = 4128; // Covers GPT (512), EXT/EROFS/F2FS superblock (1024..1152), and liblp/super header (4096)
        private const int MaxCacheEntries = 64;
        private const long MaxFixtureSourceBytes = 64 * 1024;

        private static readonly (string FileName, PartitionRole Role, bool Required)[] SystemImagePartitions =
        {
            ("system.img", PartitionRole.System, true),
            ("vendor.img", PartitionRole.Vendor, false),
            ("ramdisk.img", PartitionRole.Ramdisk, true),
            ("userdata.img", PartitionRole.Userdata, false),
            ("encryptionkey.img", PartitionRole.EncryptionKey, false),
        };

        private static readonly Regex JavaPackageRegex = new(@"^\s*package\s+(?<pkg>[a-zA-Z0-9_.]+)\s*;", RegexOptions.Multiline | RegexOptions.Compiled);
        private static readonly Regex MaxFileCapRegex = new(@"MAX_TEST_FILE_BYTES\s*=\s*(?<val>[0-9_*\s]+);", RegexOptions.Compiled);

        private readonly SnapshotIntegrityManager _storageManager;
        private readonly DeviceDriverCompatibilityService _driverCompatibility;
        private readonly AndroidSdkDiscoveryService _sdkDiscovery;
        private readonly HostInfrastructureController? _hostController;

        private readonly SemaphoreSlim _singleFlightGate = new(1, 1);
        private readonly ConcurrentDictionary<string, (string VersionKey, GuestFilesystemCompatibilityReport Report)> _cache =
            new(StringComparer.OrdinalIgnoreCase);

        private int _inspectionsExecuted;
        private int _cacheHits;
        private int _disposed;

        public int InspectionsExecuted => Volatile.Read(ref _inspectionsExecuted);
        public int CacheHits => Volatile.Read(ref _cacheHits);

        public GuestFilesystemCompatibilityService(
            SnapshotIntegrityManager storageManager,
            DeviceDriverCompatibilityService driverCompatibility,
            AndroidSdkDiscoveryService sdkDiscovery,
            HostInfrastructureController? hostController = null)
        {
            _storageManager = storageManager ?? throw new ArgumentNullException(nameof(storageManager));
            _driverCompatibility = driverCompatibility ?? throw new ArgumentNullException(nameof(driverCompatibility));
            _sdkDiscovery = sdkDiscovery ?? throw new ArgumentNullException(nameof(sdkDiscovery));
            _hostController = hostController;
        }

        public void InvalidateCache() => _cache.Clear();

        /// <summary>
        /// Enforces strict filesystem ownership boundaries:
        /// - Immutable system images are strictly read-only.
        /// - Third-party Android app private storage (/data/data/com.thirdparty...) is strictly denied.
        /// - Write access is allowed only inside an explicit project-owned writable/temp root.
        /// </summary>
        public static bool ValidateStorageAccessBoundary(
            string targetPath,
            string? immutableSystemImageRoot,
            string? writableProjectRoot,
            bool writeRequested,
            out PartitionAccessMode classifiedMode,
            out string reason)
        {
            if (string.IsNullOrWhiteSpace(targetPath))
            {
                classifiedMode = PartitionAccessMode.UserOwnedData;
                reason = "Permission denied: target storage path is empty.";
                return false;
            }

            string trimmed = targetPath.Trim();

            // Android Guest path guard: deny private storage of non-project apps and destructive writes to /system or /vendor
            if (trimmed.StartsWith("/data/data/", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("/data/user/", StringComparison.OrdinalIgnoreCase))
            {
                bool isOwnedAppPath = trimmed.Contains(AuthorizedStorageFixturePackagePrefix, StringComparison.Ordinal);
                classifiedMode = isOwnedAppPath ? PartitionAccessMode.ProjectOwnedAppStorage : PartitionAccessMode.UserOwnedData;
                if (!isOwnedAppPath)
                {
                    reason = $"Permission denied: '{trimmed}' targets private storage outside project-owned namespace '{AuthorizedStorageFixturePackagePrefix}'.";
                    return false;
                }
                reason = $"Authorized project-owned app storage path '{trimmed}'.";
                return true;
            }

            if (writeRequested &&
                (trimmed.StartsWith("/system", StringComparison.OrdinalIgnoreCase) ||
                 trimmed.StartsWith("/vendor", StringComparison.OrdinalIgnoreCase) ||
                 trimmed.StartsWith("/product", StringComparison.OrdinalIgnoreCase)))
            {
                classifiedMode = PartitionAccessMode.ReadOnlyImmutable;
                reason = $"Permission denied: write/destructive access to immutable Android partition '{trimmed}' is prohibited.";
                return false;
            }

            if (trimmed.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            {
                classifiedMode = PartitionAccessMode.UserOwnedData;
                reason = "Permission denied: target path contains invalid characters.";
                return false;
            }

            string fullTarget = Path.GetFullPath(trimmed);
            if (!string.IsNullOrWhiteSpace(immutableSystemImageRoot))
            {
                string fullSysRoot = Path.GetFullPath(immutableSystemImageRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (fullTarget.StartsWith(fullSysRoot, StringComparison.OrdinalIgnoreCase))
                {
                    classifiedMode = PartitionAccessMode.ReadOnlyImmutable;
                    if (writeRequested)
                    {
                        reason = $"Permission denied: immutable system image artifact '{fullTarget}' cannot be modified.";
                        return false;
                    }
                    reason = $"Read-only inspection allowed on immutable system image artifact '{fullTarget}'.";
                    return true;
                }
            }

            if (!string.IsNullOrWhiteSpace(writableProjectRoot))
            {
                string fullProjRoot = Path.GetFullPath(writableProjectRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (fullTarget.StartsWith(fullProjRoot, StringComparison.OrdinalIgnoreCase))
                {
                    classifiedMode = PartitionAccessMode.TemporaryTestArtifact;
                    reason = $"Authorized project-owned storage path '{fullTarget}'.";
                    return true;
                }
            }

            classifiedMode = PartitionAccessMode.UserOwnedData;
            if (writeRequested)
            {
                reason = $"Permission denied: write target '{fullTarget}' is outside authorized project-owned storage boundary.";
                return false;
            }
            reason = $"Read-only reference to '{fullTarget}'.";
            return true;
        }

        /// <summary>
        /// Inspects binary filesystem magic header using a bounded ArrayPool 4,128-byte read.
        /// Never infers Guest filesystem type solely from filename extension and never loads entire images into RAM.
        /// </summary>
        public static (GuestFilesystemFormat Format, string Evidence) DetectFilesystemFormatFromHeader(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath) || filePath.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || !File.Exists(filePath))
                return (GuestFilesystemFormat.Unknown, "File missing or invalid path.");

            long len = new FileInfo(filePath).Length;
            if (len == 0)
                return (GuestFilesystemFormat.Unsupported, "Artifact is 0 bytes (corrupted/empty).");

            byte[] rent = ArrayPool<byte>.Shared.Rent(HeaderProbeBytes);
            try
            {
                int read;
                try
                {
                    using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, FileOptions.SequentialScan);
                    read = fs.Read(rent, 0, HeaderProbeBytes);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return (GuestFilesystemFormat.Unknown, $"I/O header read error: {ex.Message}");
                }

                ReadOnlySpan<byte> h = rent.AsSpan(0, read);

                // 1. QCOW2 virtual block overlay: "QFI\xFB"
                if (read >= 32 && h[0] == 0x51 && h[1] == 0x46 && h[2] == 0x49 && h[3] == 0xFB)
                {
                    int ver = (int)BinaryPrimitives.ReadUInt32BigEndian(h.Slice(4, 4));
                    return ver is 2 or 3
                        ? (GuestFilesystemFormat.Qcow2Overlay, $"QCOW2 v{ver} virtual block overlay (inner guest filesystem not mounted).")
                        : (GuestFilesystemFormat.Unsupported, $"Unsupported QCOW2 version {ver}.");
                }

                // 2. Android Sparse Image: 0xED26FF3A LE
                if (read >= 28 && h[0] == 0x3A && h[1] == 0xFF && h[2] == 0x26 && h[3] == 0xED)
                    return (GuestFilesystemFormat.AndroidSparseContainer, "Android Sparse image header (0xED26FF3A).");

                // 3. Reject unsupported host VM disk formats by binary signature (VMDK "KDMV", VHDX "vhdxfile", NTFS "NTFS    ")
                if (read >= 8)
                {
                    if (h[0] == (byte)'K' && h[1] == (byte)'D' && h[2] == (byte)'M' && h[3] == (byte)'V')
                        return (GuestFilesystemFormat.Unsupported, "Unsupported VMDK disk container signature.");
                    if (h[0] == (byte)'v' && h[1] == (byte)'h' && h[2] == (byte)'d' && h[3] == (byte)'x' && h[4] == (byte)'f')
                        return (GuestFilesystemFormat.Unsupported, "Unsupported VHDX disk container signature.");
                    if (h[3] == (byte)'N' && h[4] == (byte)'T' && h[5] == (byte)'F' && h[6] == (byte)'S')
                        return (GuestFilesystemFormat.Unsupported, "Unsupported NTFS filesystem signature (not an Android Guest filesystem).");
                }

                // 4. GPT Partitioned Android System/Super Disk: "EFI PART" at offset 512 (0x200)
                if (read >= 520 &&
                    h[512] == (byte)'E' && h[513] == (byte)'F' && h[514] == (byte)'I' && h[515] == (byte)' ' &&
                    h[516] == (byte)'P' && h[517] == (byte)'A' && h[518] == (byte)'R' && h[519] == (byte)'T')
                {
                    return (GuestFilesystemFormat.GptAndroidDynamicDisk, "GUID Partition Table (EFI PART at 0x200) wrapping Android block partitions.");
                }

                // 5. EROFS superblock at offset 1024 (0x400): 0xE0F5E1E2 LE -> E2 E1 F5 E0
                if (read >= 1028 && h[1024] == 0xE2 && h[1025] == 0xE1 && h[1026] == 0xF5 && h[1027] == 0xE0)
                    return (GuestFilesystemFormat.Erofs, "EROFS read-only filesystem superblock (0xE0F5E1E2 at 0x400).");

                // 6. F2FS superblock at offset 1024 (0x400): 0xF2F52010 LE -> 10 20 F5 F2
                if (read >= 1028 && h[1024] == 0x10 && h[1025] == 0x20 && h[1026] == 0xF5 && h[1027] == 0xF2)
                    return (GuestFilesystemFormat.F2fs, "F2FS filesystem superblock (0xF2F52010 at 0x400).");

                // 7. EXT2/EXT3/EXT4 superblock magic at offset 1080 (0x438): 0xEF53 LE -> 53 EF
                if (read >= 1124 && h[1080] == 0x53 && h[1081] == 0xEF)
                {
                    uint featureIncompat = BinaryPrimitives.ReadUInt32LittleEndian(h.Slice(1120, 4));
                    // EXT4_FEATURE_INCOMPAT_EXTENTS (0x40) | 64BIT (0x80) | FLEX_BG (0x200)
                    bool isExt4 = (featureIncompat & 0x02C0u) != 0;
                    return isExt4
                        ? (GuestFilesystemFormat.Ext4, $"EXT4 superblock verified (0xEF53 at 0x438, incompat=0x{featureIncompat:X}).")
                        : (GuestFilesystemFormat.Ext2OrExt3, $"EXT2/EXT3 superblock verified (0xEF53 at 0x438, incompat=0x{featureIncompat:X}).");
                }

                // 8. Android liblp dynamic super partition metadata at offset 4096 (0x1000): 0x414C5030 or 0x616C4467
                if (read >= 4100)
                {
                    uint lpMagic = BinaryPrimitives.ReadUInt32LittleEndian(h.Slice(4096, 4));
                    if (lpMagic is 0x414C5030u or 0x616C4467u)
                        return (GuestFilesystemFormat.GptAndroidDynamicDisk, $"Android Dynamic Partition (liblp) metadata signature 0x{lpMagic:X8} at 0x1000.");
                }

                // 9. Ramdisk archives: Gzip (1F 8B), LZ4 Legacy (02 21 4C 18) / Frame (04 22 4D 18), CPIO ("070701")
                if (read >= 6)
                {
                    if (h[0] == 0x1F && h[1] == 0x8B)
                        return (GuestFilesystemFormat.RamdiskArchive, "Gzip-compressed Android ramdisk archive (0x1F8B).");
                    if ((h[0] == 0x02 && h[1] == 0x21 && h[2] == 0x4C && h[3] == 0x18) ||
                        (h[0] == 0x04 && h[1] == 0x22 && h[2] == 0x4D && h[3] == 0x18))
                        return (GuestFilesystemFormat.RamdiskArchive, "LZ4-compressed Android ramdisk archive.");
                    if (h[0] == (byte)'0' && h[1] == (byte)'7' && h[2] == (byte)'0' && h[3] == (byte)'7' && h[4] == (byte)'0' && h[5] == (byte)'1')
                        return (GuestFilesystemFormat.RamdiskArchive, "Uncompressed CPIO newc ramdisk archive.");
                }

                // 10. Zero-initialized unformatted block template (standard for official SDK userdata.img seed before first-boot mkfs)
                if (read >= 4096)
                {
                    bool allZero = true;
                    for (int i = 0; i < read; i++)
                    {
                        if (h[i] != 0) { allZero = false; break; }
                    }
                    if (allZero)
                        return (GuestFilesystemFormat.UnformattedZeroedTemplate, "Zero-initialized unformatted partition template (formatted by Android init on first boot).");
                }

                return (GuestFilesystemFormat.Unknown, "No recognized Android filesystem or disk partition magic signature in header.");
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rent);
            }
        }

        /// <summary>
        /// Validates the project-owned Android storage QA fixture source (read-only, bounded 64 KB read).
        /// </summary>
        public static StorageFixtureValidationResult ValidateStorageFixtureSource(string fixtureJavaPath)
        {
            var errors = new List<string>();
            if (string.IsNullOrWhiteSpace(fixtureJavaPath) ||
                fixtureJavaPath.IndexOfAny(Path.GetInvalidPathChars()) >= 0 ||
                !File.Exists(fixtureJavaPath))
            {
                return new StorageFixtureValidationResult(
                    false, null, false, false, false, 0,
                    $"Storage QA fixture source not found: '{fixtureJavaPath}'.",
                    new[] { "Storage QA fixture source file is missing." });
            }

            var fi = new FileInfo(fixtureJavaPath);
            if (fi.Length == 0 || fi.Length > MaxFixtureSourceBytes)
            {
                return new StorageFixtureValidationResult(
                    false, null, false, false, false, 0,
                    $"Storage fixture size ({fi.Length} B) out of safe bounds (1..{MaxFixtureSourceBytes} B).",
                    new[] { "Storage fixture file is empty or exceeds size limit." });
            }

            string content = File.ReadAllText(fixtureJavaPath);
            var pkgMatch = JavaPackageRegex.Match(content);
            string? pkg = pkgMatch.Success ? pkgMatch.Groups["pkg"].Value : null;
            bool authorizedNs = !string.IsNullOrWhiteSpace(pkg) &&
                                pkg.StartsWith(AuthorizedStorageFixturePackagePrefix, StringComparison.Ordinal);
            if (!authorizedNs)
                errors.Add($"Fixture package '{pkg ?? "(none)"}' must reside under '{AuthorizedStorageFixturePackagePrefix}'.");

            long maxFileBytes = TryEvalSimpleProductBytes(MaxFileCapRegex.Match(content));
            bool boundedCaps = maxFileBytes is > 0 and <= MaxSafeFixtureFileBytes;
            if (!boundedCaps)
                errors.Add($"Fixture MAX_TEST_FILE_BYTES ({maxFileBytes} B) must be within (0..{MaxSafeFixtureFileBytes} B].");

            bool appScoped = content.Contains("getFilesDir()", StringComparison.Ordinal) &&
                             !content.Contains("/system/", StringComparison.Ordinal);
            if (!appScoped)
                errors.Add("Fixture must operate strictly inside app-scoped getFilesDir() without destructive system partition paths.");

            bool hasCleanup = content.Contains("cleanupAllTestFiles", StringComparison.Ordinal) &&
                              content.Contains("onDestroy", StringComparison.Ordinal);
            if (!hasCleanup)
                errors.Add("Fixture must implement deterministic cleanupAllTestFiles() and onDestroy() cleanup.");

            bool valid = errors.Count == 0;
            return new StorageFixtureValidationResult(
                IsValid: valid,
                PackageName: pkg,
                EnforcesBoundedSizeCaps: boundedCaps,
                EnforcesAppScopedStorage: appScoped,
                ImplementsDeterministicCleanup: hasCleanup,
                DeclaredMaxFileBytes: maxFileBytes,
                Evidence: valid
                    ? $"Validated bounded storage fixture '{pkg}' (max file cap {maxFileBytes / (1024 * 1024)} MB, app-scoped getFilesDir())."
                    : $"Storage fixture validation failed: {string.Join("; ", errors)}",
                Errors: errors.AsReadOnly());
        }

        /// <summary>
        /// Evaluates partition artifacts, binary filesystem signatures, integrity, provenance, and Host/Guest
        /// storage accounting for an official Android system image directory (read-only, single-flight cached).
        /// </summary>
        public async Task<GuestFilesystemCompatibilityReport> EvaluateSystemImageAsync(
            string systemImageDir,
            VirtualStorageVerificationMode mode = VirtualStorageVerificationMode.MetadataOnly,
            string? expectedSystemImgSha256 = null,
            string? storageFixtureJavaPath = null,
            bool isBackgroundOperation = false,
            bool forceRefresh = false,
            long? overrideFreeDiskBytesForTesting = null,
            long? overrideTotalDiskBytesForTesting = null,
            CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ct.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(systemImageDir) || systemImageDir.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
                throw new ArgumentException("Invalid system image directory path.", nameof(systemImageDir));

            var sw = Stopwatch.StartNew();
            bool lowMemory = IsHostUnderMemoryPressure();
            var now = DateTimeOffset.UtcNow;

            if (isBackgroundOperation &&
                lowMemory &&
                _storageManager.Policy.DeferBackgroundStorageOnHighMemoryPressure)
            {
                sw.Stop();
                return new GuestFilesystemCompatibilityReport(
                    SystemImagePath: systemImageDir,
                    OverallStaticStatus: KernelVerificationStatus.NotTested,
                    RuntimeVerificationState: DeviceCapabilityState.NotTested,
                    ImageProvenance: ImageProvenanceStatus.UnverifiedImage,
                    IsApprovedCleanBaseline: false,
                    OwnershipBoundaryEnforced: true,
                    PrimaryErrorCategory: FilesystemErrorCategory.RuntimeVerificationUnavailable,
                    Partitions: Array.Empty<PartitionArtifactReport>(),
                    StorageAccounting: BuildAccountingSnapshot(0, 0, now),
                    HostStorageAdmission: null,
                    FixtureValidation: null,
                    LowMemoryBackpressureActive: true,
                    BackgroundWorkDeferred: true,
                    Warnings: new[] { "Background filesystem compatibility verification deferred due to high host memory pressure." },
                    Errors: Array.Empty<string>(),
                    VerifiedAtUtc: now,
                    VerificationDurationMs: sw.ElapsedMilliseconds);
            }

            string normalizedDir = Path.GetFullPath(systemImageDir);
            string cacheKey = $"{normalizedDir}|{mode}|{expectedSystemImgSha256 ?? ""}|{storageFixtureJavaPath ?? ""}";
            if (!forceRefresh && !overrideFreeDiskBytesForTesting.HasValue && _cache.TryGetValue(cacheKey, out var fastCached))
            {
                string fastVer = BuildVersionKey(normalizedDir, storageFixtureJavaPath);
                if (string.Equals(fastCached.VersionKey, fastVer, StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref _cacheHits);
                    return fastCached.Report;
                }
            }

            await _singleFlightGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                ct.ThrowIfCancellationRequested();

                string versionKey = BuildVersionKey(normalizedDir, storageFixtureJavaPath);
                if (!forceRefresh && !overrideFreeDiskBytesForTesting.HasValue &&
                    _cache.TryGetValue(cacheKey, out var cached) &&
                    string.Equals(cached.VersionKey, versionKey, StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref _cacheHits);
                    return cached.Report;
                }

                Interlocked.Increment(ref _inspectionsExecuted);
                var report = await ExecuteEvaluationCoreAsync(
                    normalizedDir,
                    mode,
                    expectedSystemImgSha256,
                    storageFixtureJavaPath,
                    lowMemory,
                    forceRefresh,
                    overrideFreeDiskBytesForTesting,
                    overrideTotalDiskBytesForTesting,
                    ct).ConfigureAwait(false);

                if (!overrideFreeDiskBytesForTesting.HasValue)
                {
                    if (_cache.Count >= MaxCacheEntries)
                        _cache.Clear();
                    _cache[cacheKey] = (versionKey, report);
                }
                return report;
            }
            finally
            {
                _singleFlightGate.Release();
            }
        }

        public async Task<IReadOnlyList<GuestFilesystemCompatibilityReport>> EvaluateAllInstalledSystemImagesAsync(
            VirtualStorageVerificationMode mode = VirtualStorageVerificationMode.MetadataOnly,
            string? storageFixtureJavaPath = null,
            bool forceRefresh = false,
            CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ct.ThrowIfCancellationRequested();

            var sdkCaps = await _sdkDiscovery.DiscoverAsync(forceRefresh: false, ct: ct).ConfigureAwait(false);
            var list = new List<GuestFilesystemCompatibilityReport>(sdkCaps.InstalledSystemImages.Count);
            foreach (var img in sdkCaps.InstalledSystemImages)
            {
                ct.ThrowIfCancellationRequested();
                var rep = await EvaluateSystemImageAsync(img.InstallPath, mode, storageFixtureJavaPath: storageFixtureJavaPath, forceRefresh: forceRefresh, ct: ct).ConfigureAwait(false);
                list.Add(rep);
            }
            return list.AsReadOnly();
        }

        private async Task<GuestFilesystemCompatibilityReport> ExecuteEvaluationCoreAsync(
            string systemImageDir,
            VirtualStorageVerificationMode mode,
            string? expectedSystemImgSha256,
            string? storageFixtureJavaPath,
            bool lowMemory,
            bool forceRefresh,
            long? overrideFreeDiskBytes,
            long? overrideTotalDiskBytes,
            CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();
            var warnings = new List<string>();
            var errors = new List<string>();
            var now = DateTimeOffset.UtcNow;

            if (!Directory.Exists(systemImageDir))
            {
                sw.Stop();
                errors.Add($"System image directory does not exist: '{systemImageDir}'.");
                return new GuestFilesystemCompatibilityReport(
                    SystemImagePath: systemImageDir,
                    OverallStaticStatus: KernelVerificationStatus.Invalid,
                    RuntimeVerificationState: DeviceCapabilityState.NotTested,
                    ImageProvenance: ImageProvenanceStatus.UnverifiedImage,
                    IsApprovedCleanBaseline: false,
                    OwnershipBoundaryEnforced: true,
                    PrimaryErrorCategory: FilesystemErrorCategory.MissingPartitionArtifact,
                    Partitions: Array.Empty<PartitionArtifactReport>(),
                    StorageAccounting: BuildAccountingSnapshot(0, 0, now),
                    HostStorageAdmission: null,
                    FixtureValidation: null,
                    LowMemoryBackpressureActive: lowMemory,
                    BackgroundWorkDeferred: false,
                    Warnings: warnings.AsReadOnly(),
                    Errors: errors.AsReadOnly(),
                    VerifiedAtUtc: now,
                    VerificationDurationMs: sw.ElapsedMilliseconds);
            }

            // 1. Reuse L3.2 provenance & kernel verification (zero duplicate provenance scans)
            var drvRep = await _driverCompatibility.EvaluateSystemImageAsync(systemImageDir, forceRefresh: forceRefresh, ct: ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            var provenance = drvRep.ProvenanceStatus;
            bool isCleanBaseline = drvRep.IsApprovedCleanBaseline;

            // 2. Inspect partition artifacts (reusing L2 VirtualStorageService + bounded binary magic detection)
            var partitions = new List<PartitionArtifactReport>(SystemImagePartitions.Length);
            long totalLogicalBytes = 0;
            long totalPhysicalBytes = 0;
            bool missingRequired = false;
            bool unsupportedFs = false;
            bool integrityMismatch = false;
            bool ioError = false;

            foreach (var (fileName, role, required) in SystemImagePartitions)
            {
                ct.ThrowIfCancellationRequested();
                string fullPath = Path.Combine(systemImageDir, fileName);

                // Reuse L2 VirtualStorageService metadata inspection (container format + Win32 physical size)
                var diskInfo = VirtualStorageService.InspectDiskArtifactMetadata(fullPath, isReadOnlySharedBase: true);
                if (!diskInfo.Exists)
                {
                    if (required)
                    {
                        missingRequired = true;
                        errors.Add($"Required partition artifact '{fileName}' is missing.");
                        partitions.Add(new PartitionArtifactReport(
                            role, fileName, fullPath, PartitionAccessMode.ReadOnlyImmutable,
                            GuestFilesystemFormat.Unknown, VirtualDiskFormat.Unknown,
                            PartitionIntegrityStatus.MissingArtifact, false, 0, 0, null,
                            DeviceCapabilityState.NotTested, $"Missing required partition artifact '{fileName}'."));
                    }
                    continue;
                }

                totalLogicalBytes += diskInfo.LogicalSizeBytes;
                totalPhysicalBytes += diskInfo.PhysicalSizeBytes;

                var (fsFormat, fsEvidence) = DetectFilesystemFormatFromHeader(fullPath);
                if (fsEvidence.StartsWith("I/O header read error", StringComparison.Ordinal))
                    ioError = true;

                string? sha256 = null;
                if (mode == VirtualStorageVerificationMode.FullIntegrity ||
                    (role == PartitionRole.System && !string.IsNullOrWhiteSpace(expectedSystemImgSha256)))
                {
                    try
                    {
                        sha256 = await _storageManager.ComputeFileSha256Async(fullPath, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        ioError = true;
                        errors.Add($"Streaming SHA-256 I/O error on '{fileName}': {ex.Message}");
                    }
                }

                PartitionIntegrityStatus integrity;
                if (fsFormat == GuestFilesystemFormat.Unsupported || diskInfo.Format == VirtualDiskFormat.Unsupported)
                {
                    unsupportedFs = true;
                    integrity = PartitionIntegrityStatus.IncompatibleArtifact;
                    errors.Add($"Partition '{fileName}' has unsupported or corrupted format: {fsEvidence}");
                }
                else if (fsFormat == GuestFilesystemFormat.UnformattedZeroedTemplate && role != PartitionRole.Userdata)
                {
                    integrity = PartitionIntegrityStatus.UnknownIntegrity;
                    warnings.Add($"Partition '{fileName}' is zero-initialized (expected formatted image for role {role}).");
                }
                else if (role == PartitionRole.System &&
                         !string.IsNullOrWhiteSpace(expectedSystemImgSha256) &&
                         sha256 is not null &&
                         !string.Equals(sha256, expectedSystemImgSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    integrityMismatch = true;
                    integrity = PartitionIntegrityStatus.IncompatibleArtifact;
                    errors.Add($"Partition '{fileName}' SHA-256 mismatch (expected={expectedSystemImgSha256}, actual={sha256}).");
                }
                else if (provenance == ImageProvenanceStatus.ModifiedOrUnknownProvenance)
                {
                    integrity = PartitionIntegrityStatus.ModifiedOrUnknownProvenance;
                }
                else if (sha256 is not null && fsFormat != GuestFilesystemFormat.Unknown)
                {
                    integrity = PartitionIntegrityStatus.VerifiedIntegrity;
                }
                else if (fsFormat != GuestFilesystemFormat.Unknown)
                {
                    integrity = PartitionIntegrityStatus.ValidMetadata;
                }
                else
                {
                    integrity = PartitionIntegrityStatus.UnknownIntegrity;
                    warnings.Add($"Partition '{fileName}' header format could not be classified ({fsEvidence}).");
                }

                partitions.Add(new PartitionArtifactReport(
                    Role: role,
                    RelativeName: fileName,
                    FullPath: fullPath,
                    AccessMode: PartitionAccessMode.ReadOnlyImmutable,
                    DetectedFormat: fsFormat,
                    ContainerFormat: diskInfo.Format,
                    IntegrityStatus: integrity,
                    Exists: true,
                    LogicalSizeBytes: diskInfo.LogicalSizeBytes,
                    PhysicalSizeBytes: diskInfo.PhysicalSizeBytes,
                    Sha256: sha256,
                    RuntimeMountState: DeviceCapabilityState.NotTested,
                    Evidence: fsEvidence));
            }

            // 3. Host storage admission (reusing L1 SnapshotIntegrityManager — never inferred as Guest free space!)
            string admissionDir = _hostController?.DefaultStorageDirectory ?? systemImageDir;
            var hostStorageAdmission = _storageManager.EvaluateStorageAdmission(
                admissionDir,
                additionalRequiredBytes: 0,
                overrideFreeBytesForTesting: overrideFreeDiskBytes,
                overrideTotalBytesForTesting: overrideTotalDiskBytes);
            bool insufficientStorage = hostStorageAdmission.Decision != StorageAdmissionDecision.Approved;
            if (insufficientStorage)
                errors.Add($"Host storage admission rejected: {hostStorageAdmission.Reason}");

            // 4. Optional project-owned Android storage fixture validation
            StorageFixtureValidationResult? fixtureRes = null;
            if (!string.IsNullOrWhiteSpace(storageFixtureJavaPath))
            {
                fixtureRes = ValidateStorageFixtureSource(storageFixtureJavaPath);
                if (!fixtureRes.IsValid)
                    errors.AddRange(fixtureRes.Errors);
            }

            // 5. Provenance warnings
            if (provenance == ImageProvenanceStatus.ModifiedOrUnknownProvenance)
                warnings.Add("System image provenance is ModifiedOrUnknown; excluded from clean filesystem QA baseline.");
            else if (provenance == ImageProvenanceStatus.UnverifiedImage)
                warnings.Add("System image provenance is Unverified (missing official SDK metadata files).");

            warnings.Add("Guest filesystem mount state, Guest free space, and App storage usage remain NotTested/Unavailable until Android Guest boots.");

            // 6. Primary error & overall static status
            FilesystemErrorCategory primaryCategory;
            KernelVerificationStatus overallStatic;

            if (missingRequired)
            {
                primaryCategory = FilesystemErrorCategory.MissingPartitionArtifact;
                overallStatic = KernelVerificationStatus.Invalid;
            }
            else if (integrityMismatch)
            {
                primaryCategory = FilesystemErrorCategory.IntegrityMismatch;
                overallStatic = KernelVerificationStatus.Invalid;
            }
            else if (ioError)
            {
                primaryCategory = FilesystemErrorCategory.IoError;
                overallStatic = KernelVerificationStatus.Invalid;
            }
            else if (unsupportedFs)
            {
                primaryCategory = FilesystemErrorCategory.UnsupportedFilesystemFormat;
                overallStatic = KernelVerificationStatus.Unsupported;
            }
            else if (insufficientStorage)
            {
                primaryCategory = FilesystemErrorCategory.InsufficientStorage;
                overallStatic = KernelVerificationStatus.Invalid;
            }
            else if (fixtureRes is { IsValid: false })
            {
                primaryCategory = FilesystemErrorCategory.PermissionFailure;
                overallStatic = KernelVerificationStatus.Invalid;
            }
            else if (provenance != ImageProvenanceStatus.VerifiedOfficialImage)
            {
                primaryCategory = FilesystemErrorCategory.UnverifiedProvenance;
                overallStatic = partitions.Any(p => p.IntegrityStatus == PartitionIntegrityStatus.UnknownIntegrity)
                    ? KernelVerificationStatus.Unknown
                    : KernelVerificationStatus.Valid;
            }
            else if (partitions.Any(p => p.IntegrityStatus == PartitionIntegrityStatus.UnknownIntegrity))
            {
                primaryCategory = FilesystemErrorCategory.RuntimeVerificationUnavailable;
                overallStatic = KernelVerificationStatus.Unknown;
            }
            else
            {
                primaryCategory = FilesystemErrorCategory.RuntimeVerificationUnavailable;
                overallStatic = KernelVerificationStatus.Valid;
            }

            sw.Stop();
            return new GuestFilesystemCompatibilityReport(
                SystemImagePath: systemImageDir,
                OverallStaticStatus: overallStatic,
                RuntimeVerificationState: DeviceCapabilityState.NotTested,
                ImageProvenance: provenance,
                IsApprovedCleanBaseline: isCleanBaseline && overallStatic == KernelVerificationStatus.Valid,
                OwnershipBoundaryEnforced: fixtureRes?.IsValid ?? true,
                PrimaryErrorCategory: primaryCategory,
                Partitions: partitions.AsReadOnly(),
                StorageAccounting: BuildAccountingSnapshot(totalPhysicalBytes, totalLogicalBytes, now),
                HostStorageAdmission: hostStorageAdmission,
                FixtureValidation: fixtureRes,
                LowMemoryBackpressureActive: lowMemory,
                BackgroundWorkDeferred: false,
                Warnings: warnings.Distinct(StringComparer.Ordinal).ToList().AsReadOnly(),
                Errors: errors.Distinct(StringComparer.Ordinal).ToList().AsReadOnly(),
                VerifiedAtUtc: now,
                VerificationDurationMs: sw.ElapsedMilliseconds);
        }

        private static GuestStorageAccountingSnapshot BuildAccountingSnapshot(
            long hostPhysicalBytes,
            long virtualLogicalBytes,
            DateTimeOffset ts)
        {
            return new GuestStorageAccountingSnapshot(
                HostPhysicalDiskUsage: new ScopedMemoryMetric(
                    "HostPhysicalDiskUsage",
                    hostPhysicalBytes,
                    MemoryMetricUnit.Bytes,
                    TelemetryScope.Host,
                    MetricAvailability.Available,
                    "Win32.GetCompressedFileSizeW",
                    ts,
                    "Actual NTFS allocated bytes for inspected partition images."),
                VirtualDiskLogicalCapacity: new ScopedMemoryMetric(
                    "VirtualDiskLogicalCapacity",
                    virtualLogicalBytes,
                    MemoryMetricUnit.Bytes,
                    TelemetryScope.VirtualizationEngine,
                    MetricAvailability.Available,
                    "FileInfo.Length(PartitionImages)",
                    ts,
                    "Logical size of virtual partition images (NOT Guest mounted capacity)."),
                GuestFilesystemCapacity: new ScopedMemoryMetric(
                    "GuestFilesystemCapacity",
                    null,
                    MemoryMetricUnit.Bytes,
                    TelemetryScope.AndroidGuest,
                    MetricAvailability.Unavailable,
                    "AndroidGuest:statvfs",
                    ts,
                    "NOT MEASURED: Live Android Guest is not running."),
                GuestAvailableSpace: new ScopedMemoryMetric(
                    "GuestAvailableSpace",
                    null,
                    MemoryMetricUnit.Bytes,
                    TelemetryScope.AndroidGuest,
                    MetricAvailability.Unavailable,
                    "AndroidGuest:statvfs(f_bavail)",
                    ts,
                    "NOT MEASURED: Never inferred from Windows Host drive free space."),
                ApplicationStorageUsage: new ScopedMemoryMetric(
                    "ApplicationStorageUsage",
                    null,
                    MemoryMetricUnit.Bytes,
                    TelemetryScope.AndroidApplication,
                    MetricAvailability.Unavailable,
                    "AndroidApp:StorageStatsManager",
                    ts,
                    "NOT MEASURED: Storage QA fixture has not run inside live Guest."),
                LiveGuestStorageMetricsAvailable: false,
                CapturedAtUtc: ts);
        }

        private static long TryEvalSimpleProductBytes(Match match)
        {
            if (!match.Success) return 0;
            string expr = match.Groups["val"].Value.Replace("_", string.Empty).Trim();
            long result = 1;
            foreach (string part in expr.Split('*', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!long.TryParse(part, out long factor) || factor <= 0)
                    return 0;
                result = checked(result * factor);
            }
            return result;
        }

        private static string BuildVersionKey(string dir, string? fixturePath)
        {
            string sys = Path.Combine(dir, "system.img");
            string ram = Path.Combine(dir, "ramdisk.img");
            long sysTicks = File.Exists(sys) ? File.GetLastWriteTimeUtc(sys).Ticks : 0;
            long ramTicks = File.Exists(ram) ? File.GetLastWriteTimeUtc(ram).Ticks : 0;
            long fixTicks = !string.IsNullOrWhiteSpace(fixturePath) && File.Exists(fixturePath) ? File.GetLastWriteTimeUtc(fixturePath).Ticks : 0;
            return $"{sysTicks}|{ramTicks}|{fixTicks}";
        }

        private bool IsHostUnderMemoryPressure()
        {
            if (_hostController is null) return false;
            var snap = _hostController.GetStatusSnapshot();
            if (snap.LastResourceAdmission is null) return false;
            return snap.LastResourceAdmission.Admission == AdmissionDecision.Rejected ||
                   snap.LastResourceAdmission.MemoryPressure is MemoryPressureLevel.High or MemoryPressureLevel.Critical;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _singleFlightGate.Dispose();
        }
    }
}
