using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AndroidSyncControl.Infrastructure.Host.Storage
{
    public enum SnapshotVerificationMode
    {
        FastMetadata = 0,
        FullChecksum = 1,
    }

    public enum DiskPressureLevel
    {
        Unknown = 0,
        Normal = 1,
        Moderate = 2,
        High = 3,
        Critical = 4,
    }

    public enum StorageAdmissionDecision
    {
        Approved = 0,
        RejectedInsufficientSpace = 1,
        RejectedQuotaExceeded = 2,
        RejectedVolumeUnavailable = 3,
    }

    public sealed record StoragePolicyConfig
    {
        public long MinDiskReserveBytes { get; init; } = 4L * 1024 * 1024 * 1024;
        public long InstanceDiskQuotaBytes { get; init; } = 16L * 1024 * 1024 * 1024;
        public int StreamingBufferBytes { get; init; } = 64 * 1024;
        public int MaxSnapshotRetentionCount { get; init; } = 5;
        public double DiskModerateFreePercent { get; init; } = 20.0;
        public double DiskHighFreePercent { get; init; } = 10.0;
        public double DiskCriticalFreePercent { get; init; } = 5.0;
        public int MaxConcurrentStorageValidations { get; init; } = 2;
        public bool DeferBackgroundStorageOnHighMemoryPressure { get; init; } = true;

        public void Validate()
        {
            if (MinDiskReserveBytes < 0)
                throw new ArgumentOutOfRangeException(nameof(MinDiskReserveBytes));
            if (InstanceDiskQuotaBytes < 64L * 1024 * 1024)
                throw new ArgumentOutOfRangeException(nameof(InstanceDiskQuotaBytes), "Quota must be >= 64 MB.");
            if (StreamingBufferBytes < 4096 || StreamingBufferBytes > 4 * 1024 * 1024)
                throw new ArgumentOutOfRangeException(nameof(StreamingBufferBytes), "Buffer must be in [4 KB, 4 MB].");
            if (MaxSnapshotRetentionCount < 1)
                throw new ArgumentOutOfRangeException(nameof(MaxSnapshotRetentionCount), "Must retain at least 1 snapshot.");
            if (!(DiskCriticalFreePercent < DiskHighFreePercent && DiskHighFreePercent < DiskModerateFreePercent && DiskModerateFreePercent <= 100.0))
                throw new ArgumentOutOfRangeException(nameof(DiskModerateFreePercent), "Free-percent thresholds must satisfy Critical < High < Moderate <= 100.");
            if (MaxConcurrentStorageValidations is < 1 or > 16)
                throw new ArgumentOutOfRangeException(nameof(MaxConcurrentStorageValidations), "MaxConcurrentStorageValidations must be between 1 and 16.");
        }
    }

    public sealed record SnapshotArtifactEntry(
        string RelativePath,
        long SizeBytes,
        string Sha256,
        DateTimeOffset LastWriteUtc);

    public sealed record SnapshotManifest(
        string SnapshotName,
        string EmulatorVersion,
        string SystemImage,
        string ConfigSha256,
        long SizeBytes,
        DateTimeOffset CreatedAtUtc,
        int FormatVersion = 2,
        IReadOnlyList<SnapshotArtifactEntry>? Artifacts = null);

    public sealed record SnapshotValidationResult(
        bool IsValid,
        string Reason,
        bool RecommendCleanBoot = false);

    public sealed record StorageAdmissionReport(
        StorageAdmissionDecision Decision,
        DiskPressureLevel Pressure,
        string VolumeRoot,
        long VolumeTotalBytes,
        long VolumeFreeBytes,
        long InstanceUsageBytes,
        long SnapshotUsageBytes,
        long TempUsageBytes,
        string Reason);

    public sealed record CleanupReport(
        int DeletedCount,
        int SkippedLockedOrProtectedCount,
        long FreedBytes);

    /// <summary>
    /// L1.6 — Storage, Snapshot Integrity &amp; Data Lifecycle Manager.
    /// Provides bounded-memory streaming SHA-256, atomic writes, Fast/Full snapshot verification,
    /// volume-aware storage admission control, and safe idempotent cleanup.
    /// </summary>
    public sealed class SnapshotIntegrityManager
    {
        public const string ManifestFileName = "snapshot.manifest.json";

        private static readonly JsonSerializerOptions JsonOpts = new()
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true,
        };

        private readonly StoragePolicyConfig _policy;
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _pathLocks = new(StringComparer.OrdinalIgnoreCase);

        public StoragePolicyConfig Policy => _policy;

        public SnapshotIntegrityManager(StoragePolicyConfig? policy = null)
        {
            _policy = policy ?? new StoragePolicyConfig();
            _policy.Validate();
        }

        private SemaphoreSlim GetPathLock(string path)
            => _pathLocks.GetOrAdd(Path.GetFullPath(path), _ => new SemaphoreSlim(1, 1));

        public static void WriteAllTextAtomic(string targetPath, string content)
        {
            string fullPath = Path.GetFullPath(targetPath);
            string dir = Path.GetDirectoryName(fullPath)
                ?? throw new ArgumentException($"Cannot resolve directory for '{targetPath}'.", nameof(targetPath));
            Directory.CreateDirectory(dir);

            string tempPath = Path.Combine(dir, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
            try
            {
                using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                using (var sw = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
                {
                    sw.Write(content);
                    sw.Flush();
                    fs.Flush(flushToDisk: true);
                }
                File.Move(tempPath, fullPath, overwrite: true);
            }
            catch
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch (IOException) { }
                throw;
            }
        }

        public static string ComputeFileSha256(string path, int bufferBytes = 64 * 1024)
        {
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferBytes, FileOptions.SequentialScan);
            byte[] buffer = ArrayPool<byte>.Shared.Rent(bufferBytes);
            try
            {
                int read;
                while ((read = fs.Read(buffer, 0, bufferBytes)) > 0)
                {
                    hasher.AppendData(buffer, 0, read);
                }
                return Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        public async Task<string> ComputeFileSha256Async(string path, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            int chunkSize = _policy.StreamingBufferBytes;
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using var fs = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                chunkSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            byte[] buffer = ArrayPool<byte>.Shared.Rent(chunkSize);
            try
            {
                int read;
                while ((read = await fs.ReadAsync(buffer.AsMemory(0, chunkSize), ct).ConfigureAwait(false)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    hasher.AppendData(buffer, 0, read);
                }
                return Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        /// <summary>
        /// Returns actual physical bytes allocated on disk via Win32 GetCompressedFileSizeW
        /// (accurately reflects NTFS sparse / compressed / QCOW2 thin-provisioned allocations).
        /// Falls back to logical file length if unavailable.
        /// </summary>
        public static long GetPhysicalFileSizeBytes(string filePath)
        {
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    uint low = GetCompressedFileSizeW(filePath, out uint high);
                    if (low != 0xFFFFFFFFu || Marshal.GetLastWin32Error() == 0)
                        return ((long)high << 32) | low;
                }
                return new FileInfo(filePath).Length;
            }
            catch (IOException) { return 0; }
            catch (UnauthorizedAccessException) { return 0; }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        private static extern uint GetCompressedFileSizeW(string lpFileName, out uint lpFileSizeHigh);

        public static bool HasSufficientDiskQuota(string directoryPath, long requiredFreeBytes)
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(directoryPath));
            if (string.IsNullOrEmpty(root)) return false;
            try
            {
                var drive = new DriveInfo(root);
                return drive.IsReady && drive.AvailableFreeSpace >= requiredFreeBytes;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        // ── Snapshot Manifest Write & Validation ──────────────────────────────

        public SnapshotManifest WriteManifest(
            string snapshotDir,
            string emulatorVersion,
            string systemImage,
            string configIniPath)
            => WriteManifest(snapshotDir, Path.GetFileName(Path.TrimEndingDirectorySeparator(snapshotDir)), emulatorVersion, systemImage, configIniPath);

        public SnapshotManifest WriteManifest(
            string snapshotDir,
            string snapshotName,
            string emulatorVersion,
            string systemImage,
            string configIniPath)
            => WriteManifestAsync(snapshotDir, snapshotName, emulatorVersion, systemImage, configIniPath).GetAwaiter().GetResult();

        public async Task<SnapshotManifest> WriteManifestAsync(
            string snapshotDir,
            string snapshotName,
            string emulatorVersion,
            string systemImage,
            string configIniPath,
            CancellationToken ct = default)
        {
            var gate = GetPathLock(snapshotDir);
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                Directory.CreateDirectory(snapshotDir);
                string cfgHash = File.Exists(configIniPath)
                    ? await ComputeFileSha256Async(configIniPath, ct).ConfigureAwait(false)
                    : string.Empty;

                var artifacts = new List<SnapshotArtifactEntry>();
                long totalSize = 0;

                foreach (string file in Directory.EnumerateFiles(snapshotDir, "*", SearchOption.AllDirectories))
                {
                    ct.ThrowIfCancellationRequested();
                    string fileName = Path.GetFileName(file);
                    if (string.Equals(fileName, ManifestFileName, StringComparison.OrdinalIgnoreCase) ||
                        fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var fi = new FileInfo(file);
                    string rel = Path.GetRelativePath(snapshotDir, file).Replace('\\', '/');
                    string sha = await ComputeFileSha256Async(file, ct).ConfigureAwait(false);
                    artifacts.Add(new SnapshotArtifactEntry(rel, fi.Length, sha, fi.LastWriteTimeUtc));
                    totalSize += fi.Length;
                }

                var manifest = new SnapshotManifest(
                    SnapshotName: snapshotName,
                    EmulatorVersion: emulatorVersion,
                    SystemImage: systemImage,
                    ConfigSha256: cfgHash,
                    SizeBytes: totalSize,
                    CreatedAtUtc: DateTimeOffset.UtcNow,
                    FormatVersion: 2,
                    Artifacts: artifacts.ToArray());

                string json = JsonSerializer.Serialize(manifest, JsonOpts);
                WriteAllTextAtomic(Path.Combine(snapshotDir, ManifestFileName), json);
                return manifest;
            }
            finally
            {
                gate.Release();
            }
        }

        public SnapshotValidationResult ValidateManifest(
            string snapshotDir,
            string expectedEmulatorVersion,
            string expectedSystemImage,
            string currentConfigIniPath,
            SnapshotVerificationMode mode = SnapshotVerificationMode.FastMetadata)
            => ValidateManifestAsync(snapshotDir, expectedEmulatorVersion, expectedSystemImage, currentConfigIniPath, mode)
                .GetAwaiter().GetResult();

        public async Task<SnapshotValidationResult> ValidateManifestAsync(
            string snapshotDir,
            string expectedEmulatorVersion,
            string expectedSystemImage,
            string currentConfigIniPath,
            SnapshotVerificationMode mode = SnapshotVerificationMode.FullChecksum,
            CancellationToken ct = default)
        {
            var gate = GetPathLock(snapshotDir);
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ct.ThrowIfCancellationRequested();
                string manifestPath = Path.Combine(snapshotDir, ManifestFileName);
                if (!File.Exists(manifestPath))
                    return new SnapshotValidationResult(false, "Missing snapshot.manifest.json.", RecommendCleanBoot: true);

                SnapshotManifest? manifest;
                try
                {
                    string raw = await File.ReadAllTextAsync(manifestPath, ct).ConfigureAwait(false);
                    manifest = JsonSerializer.Deserialize<SnapshotManifest>(raw, JsonOpts);
                }
                catch (JsonException ex)
                {
                    return new SnapshotValidationResult(false, $"Corrupted snapshot manifest JSON: {ex.Message}", RecommendCleanBoot: true);
                }

                if (manifest is null)
                    return new SnapshotValidationResult(false, "Manifest deserialized to null.", RecommendCleanBoot: true);

                if (manifest.FormatVersion < 1)
                    return new SnapshotValidationResult(false, $"Unsupported snapshot format version: {manifest.FormatVersion}.", RecommendCleanBoot: true);

                if (!string.Equals(manifest.EmulatorVersion, expectedEmulatorVersion, StringComparison.OrdinalIgnoreCase))
                    return new SnapshotValidationResult(false, $"Emulator version mismatch ({manifest.EmulatorVersion} != {expectedEmulatorVersion}).", RecommendCleanBoot: true);

                if (!string.Equals(manifest.SystemImage, expectedSystemImage, StringComparison.OrdinalIgnoreCase))
                    return new SnapshotValidationResult(false, $"System image mismatch ({manifest.SystemImage} != {expectedSystemImage}).", RecommendCleanBoot: true);

                if (!string.IsNullOrEmpty(manifest.ConfigSha256))
                {
                    if (!File.Exists(currentConfigIniPath))
                        return new SnapshotValidationResult(false, "AVD config.ini missing; cannot verify snapshot compatibility.", RecommendCleanBoot: true);

                    string currentHash = await ComputeFileSha256Async(currentConfigIniPath, ct).ConfigureAwait(false);
                    if (!string.Equals(manifest.ConfigSha256, currentHash, StringComparison.OrdinalIgnoreCase))
                        return new SnapshotValidationResult(false, "AVD config.ini checksum changed; snapshot incompatible.", RecommendCleanBoot: true);
                }

                // Verify every discovered snapshot artifact (existence + size in FastMetadata, + streaming SHA-256 in FullChecksum)
                if (manifest.Artifacts is not null)
                {
                    foreach (var art in manifest.Artifacts)
                    {
                        ct.ThrowIfCancellationRequested();
                        string fullArtPath = Path.Combine(snapshotDir, art.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                        if (!File.Exists(fullArtPath))
                            return new SnapshotValidationResult(false, $"Missing snapshot artifact: '{art.RelativePath}'.", RecommendCleanBoot: true);

                        var fi = new FileInfo(fullArtPath);
                        if (fi.Length != art.SizeBytes)
                            return new SnapshotValidationResult(false, $"Artifact size mismatch for '{art.RelativePath}' ({fi.Length} != {art.SizeBytes}).", RecommendCleanBoot: true);

                        if (mode == SnapshotVerificationMode.FullChecksum && !string.IsNullOrEmpty(art.Sha256))
                        {
                            string actualSha = await ComputeFileSha256Async(fullArtPath, ct).ConfigureAwait(false);
                            if (!string.Equals(actualSha, art.Sha256, StringComparison.OrdinalIgnoreCase))
                                return new SnapshotValidationResult(false, $"Corrupted snapshot artifact checksum: '{art.RelativePath}'.", RecommendCleanBoot: true);
                        }
                    }
                }

                return new SnapshotValidationResult(true, $"Snapshot manifest verified ({mode}).", RecommendCleanBoot: false);
            }
            finally
            {
                gate.Release();
            }
        }

        // ── Storage Resource Admission & Volume Accounting ────────────────────

        public StorageAdmissionReport EvaluateStorageAdmission(
            string instanceDir,
            long additionalRequiredBytes,
            long? overrideFreeBytesForTesting = null,
            long? overrideTotalBytesForTesting = null)
        {
            string fullDir = Path.GetFullPath(instanceDir);
            string? root = Path.GetPathRoot(fullDir);
            if (string.IsNullOrEmpty(root))
            {
                return new StorageAdmissionReport(
                    StorageAdmissionDecision.RejectedVolumeUnavailable,
                    DiskPressureLevel.Unknown,
                    string.Empty, 0, 0, 0, 0, 0,
                    "Unable to determine storage volume root.");
            }

            long totalBytes;
            long freeBytes;
            if (overrideTotalBytesForTesting.HasValue && overrideFreeBytesForTesting.HasValue)
            {
                totalBytes = overrideTotalBytesForTesting.Value;
                freeBytes = overrideFreeBytesForTesting.Value;
            }
            else
            {
                try
                {
                    var drive = new DriveInfo(root);
                    if (!drive.IsReady)
                    {
                        return new StorageAdmissionReport(
                            StorageAdmissionDecision.RejectedVolumeUnavailable,
                            DiskPressureLevel.Unknown,
                            root, 0, 0, 0, 0, 0,
                            $"Volume '{root}' is not ready.");
                    }
                    totalBytes = drive.TotalSize;
                    freeBytes = drive.AvailableFreeSpace;
                }
                catch (IOException ex)
                {
                    return new StorageAdmissionReport(
                        StorageAdmissionDecision.RejectedVolumeUnavailable,
                        DiskPressureLevel.Unknown,
                        root, 0, 0, 0, 0, 0,
                        $"Volume query failed: {ex.Message}");
                }
            }

            double freePct = totalBytes > 0 ? (double)freeBytes / totalBytes * 100.0 : 0.0;
            DiskPressureLevel pressure = freePct <= _policy.DiskCriticalFreePercent ? DiskPressureLevel.Critical
                : freePct <= _policy.DiskHighFreePercent ? DiskPressureLevel.High
                : freePct <= _policy.DiskModerateFreePercent ? DiskPressureLevel.Moderate
                : DiskPressureLevel.Normal;

            var (instBytes, snapBytes, tmpBytes) = AccountDirectoryUsage(fullDir);

            if (instBytes + additionalRequiredBytes > _policy.InstanceDiskQuotaBytes)
            {
                return new StorageAdmissionReport(
                    StorageAdmissionDecision.RejectedQuotaExceeded,
                    pressure, root, totalBytes, freeBytes, instBytes, snapBytes, tmpBytes,
                    $"Instance storage quota exceeded ({(instBytes + additionalRequiredBytes) / (1024 * 1024)} MB > {_policy.InstanceDiskQuotaBytes / (1024 * 1024)} MB).");
            }

            if (freeBytes - additionalRequiredBytes < _policy.MinDiskReserveBytes)
            {
                return new StorageAdmissionReport(
                    StorageAdmissionDecision.RejectedInsufficientSpace,
                    pressure, root, totalBytes, freeBytes, instBytes, snapBytes, tmpBytes,
                    $"Insufficient free disk space on '{root}' ({freeBytes / (1024 * 1024)} MB free; requires {(additionalRequiredBytes + _policy.MinDiskReserveBytes) / (1024 * 1024)} MB including reserve).");
            }

            return new StorageAdmissionReport(
                StorageAdmissionDecision.Approved,
                pressure, root, totalBytes, freeBytes, instBytes, snapBytes, tmpBytes,
                "Storage admission approved.");
        }

        // ── Safe Data Lifecycle & Retention ───────────────────────────────────

        public CleanupReport CleanupStaleTempFiles(string managedDirectory, TimeSpan minAge)
        {
            if (!Directory.Exists(managedDirectory))
                return new CleanupReport(0, 0, 0);

            int deleted = 0, skipped = 0;
            long freed = 0;
            var cutoff = DateTimeOffset.UtcNow - minAge;

            foreach (string file in Directory.EnumerateFiles(managedDirectory, "*.tmp", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    var fi = new FileInfo(file);
                    // Only remove dot-prefixed atomic temp files owned by this infrastructure
                    if (!fi.Name.StartsWith(".", StringComparison.Ordinal) || fi.LastWriteTimeUtc > cutoff)
                    {
                        skipped++;
                        continue;
                    }
                    long len = fi.Length;
                    File.Delete(file);
                    deleted++;
                    freed += len;
                }
                catch (IOException) { skipped++; }
                catch (UnauthorizedAccessException) { skipped++; }
            }

            return new CleanupReport(deleted, skipped, freed);
        }

        public CleanupReport EnforceSnapshotRetention(string snapshotsRootDir, string? activeProtectedSnapshotName = null)
        {
            if (!Directory.Exists(snapshotsRootDir))
                return new CleanupReport(0, 0, 0);

            // Only consider subdirectories that actually contain a managed snapshot.manifest.json
            var managed = new List<(string Dir, DateTimeOffset CreatedAt)>();
            foreach (string dir in Directory.EnumerateDirectories(snapshotsRootDir))
            {
                string manifestPath = Path.Combine(dir, ManifestFileName);
                if (!File.Exists(manifestPath)) continue; // never delete unowned directories
                try
                {
                    var m = JsonSerializer.Deserialize<SnapshotManifest>(File.ReadAllText(manifestPath), JsonOpts);
                    if (m is not null)
                        managed.Add((dir, m.CreatedAtUtc));
                }
                catch (JsonException) { /* leave ambiguous snapshot untouched for explicit inspection */ }
            }

            var ordered = managed.OrderByDescending(x => x.CreatedAt).ToList();
            int deleted = 0, skipped = 0;
            long freed = 0;

            for (int i = _policy.MaxSnapshotRetentionCount; i < ordered.Count; i++)
            {
                string dir = ordered[i].Dir;
                string name = Path.GetFileName(dir);
                if (!string.IsNullOrEmpty(activeProtectedSnapshotName) &&
                    string.Equals(name, activeProtectedSnapshotName, StringComparison.OrdinalIgnoreCase))
                {
                    skipped++;
                    continue;
                }

                try
                {
                    long dirSize = CalculateDirectorySize(dir);
                    Directory.Delete(dir, recursive: true);
                    deleted++;
                    freed += dirSize;
                }
                catch (IOException) { skipped++; }
                catch (UnauthorizedAccessException) { skipped++; }
            }

            return new CleanupReport(deleted, skipped, freed);
        }

        private static readonly EnumerationOptions SafeRecursiveEnum = new()
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };

        private static (long Total, long Snapshots, long Temp) AccountDirectoryUsage(string dir)
        {
            if (!Directory.Exists(dir)) return (0, 0, 0);
            long total = 0, snaps = 0, tmp = 0;
            foreach (var file in Directory.EnumerateFiles(dir, "*", SafeRecursiveEnum))
            {
                try
                {
                    long len = new FileInfo(file).Length;
                    total += len;
                    if (file.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                        tmp += len;
                    else if (file.Contains($"{Path.DirectorySeparatorChar}snapshots{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                        snaps += len;
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            return (total, snaps, tmp);
        }

        private static long CalculateDirectorySize(string dir)
        {
            long total = 0;
            foreach (var file in Directory.EnumerateFiles(dir, "*", SafeRecursiveEnum))
            {
                try { total += new FileInfo(file).Length; }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            return total;
        }
    }
}
