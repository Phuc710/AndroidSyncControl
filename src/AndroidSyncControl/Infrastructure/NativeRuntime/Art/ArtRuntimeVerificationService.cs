using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.AndroidOs;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Host.Discovery;
using AndroidSyncControl.Infrastructure.Host.Virtualization;
using AndroidSyncControl.Infrastructure.Virtualization;

namespace AndroidSyncControl.Infrastructure.NativeRuntime.Art
{
    /// <summary>
    /// L5.2 — ART Runtime &amp; DEX Execution Verification Orchestrator.
    /// Reuses L4 <see cref="AndroidBuildToolchainService"/> (Java -> d8 -> APK),
    /// <see cref="AndroidSdkDiscoveryService"/>, and L1/L4 <see cref="AndroidBuildToolchainService.EvaluateBuildResourceAdmission"/>.
    /// Enforces single-flight validation, generation-aware caching, and strict separation between
    /// static DEX verification, build verification, and live Guest ART runtime evidence.
    /// </summary>
    public sealed class ArtRuntimeVerificationService : IDisposable
    {
        private readonly AndroidBuildToolchainService _buildToolchain;
        private readonly AndroidSdkDiscoveryService _sdkDiscovery;
        private readonly HostInfrastructureController _hostController;
        private readonly ArtPerformanceAnalyzer _performanceAnalyzer;
        private readonly TimeSpan _cacheTtl;
        private readonly SemaphoreSlim _gate = new(1, 1);

        private ArtVerificationReport? _cached;
        private string? _cachedKey;
        private Task<ArtVerificationReport>? _inFlight;
        private string? _inFlightKey;
        private bool _disposed;

        public ArtPerformanceAnalyzer PerformanceAnalyzer => _performanceAnalyzer;

        public ArtRuntimeVerificationService(
            AndroidBuildToolchainService buildToolchain,
            AndroidSdkDiscoveryService sdkDiscovery,
            HostInfrastructureController hostController,
            ArtPerformanceAnalyzer? performanceAnalyzer = null,
            TimeSpan? cacheTtl = null)
        {
            _buildToolchain = buildToolchain ?? throw new ArgumentNullException(nameof(buildToolchain));
            _sdkDiscovery = sdkDiscovery ?? throw new ArgumentNullException(nameof(sdkDiscovery));
            _hostController = hostController ?? throw new ArgumentNullException(nameof(hostController));
            _performanceAnalyzer = performanceAnalyzer ?? new ArtPerformanceAnalyzer();
            _cacheTtl = cacheTtl ?? TimeSpan.FromMinutes(2);
        }

        public async Task<ArtVerificationReport> VerifyFixtureAndDexAsync(
            string fixtureRootDir,
            string outputWorkDir,
            bool forceRebuild = false,
            HostHardwareSnapshot? hostSnapshotOverride = null,
            CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ct.ThrowIfCancellationRequested();

            string fullFixture = Path.GetFullPath(fixtureRootDir);
            string fullOut = Path.GetFullPath(outputWorkDir);
            string key = $"{fullFixture}|{fullOut}|gen={_hostController.Config.VirtualizationPolicy.ConfiguredSdkPath ?? ""}";

            Task<ArtVerificationReport> task;
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!forceRebuild &&
                    _cached is not null &&
                    string.Equals(_cachedKey, key, StringComparison.OrdinalIgnoreCase) &&
                    (DateTimeOffset.UtcNow - _cached.VerifiedAtUtc) < _cacheTtl &&
                    !IsSourceNewerThan(_cached.VerifiedAtUtc, fullFixture))
                {
                    return _cached with { CacheHit = true };
                }

                if (_inFlight is not null && !_inFlight.IsCompleted && string.Equals(_inFlightKey, key, StringComparison.OrdinalIgnoreCase))
                {
                    task = _inFlight;
                }
                else
                {
                    task = VerifyInternalAsync(fullFixture, fullOut, forceRebuild, hostSnapshotOverride, key, ct);
                    _inFlight = task;
                    _inFlightKey = key;
                }
            }
            finally
            {
                _gate.Release();
            }

            return await task.ConfigureAwait(false);
        }

        public void InvalidateCache()
        {
            if (_disposed) return;
            _gate.Wait();
            try
            {
                _cached = null;
                _cachedKey = null;
            }
            finally
            {
                _gate.Release();
            }
        }

        private async Task<ArtVerificationReport> VerifyInternalAsync(
            string fullFixture,
            string fullOut,
            bool forceRebuild,
            HostHardwareSnapshot? hostSnapshotOverride,
            string cacheKey,
            CancellationToken ct)
        {
            var diags = new List<string>();
            var hwSnap = hostSnapshotOverride ?? _hostController.GetStatusSnapshot().Hardware;
            var admission = AndroidBuildToolchainService.EvaluateBuildResourceAdmission(hwSnap);

            if (admission.Decision == BuildAdmissionDecision.Rejected)
            {
                diags.Add(admission.Reason);
                return new ArtVerificationReport(
                    Succeeded: false,
                    DexVerification: null,
                    Compatibility: null,
                    FixtureBuildReport: null,
                    PerformanceSnapshot: _performanceAnalyzer.GetSnapshot(),
                    CacheHit: false,
                    StaleCacheInvalidated: false,
                    AdmissionPlan: admission,
                    LiveArtRuntimeVerified: false,
                    ArtRuntimeMetricsStatus: "NOT MEASURED",
                    Diagnostics: diags.AsReadOnly(),
                    VerifiedAtUtc: DateTimeOffset.UtcNow);
            }

            var sdkCaps = await _sdkDiscovery.DiscoverAsync(forceRefresh: false, ct: ct).ConfigureAwait(false);
            var tc = await _buildToolchain.DiscoverToolchainAsync(forceRefresh: false, ct: ct).ConfigureAwait(false);
            var targetImg = sdkCaps.InstalledSystemImages.FirstOrDefault(i => i.IsHostArchitectureCompatible)
                            ?? sdkCaps.InstalledSystemImages.FirstOrDefault();

            var buildReport = await _buildToolchain.BuildProjectFixtureAsync(
                fullFixture, fullOut, forceRebuild: forceRebuild, hostSnapshotOverride: hwSnap, ct: ct).ConfigureAwait(false);

            string fixtureName = Path.GetFileName(fullFixture.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            string dexPath = Path.Combine(fullOut, fixtureName, "dex", "classes.dex");

            DexMetadataReport? dexRep = File.Exists(dexPath)
                ? DexMetadataReader.InspectFile(dexPath)
                : null;

            if (dexRep is null)
                diags.Add($"DEX artifact not found at '{dexPath}'.");

            var compat = ArtCompatibilityEvaluator.Evaluate(
                dexRep,
                tc,
                targetImg,
                buildReport.CompilationStatus is BuildStageStatus.Succeeded or BuildStageStatus.Cached
                    ? ArtEvidenceOrigin.BuildVerification
                    : ArtEvidenceOrigin.StaticMetadata);

            var perfSnap = _performanceAnalyzer.GetSnapshot();
            bool liveObserved = perfSnap.SampleCount > 0 && perfSnap.EvidenceOrigin == ArtEvidenceOrigin.ObservedGuestRuntime;

            bool ok = buildReport.CompilationStatus is BuildStageStatus.Succeeded or BuildStageStatus.Cached &&
                      buildReport.PackagingStatus is BuildStageStatus.Succeeded or BuildStageStatus.Cached &&
                      dexRep is not null &&
                      dexRep.Status == DexVerificationStatus.Valid &&
                      compat.Status == DexVerificationStatus.Valid;

            var report = new ArtVerificationReport(
                Succeeded: ok,
                DexVerification: dexRep,
                Compatibility: compat,
                FixtureBuildReport: buildReport,
                PerformanceSnapshot: perfSnap,
                CacheHit: false,
                StaleCacheInvalidated: buildReport.StaleCacheDetected,
                AdmissionPlan: admission,
                LiveArtRuntimeVerified: liveObserved,
                ArtRuntimeMetricsStatus: liveObserved ? "OBSERVED" : "NOT MEASURED",
                Diagnostics: diags.Concat(buildReport.Errors).ToList().AsReadOnly(),
                VerifiedAtUtc: DateTimeOffset.UtcNow);

            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                _cached = report;
                _cachedKey = cacheKey;
            }
            finally
            {
                _gate.Release();
            }

            return report;
        }

        private static bool IsSourceNewerThan(DateTimeOffset thresholdUtc, string fixtureDir)
        {
            if (!Directory.Exists(fixtureDir)) return true;
            foreach (string f in Directory.EnumerateFiles(fixtureDir, "*.java", SearchOption.AllDirectories))
            {
                if (File.GetLastWriteTimeUtc(f) > thresholdUtc.UtcDateTime)
                    return true;
            }
            return false;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _gate.Dispose();
        }
    }
}
