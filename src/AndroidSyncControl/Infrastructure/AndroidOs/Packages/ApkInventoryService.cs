using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.AndroidOs.SystemImage;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Host.Resources;

namespace AndroidSyncControl.Infrastructure.AndroidOs.Packages
{
    /// <summary>
    /// L4-003B — Canonical Read-Only APK Inventory Service.
    /// Discovers .apk/.xapk/.apks archives dynamically (zero hardcoded paths), performs incremental
    /// file indexing with bounded concurrency &amp; content-addressed caching, indexes packages in O(1)
    /// by package identity, adapts concurrency/hashing under High/Critical RAM pressure, and never
    /// modifies or re-signs third-party APKs.
    /// </summary>
    public sealed class ApkInventoryService : IDisposable
    {
        private const int MaxCachedPackages = 256;
        private static readonly string[] SupportedExtensions = { ".apk", ".xapk", ".apks" };

        private sealed class CachedApkEntry
        {
            public required string Fingerprint { get; init; }
            public required bool IncludesSha256 { get; init; }
            public required bool VerifiedApksigner { get; init; }
            public required ApkMetadataRecord Record { get; init; }
        }

        private readonly AndroidBuildToolchainService? _buildToolchain;
        private readonly HostInfrastructureController? _hostController;
        private readonly ApkMetadataReader _reader;
        private readonly string? _configuredDirectory;

        private readonly SemaphoreSlim _singleFlightGate = new(1, 1);
        private readonly ConcurrentDictionary<string, CachedApkEntry> _indexCache =
            new(StringComparer.OrdinalIgnoreCase);

        private int _totalCacheHits;
        private int _disposed;

        public int TotalCacheHits => Volatile.Read(ref _totalCacheHits);
        public int CachedPackageCount => _indexCache.Count;

        public ApkInventoryService(
            AndroidBuildToolchainService? buildToolchain = null,
            HostInfrastructureController? hostController = null,
            string? configuredDirectory = null,
            ApkMetadataReader? reader = null)
        {
            _buildToolchain = buildToolchain;
            _hostController = hostController;
            _configuredDirectory = configuredDirectory;
            _reader = reader ?? new ApkMetadataReader();
        }

        public void InvalidateCache() => _indexCache.Clear();

        public string ResolveApksDirectory(string? directoryOverride = null)
        {
            if (!string.IsNullOrWhiteSpace(directoryOverride))
                return Path.GetFullPath(directoryOverride);
            if (!string.IsNullOrWhiteSpace(_configuredDirectory))
                return Path.GetFullPath(_configuredDirectory);

            // Dynamic ancestor discovery from current working directory and app base directory (zero hardcoding)
            foreach (string start in new[] { Directory.GetCurrentDirectory(), AppPaths.AppDir })
            {
                string? found = WalkUpForFolder(start, "apks", maxLevels: 6);
                if (found is not null) return found;
            }

            return Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "apks"));
        }

        public async Task<ApkInventoryReport> ScanDirectoryAsync(
            string? directoryOverride = null,
            SystemImageCompatibilityReport? targetSystemImage = null,
            bool computeIntegrityHashes = false,
            bool verifyWithApksigner = false,
            bool forceRefresh = false,
            bool isBackgroundOperation = false,
            CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ct.ThrowIfCancellationRequested();

            string targetDir = ResolveApksDirectory(directoryOverride);
            var pressure = ObservePressureLevel();

            // Under High/Critical memory pressure: defer background integrity hashing & prioritize metadata
            bool deferBgHash = isBackgroundOperation && pressure is MemoryPressureLevel.High or MemoryPressureLevel.Critical;
            bool effectiveComputeHash = computeIntegrityHashes && !deferBgHash;
            bool effectiveApksigner = verifyWithApksigner && !deferBgHash;

            await _singleFlightGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                ct.ThrowIfCancellationRequested();

                var sw = Stopwatch.StartNew();
                var warnings = new List<string>();
                var errors = new List<string>();

                if (deferBgHash && computeIntegrityHashes)
                    warnings.Add($"Background SHA-256 hashing deferred under {pressure} host memory pressure; returning metadata-first inventory.");

                if (!Directory.Exists(targetDir))
                {
                    sw.Stop();
                    warnings.Add($"APK directory not found: '{targetDir}'.");
                    return new ApkInventoryReport(
                        targetDir, DirectoryExists: false, 0,
                        Array.Empty<ApkMetadataRecord>(),
                        new Dictionary<string, IReadOnlyList<ApkMetadataRecord>>(StringComparer.OrdinalIgnoreCase),
                        Array.Empty<string>(), Array.Empty<ApkCompatibilityAssessment>(),
                        0, 0, false, deferBgHash, pressure, warnings.AsReadOnly(), errors.AsReadOnly(),
                        DateTimeOffset.UtcNow, sw.ElapsedMilliseconds);
                }

                var files = Directory.EnumerateFiles(targetDir, "*.*", SearchOption.TopDirectoryOnly)
                    .Where(f => SupportedExtensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
                    .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                // Evict deleted files from incremental index for this directory
                var currentSet = new HashSet<string>(files, StringComparer.OrdinalIgnoreCase);
                foreach (string cachedPath in _indexCache.Keys)
                {
                    if (string.Equals(Path.GetDirectoryName(cachedPath), targetDir, StringComparison.OrdinalIgnoreCase) &&
                        !currentSet.Contains(cachedPath))
                    {
                        _indexCache.TryRemove(cachedPath, out _);
                    }
                }

                if (files.Count == 0)
                {
                    sw.Stop();
                    return new ApkInventoryReport(
                        targetDir, DirectoryExists: true, 0,
                        Array.Empty<ApkMetadataRecord>(),
                        new Dictionary<string, IReadOnlyList<ApkMetadataRecord>>(StringComparer.OrdinalIgnoreCase),
                        Array.Empty<string>(), Array.Empty<ApkCompatibilityAssessment>(),
                        0, 0, effectiveComputeHash, deferBgHash, pressure, warnings.AsReadOnly(), errors.AsReadOnly(),
                        DateTimeOffset.UtcNow, sw.ElapsedMilliseconds);
                }

                // Resolve official SDK build-tools lazily ONLY if at least one single .apk needs inspection
                AndroidBuildToolchainInventory? toolchain = null;
                bool needsReadAnySingleApk = files.Any(f =>
                    f.EndsWith(".apk", StringComparison.OrdinalIgnoreCase) &&
                    (forceRefresh || !TryGetValidCacheHit(f, effectiveComputeHash, effectiveApksigner, out _)));

                if (needsReadAnySingleApk && _buildToolchain is not null)
                    toolchain = await _buildToolchain.DiscoverToolchainAsync(forceRefresh: false, ct: ct).ConfigureAwait(false);

                // Adaptive bounded concurrency (1 under Moderate/High/Critical pressure, up to 2 under Normal)
                int maxConcurrency = pressure is MemoryPressureLevel.Normal or MemoryPressureLevel.Unknown
                    ? Math.Min(2, Math.Max(1, Environment.ProcessorCount / 4))
                    : 1;

                var results = new ApkMetadataRecord[files.Count];
                int scanHits = 0;
                int reinspected = 0;

                using var workerGate = new SemaphoreSlim(maxConcurrency, maxConcurrency);
                var tasks = new Task[files.Count];
                for (int i = 0; i < files.Count; i++)
                {
                    int idx = i;
                    string path = files[idx];
                    tasks[idx] = Task.Run(async () =>
                    {
                        ct.ThrowIfCancellationRequested();
                        if (!forceRefresh && TryGetValidCacheHit(path, effectiveComputeHash, effectiveApksigner, out var cachedRec))
                        {
                            results[idx] = cachedRec!;
                            Interlocked.Increment(ref scanHits);
                            Interlocked.Increment(ref _totalCacheHits);
                            return;
                        }

                        await workerGate.WaitAsync(ct).ConfigureAwait(false);
                        try
                        {
                            ct.ThrowIfCancellationRequested();
                            var rec = await _reader.ReadAsync(path, toolchain, effectiveComputeHash, effectiveApksigner, ct).ConfigureAwait(false);
                            results[idx] = rec;
                            Interlocked.Increment(ref reinspected);

                            if (_indexCache.Count >= MaxCachedPackages && !_indexCache.ContainsKey(path))
                                _indexCache.Clear();

                            _indexCache[path] = new CachedApkEntry
                            {
                                Fingerprint = BuildFileFingerprint(path),
                                IncludesSha256 = effectiveComputeHash,
                                VerifiedApksigner = effectiveApksigner,
                                Record = rec,
                            };
                        }
                        finally
                        {
                            workerGate.Release();
                        }
                    }, ct);
                }

                await Task.WhenAll(tasks).ConfigureAwait(false);

                // O(N) dictionary grouping by package identity (handles duplicates & multi-version cleanly)
                var byId = new Dictionary<string, List<ApkMetadataRecord>>(StringComparer.OrdinalIgnoreCase);
                foreach (var rec in results)
                {
                    string key = !string.IsNullOrWhiteSpace(rec.PackageName) ? rec.PackageName : $"__unresolved__:{rec.FileName}";
                    if (!byId.TryGetValue(key, out var list))
                    {
                        list = new List<ApkMetadataRecord>(1);
                        byId[key] = list;
                    }
                    list.Add(rec);
                }

                var readonlyById = byId.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<ApkMetadataRecord>)kv.Value.AsReadOnly(), StringComparer.OrdinalIgnoreCase);
                var duplicates = byId.Where(kv => !kv.Key.StartsWith("__unresolved__:", StringComparison.Ordinal) && kv.Value.Count > 1)
                    .Select(kv => kv.Key)
                    .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var assessments = results.Select(r => ApkCompatibilityEvaluator.Evaluate(r, targetSystemImage)).ToList();

                sw.Stop();
                return new ApkInventoryReport(
                    SourceDirectory: targetDir,
                    DirectoryExists: true,
                    TotalFilesScanned: files.Count,
                    Packages: results,
                    PackagesById: readonlyById,
                    DuplicatePackageIds: duplicates.AsReadOnly(),
                    CompatibilityAssessments: assessments.AsReadOnly(),
                    CacheHits: scanHits,
                    IncrementalReinspected: reinspected,
                    IntegrityHashesComputed: effectiveComputeHash,
                    BackgroundWorkDeferred: deferBgHash,
                    HostPressureLevel: pressure,
                    Warnings: warnings.AsReadOnly(),
                    Errors: errors.AsReadOnly(),
                    ScannedAtUtc: DateTimeOffset.UtcNow,
                    ScanDurationMs: sw.ElapsedMilliseconds);
            }
            finally
            {
                _singleFlightGate.Release();
            }
        }

        private bool TryGetValidCacheHit(string path, bool needSha, bool needApksigner, out ApkMetadataRecord? record)
        {
            record = null;
            if (!_indexCache.TryGetValue(path, out var entry)) return false;
            if (needSha && !entry.IncludesSha256) return false;
            if (needApksigner && !entry.VerifiedApksigner) return false;
            if (!string.Equals(entry.Fingerprint, BuildFileFingerprint(path), StringComparison.Ordinal)) return false;
            record = entry.Record;
            return true;
        }

        private static string BuildFileFingerprint(string path)
        {
            try
            {
                var fi = new FileInfo(path);
                return fi.Exists ? $"{fi.Length}:{fi.LastWriteTimeUtc.Ticks}" : "missing";
            }
            catch (IOException) { return "ioerr"; }
        }

        private MemoryPressureLevel ObservePressureLevel()
            => _hostController?.GetStatusSnapshot().LastResourceAdmission?.MemoryPressure ?? MemoryPressureLevel.Normal;

        internal static string? WalkUpForFolder(string startDir, string relativeSubPath, int maxLevels)
        {
            try
            {
                var dir = new DirectoryInfo(startDir);
                for (int i = 0; i <= maxLevels && dir is not null; i++, dir = dir.Parent)
                {
                    string candidate = Path.Combine(dir.FullName, relativeSubPath);
                    if (Directory.Exists(candidate))
                        return Path.GetFullPath(candidate);
                }
            }
            catch { }
            return null;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _singleFlightGate.Dispose();
            _indexCache.Clear();
        }
    }
}

