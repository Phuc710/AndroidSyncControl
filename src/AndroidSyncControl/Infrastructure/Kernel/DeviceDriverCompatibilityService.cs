using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Host.Resources;
using AndroidSyncControl.Infrastructure.Virtualization;

namespace AndroidSyncControl.Infrastructure.Kernel
{
    public enum DeviceCapabilityState
    {
        NotTested = 0,
        Unknown = 1,
        Unavailable = 2,
        Configured = 3,
        Supported = 4,
        RuntimeVerified = 5,
    }

    public enum ImageProvenanceStatus
    {
        VerifiedOfficialImage = 0,
        UnverifiedImage = 1,
        ModifiedOrUnknownProvenance = 2,
    }

    public enum DriverCapabilityDomain
    {
        VirtualBlockStorage = 0,
        VirtualNetwork = 1,
        Graphics = 2,
        Audio = 3,
        Input = 4,
        UsbDevelopmentInterface = 5,
        DeviceCommunication = 6,
    }

    public sealed record DeviceCapabilityAssessment(
        DriverCapabilityDomain Domain,
        DeviceCapabilityState StaticState,
        DeviceCapabilityState RuntimeState,
        IReadOnlyList<string> DeclaredFeatureFlags,
        string Evidence);

    public sealed record KernelKmiCompatibility(
        KernelVerificationStatus Status,
        string? ParsedGkiRelease,
        string? KernelMajorMinor,
        string Evidence);

    public sealed record DeviceDriverCompatibilityReport(
        string SystemImagePath,
        KernelVerificationStatus OverallStaticCompatibility,
        DeviceCapabilityState RuntimeVerificationState,
        ImageProvenanceStatus ProvenanceStatus,
        bool IsApprovedCleanBaseline,
        KernelKmiCompatibility KmiCompatibility,
        KernelImageVerificationReport KernelReport,
        IReadOnlyList<DeviceCapabilityAssessment> Capabilities,
        bool HasAdvancedFeaturesIni,
        bool HasVerifiedBootParams,
        bool LowMemoryBackpressureActive,
        bool BackgroundWorkDeferred,
        IReadOnlyList<string> Warnings,
        IReadOnlyList<string> Errors,
        DateTimeOffset VerifiedAtUtc,
        long VerificationDurationMs);

    /// <summary>
    /// L3.2 — Host-Side Device Driver &amp; Virtual Hardware Compatibility Verifier.
    /// Note: This is a C# static/metadata verification service, distinct from Linux C kernel driver development.
    /// Reuses L3.1 KernelImageVerificationService, L2.1 AndroidSdkDiscoveryService, L2.2 AvdConfigurationService,
    /// and L2.5 AdaptiveGraphicsService. Never modifies images/drivers and never fabricates guest runtime driver status.
    /// </summary>
    public sealed class DeviceDriverCompatibilityService : IDisposable
    {
        private const int MaxCacheEntries = 64;

        // Matches official Android GKI version strings such as "5.15.119-android13-8-..." or "6.1.23-android14-4-..."
        private static readonly Regex GkiVersionRegex = new(
            @"^(?<major>\d+)\.(?<minor>\d+)\.\d+-android(?<androidRel>\d+)-",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private readonly KernelImageVerificationService _kernelVerifier;
        private readonly AndroidSdkDiscoveryService _sdkDiscovery;
        private readonly AdaptiveGraphicsService? _graphicsService;
        private readonly HostInfrastructureController? _hostController;

        private readonly SemaphoreSlim _singleFlightGate = new(1, 1);
        private readonly ConcurrentDictionary<string, (string VersionKey, DeviceDriverCompatibilityReport Report)> _cache =
            new(StringComparer.OrdinalIgnoreCase);

        private int _inspectionsExecuted;
        private int _cacheHits;
        private int _disposed;

        public int InspectionsExecuted => Volatile.Read(ref _inspectionsExecuted);
        public int CacheHits => Volatile.Read(ref _cacheHits);
        public int CacheCount => _cache.Count;

        public DeviceDriverCompatibilityService(
            KernelImageVerificationService kernelVerifier,
            AndroidSdkDiscoveryService sdkDiscovery,
            AdaptiveGraphicsService? graphicsService = null,
            HostInfrastructureController? hostController = null)
        {
            _kernelVerifier = kernelVerifier ?? throw new ArgumentNullException(nameof(kernelVerifier));
            _sdkDiscovery = sdkDiscovery ?? throw new ArgumentNullException(nameof(sdkDiscovery));
            _graphicsService = graphicsService;
            _hostController = hostController;
        }

        public void InvalidateCache() => _cache.Clear();

        /// <summary>
        /// Evaluates static kernel-driver, KMI, image provenance, and 7-domain virtual hardware compatibility
        /// for a specific Android SDK system-image directory (read-only, single-flight cached).
        /// </summary>
        public async Task<DeviceDriverCompatibilityReport> EvaluateSystemImageAsync(
            string systemImageDir,
            ParsedAvdConfiguration? optionalAvdConfig = null,
            bool isBackgroundOperation = false,
            bool forceRefresh = false,
            CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ct.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(systemImageDir) || systemImageDir.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
                throw new ArgumentException("Invalid system image directory path.", nameof(systemImageDir));

            var sw = Stopwatch.StartNew();
            bool lowMemory = IsHostUnderMemoryPressure();

            if (isBackgroundOperation &&
                lowMemory &&
                (_hostController?.Config.StoragePolicy.DeferBackgroundStorageOnHighMemoryPressure ?? true))
            {
                sw.Stop();
                var emptyKernel = await _kernelVerifier.VerifySystemImageKernelAsync(
                    systemImageDir, KernelVerificationMode.MetadataOnly, isBackgroundOperation: false, ct: ct).ConfigureAwait(false);
                return new DeviceDriverCompatibilityReport(
                    SystemImagePath: systemImageDir,
                    OverallStaticCompatibility: KernelVerificationStatus.NotTested,
                    RuntimeVerificationState: DeviceCapabilityState.NotTested,
                    ProvenanceStatus: ClassifyProvenance(emptyKernel.Provenance),
                    IsApprovedCleanBaseline: false,
                    KmiCompatibility: new KernelKmiCompatibility(KernelVerificationStatus.NotTested, null, null, "Deferred due to low host memory."),
                    KernelReport: emptyKernel,
                    Capabilities: Array.Empty<DeviceCapabilityAssessment>(),
                    HasAdvancedFeaturesIni: false,
                    HasVerifiedBootParams: emptyKernel.Provenance.HasVerifiedBootParams,
                    LowMemoryBackpressureActive: true,
                    BackgroundWorkDeferred: true,
                    Warnings: new[] { "Background device driver compatibility scan deferred due to high host memory pressure." },
                    Errors: Array.Empty<string>(),
                    VerifiedAtUtc: DateTimeOffset.UtcNow,
                    VerificationDurationMs: sw.ElapsedMilliseconds);
            }

            string normalizedDir = Path.GetFullPath(systemImageDir);
            string cacheKey = $"{normalizedDir}|{optionalAvdConfig?.ConfigSha256}";

            await _singleFlightGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                ct.ThrowIfCancellationRequested();

                string versionKey = BuildVersionKey(normalizedDir, optionalAvdConfig?.ConfigSha256);
                if (!forceRefresh &&
                    _cache.TryGetValue(cacheKey, out var cached) &&
                    string.Equals(cached.VersionKey, versionKey, StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref _cacheHits);
                    return cached.Report;
                }

                Interlocked.Increment(ref _inspectionsExecuted);
                var report = await ExecuteEvaluationCoreAsync(normalizedDir, optionalAvdConfig, lowMemory, forceRefresh, ct).ConfigureAwait(false);

                if (_cache.Count >= MaxCacheEntries)
                    _cache.Clear();
                _cache[cacheKey] = (versionKey, report);
                return report;
            }
            finally
            {
                _singleFlightGate.Release();
            }
        }

        public async Task<IReadOnlyList<DeviceDriverCompatibilityReport>> EvaluateAllInstalledSystemImagesAsync(
            bool forceRefresh = false,
            CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ct.ThrowIfCancellationRequested();

            var sdkCaps = await _sdkDiscovery.DiscoverAsync(forceRefresh: false, ct: ct).ConfigureAwait(false);
            var reports = new List<DeviceDriverCompatibilityReport>(sdkCaps.InstalledSystemImages.Count);
            foreach (var img in sdkCaps.InstalledSystemImages)
            {
                ct.ThrowIfCancellationRequested();
                var rep = await EvaluateSystemImageAsync(img.InstallPath, forceRefresh: forceRefresh, ct: ct).ConfigureAwait(false);
                reports.Add(rep);
            }
            return reports.AsReadOnly();
        }

        private async Task<DeviceDriverCompatibilityReport> ExecuteEvaluationCoreAsync(
            string systemImageDir,
            ParsedAvdConfiguration? avdConfig,
            bool lowMemory,
            bool forceRefresh,
            CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();
            var warnings = new List<string>();
            var errors = new List<string>();

            // 1. Reuse L3.1 Kernel verification, L2.1 SDK discovery, and L2.5 Graphics capability
            var kernelTask = _kernelVerifier.VerifySystemImageKernelAsync(systemImageDir, KernelVerificationMode.MetadataOnly, forceRefresh: forceRefresh, ct: ct);
            var sdkTask = _sdkDiscovery.DiscoverAsync(forceRefresh: false, ct: ct);
            Task<GraphicsCapabilityReport?> gfxTask = _graphicsService is not null
                ? _graphicsService.DiscoverCapabilitiesAsync(forceRefresh: false, ct: ct).ContinueWith<GraphicsCapabilityReport?>(t => t.Result, ct)
                : Task.FromResult<GraphicsCapabilityReport?>(null);

            await Task.WhenAll(kernelTask, sdkTask, gfxTask).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            var kernelRep = await kernelTask.ConfigureAwait(false);
            var sdkCaps = await sdkTask.ConfigureAwait(false);
            var gfxRep = await gfxTask.ConfigureAwait(false);

            warnings.AddRange(kernelRep.Warnings);
            errors.AddRange(kernelRep.Errors);

            // 2. Classify Image Provenance (never mark modified/unverified images as approved clean baseline)
            ImageProvenanceStatus provStatus = ClassifyProvenance(kernelRep.Provenance);
            bool isApprovedBaseline = provStatus == ImageProvenanceStatus.VerifiedOfficialImage
                                   && kernelRep.OverallStaticStatus == KernelVerificationStatus.Valid;

            if (provStatus == ImageProvenanceStatus.ModifiedOrUnknownProvenance)
            {
                warnings.Add($"Image provenance is ModifiedOrUnknown ({string.Join(", ", kernelRep.Provenance.NonStockAuxiliaryFiles)}); excluded from clean baseline acceptance.");
            }
            else if (provStatus == ImageProvenanceStatus.UnverifiedImage)
            {
                warnings.Add("Image provenance is Unverified (missing source.properties, package.xml, or VerifiedBootParams.textproto).");
            }

            // 3. Parse official advancedFeatures.ini (read-only)
            string advFeatPath = Path.Combine(systemImageDir, "advancedFeatures.ini");
            var advFeatIni = AvdConfigurationService.ParseIniFileSafe(advFeatPath);
            bool hasAdvFeatures = advFeatIni.Exists && !advFeatIni.IsMalformed;
            if (!advFeatIni.Exists)
                warnings.Add("Missing official 'advancedFeatures.ini'; virtual driver feature declarations cannot be verified.");
            else if (advFeatIni.IsMalformed)
                errors.Add("Malformed 'advancedFeatures.ini' in system image directory.");

            // 4. Evaluate Kernel ABI / KMI Compatibility from extracted GKI version string vs declared API level
            var kmi = EvaluateKmiCompatibility(kernelRep, errors, warnings);

            // 5. Evaluate all 7 Virtual Device Driver Capability Domains (strictly static vs NotTested runtime!)
            var capabilities = BuildSevenDomainAssessments(systemImageDir, advFeatIni.Values, hasAdvFeatures, kernelRep, sdkCaps, gfxRep, avdConfig);

            // 6. Check core dependency presence (system.img + ramdisk.img + vendor.img + kernel)
            bool hasVendorImg = File.Exists(Path.Combine(systemImageDir, "vendor.img"));
            if (Directory.Exists(systemImageDir) && !hasVendorImg)
                warnings.Add("No 'vendor.img' found in system image directory; vendor HAL/driver modules may reside in system partition or be missing.");

            // 7. Compute Overall Static Compatibility (never conflating static metadata with live guest verification)
            KernelVerificationStatus overall;
            if (kernelRep.OverallStaticStatus == KernelVerificationStatus.Invalid ||
                kmi.Status == KernelVerificationStatus.Invalid ||
                advFeatIni.IsMalformed)
            {
                overall = KernelVerificationStatus.Invalid;
            }
            else if (kernelRep.OverallStaticStatus == KernelVerificationStatus.Unsupported ||
                     kmi.Status == KernelVerificationStatus.Unsupported)
            {
                overall = KernelVerificationStatus.Unsupported;
            }
            else if (kernelRep.OverallStaticStatus == KernelVerificationStatus.Unknown ||
                     kmi.Status == KernelVerificationStatus.Unknown ||
                     !hasAdvFeatures)
            {
                overall = KernelVerificationStatus.Unknown;
            }
            else
            {
                overall = KernelVerificationStatus.Valid;
            }

            sw.Stop();
            return new DeviceDriverCompatibilityReport(
                SystemImagePath: systemImageDir,
                OverallStaticCompatibility: overall,
                RuntimeVerificationState: DeviceCapabilityState.NotTested,
                ProvenanceStatus: provStatus,
                IsApprovedCleanBaseline: isApprovedBaseline,
                KmiCompatibility: kmi,
                KernelReport: kernelRep,
                Capabilities: capabilities.AsReadOnly(),
                HasAdvancedFeaturesIni: hasAdvFeatures,
                HasVerifiedBootParams: kernelRep.Provenance.HasVerifiedBootParams,
                LowMemoryBackpressureActive: lowMemory,
                BackgroundWorkDeferred: false,
                Warnings: warnings.Distinct(StringComparer.Ordinal).ToList().AsReadOnly(),
                Errors: errors.Distinct(StringComparer.Ordinal).ToList().AsReadOnly(),
                VerifiedAtUtc: DateTimeOffset.UtcNow,
                VerificationDurationMs: sw.ElapsedMilliseconds);
        }

        private static ImageProvenanceStatus ClassifyProvenance(SystemImageProvenance p)
        {
            if (p.HasNonStockAuxiliaryFiles)
                return ImageProvenanceStatus.ModifiedOrUnknownProvenance;

            if (p.HasSourceProperties && p.HasPackageXml && p.HasVerifiedBootParams &&
                !string.IsNullOrWhiteSpace(p.VendorDisplay))
            {
                return ImageProvenanceStatus.VerifiedOfficialImage;
            }

            return ImageProvenanceStatus.UnverifiedImage;
        }

        private static KernelKmiCompatibility EvaluateKmiCompatibility(
            KernelImageVerificationReport kernelRep,
            List<string> errors,
            List<string> warnings)
        {
            string? ver = kernelRep.HeaderMetadata.ExtractedKernelVersion;
            if (string.IsNullOrWhiteSpace(ver))
            {
                warnings.Add("Kernel version string unavailable from binary header; GKI/KMI compatibility is Unknown.");
                return new KernelKmiCompatibility(
                    KernelVerificationStatus.Unknown, null, null,
                    "Kernel version header not present; KMI compatibility cannot be determined statically.");
            }

            var match = GkiVersionRegex.Match(ver);
            if (!match.Success)
            {
                warnings.Add($"Kernel version '{ver}' does not follow standard Android GKI KMI format (X.Y.Z-androidN-K); KMI compatibility is Unknown.");
                return new KernelKmiCompatibility(
                    KernelVerificationStatus.Unknown, null, null,
                    $"Non-GKI or unrecognized kernel version string: '{ver}'.");
            }

            string majorMinor = $"{match.Groups["major"].Value}.{match.Groups["minor"].Value}";
            string androidRel = match.Groups["androidRel"].Value;
            string gkiRelease = $"android{androidRel}-{majorMinor}";

            // Cross-verify GKI Android release against declared ApiLevel when available (API 33 -> Android 13, API 34 -> Android 14, API 35 -> Android 15)
            if (int.TryParse(kernelRep.Provenance.DeclaredApiLevel, out int apiLevel) &&
                int.TryParse(androidRel, out int gkiAndroidVer))
            {
                int expectedAndroidVer = apiLevel switch
                {
                    31 => 12,
                    32 => 12,
                    33 => 13,
                    34 => 14,
                    35 => 15,
                    36 => 16,
                    _ => -1,
                };

                if (expectedAndroidVer > 0 && gkiAndroidVer > expectedAndroidVer)
                {
                    errors.Add($"Kernel GKI release ({gkiRelease}) is newer than declared system image API {apiLevel} (Android {expectedAndroidVer}).");
                    return new KernelKmiCompatibility(
                        KernelVerificationStatus.Unsupported, gkiRelease, majorMinor,
                        $"KMI mismatch: kernel targets Android {gkiAndroidVer}, system image declares API {apiLevel}.");
                }
                if (expectedAndroidVer > 0 && expectedAndroidVer - gkiAndroidVer > 2)
                {
                    errors.Add($"Kernel GKI release ({gkiRelease}) is too old for declared system image API {apiLevel} (Android {expectedAndroidVer}).");
                    return new KernelKmiCompatibility(
                        KernelVerificationStatus.Unsupported, gkiRelease, majorMinor,
                        $"KMI version mismatch: kernel targets Android {gkiAndroidVer}, system image declares API {apiLevel}.");
                }
            }

            return new KernelKmiCompatibility(
                KernelVerificationStatus.Valid, gkiRelease, majorMinor,
                $"Verified GKI KMI branch '{gkiRelease}' matching system image API {kernelRep.Provenance.DeclaredApiLevel ?? "Unknown"}.");
        }

        private static List<DeviceCapabilityAssessment> BuildSevenDomainAssessments(
            string systemImageDir,
            IReadOnlyDictionary<string, string> features,
            bool hasAdvFeatures,
            KernelImageVerificationReport kernelRep,
            VirtualizationEngineCapabilities sdkCaps,
            GraphicsCapabilityReport? gfxRep,
            ParsedAvdConfiguration? avdCfg)
        {
            static bool IsFeatureOn(IReadOnlyDictionary<string, string> map, string key)
                => map.TryGetValue(key, out string? v) && string.Equals(v.Trim(), "on", StringComparison.OrdinalIgnoreCase);

            var list = new List<DeviceCapabilityAssessment>(7);

            // 1. Virtual Block Storage
            var blockFlags = new[] { "DynamicPartition", "EncryptUserData" }.Where(k => IsFeatureOn(features, k)).ToArray();
            bool hasImgs = File.Exists(Path.Combine(systemImageDir, "system.img"));
            var blockState = !hasImgs ? DeviceCapabilityState.Unavailable
                : (blockFlags.Length > 0 ? DeviceCapabilityState.Supported : (hasAdvFeatures ? DeviceCapabilityState.Configured : DeviceCapabilityState.Unknown));
            list.Add(new DeviceCapabilityAssessment(
                DriverCapabilityDomain.VirtualBlockStorage, blockState, DeviceCapabilityState.NotTested, blockFlags,
                hasImgs ? $"system.img present; declared block features=[{string.Join(", ", blockFlags)}]." : "Missing system.img block image."));

            // 2. Virtual Network
            var netFlags = new[] { "VirtioWifi", "Mac80211hwsimUserspaceManaged", "ModemSimulator" }.Where(k => IsFeatureOn(features, k)).ToArray();
            var netState = !hasAdvFeatures ? DeviceCapabilityState.Unknown
                : (netFlags.Length > 0 ? DeviceCapabilityState.Supported : DeviceCapabilityState.Unavailable);
            list.Add(new DeviceCapabilityAssessment(
                DriverCapabilityDomain.VirtualNetwork, netState, DeviceCapabilityState.NotTested, netFlags,
                netFlags.Length > 0 ? $"Declared network driver features=[{string.Join(", ", netFlags)}]." : "No virtual network feature flags found."));

            // 3. Graphics
            var gfxFlags = new[] { "HostComposition", "GLDMA", "GLDirectMem", "GrallocSync", "GLESDynamicVersion" }.Where(k => IsFeatureOn(features, k)).ToArray();
            DeviceCapabilityState gfxState;
            string gfxEvidence;
            if (!hasAdvFeatures)
            {
                gfxState = DeviceCapabilityState.Unknown;
                gfxEvidence = "advancedFeatures.ini missing; guest graphics driver features unknown.";
            }
            else if (gfxFlags.Length == 0)
            {
                gfxState = DeviceCapabilityState.Unavailable;
                gfxEvidence = "No hardware-accelerated guest graphics feature flags declared.";
            }
            else if (gfxRep is not null && gfxRep.OverallGraphicsState == GraphicsBackendState.Available)
            {
                gfxState = DeviceCapabilityState.Supported;
                gfxEvidence = $"Host DXGI GPU available ({gfxRep.RecommendedBackend}); guest features=[{string.Join(", ", gfxFlags)}].";
            }
            else
            {
                gfxState = DeviceCapabilityState.Configured;
                gfxEvidence = $"Guest graphics features declared=[{string.Join(", ", gfxFlags)}]; host GPU status={gfxRep?.OverallGraphicsState.ToString() ?? "NotEvaluated"}.";
            }
            list.Add(new DeviceCapabilityAssessment(
                DriverCapabilityDomain.Graphics, gfxState, DeviceCapabilityState.NotTested, gfxFlags, gfxEvidence));

            // 4. Audio
            var audioFlags = new[] { "VirtioSndCard" }.Where(k => IsFeatureOn(features, k)).ToArray();
            var audioState = !hasAdvFeatures ? DeviceCapabilityState.Unknown
                : (audioFlags.Length > 0 ? DeviceCapabilityState.Supported : DeviceCapabilityState.Configured);
            list.Add(new DeviceCapabilityAssessment(
                DriverCapabilityDomain.Audio, audioState, DeviceCapabilityState.NotTested, audioFlags,
                audioFlags.Length > 0 ? "VirtioSndCard declared in advancedFeatures.ini." : "VirtioSndCard not declared; legacy audio emulation assumed."));

            // 5. Input
            var inputFlags = new[] { "VirtioInput" }.Where(k => IsFeatureOn(features, k)).ToArray();
            var inputState = !hasAdvFeatures ? DeviceCapabilityState.Unknown
                : (inputFlags.Length > 0 ? DeviceCapabilityState.Supported : DeviceCapabilityState.Configured);
            list.Add(new DeviceCapabilityAssessment(
                DriverCapabilityDomain.Input, inputState, DeviceCapabilityState.NotTested, inputFlags,
                inputFlags.Length > 0 ? "VirtioInput declared in advancedFeatures.ini." : "VirtioInput not declared; legacy input fallback."));

            // 6. USB Development Interface (ADB Transport)
            bool adbReady = sdkCaps.PlatformToolsState == CapabilityState.Available;
            var usbState = adbReady ? DeviceCapabilityState.Supported : DeviceCapabilityState.Unavailable;
            string usbEvidence = adbReady
                ? $"Host Platform-Tools ADB {sdkCaps.PlatformToolsVersion} available for USB/ADB development bridge."
                : "Android SDK Platform-Tools (adb.exe) unavailable on host.";
            list.Add(new DeviceCapabilityAssessment(
                DriverCapabilityDomain.UsbDevelopmentInterface, usbState, DeviceCapabilityState.NotTested,
                adbReady ? new[] { "ADB" } : Array.Empty<string>(), usbEvidence));

            // 7. Device Communication (VirtIO Vsock / Pipe / Logcat)
            var commFlags = new[] { "VirtioVsockPipe", "VirtconsoleLogcat", "RefCountPipe", "LogcatPipe" }.Where(k => IsFeatureOn(features, k)).ToArray();
            var commState = !hasAdvFeatures ? DeviceCapabilityState.Unknown
                : (commFlags.Length > 0 ? DeviceCapabilityState.Supported : DeviceCapabilityState.Unavailable);
            string avdNote = avdCfg is not null ? $" (AVD={avdCfg.AvdName})" : string.Empty;
            list.Add(new DeviceCapabilityAssessment(
                DriverCapabilityDomain.DeviceCommunication, commState, DeviceCapabilityState.NotTested, commFlags,
                commFlags.Length > 0 ? $"Declared host-guest communication interfaces=[{string.Join(", ", commFlags)}]{avdNote}." : "No VirtIO/pipe communication flags declared."));

            return list;
        }

        private static string BuildVersionKey(string dir, string? avdSha)
        {
            string adv = Path.Combine(dir, "advancedFeatures.ini");
            long advTicks = File.Exists(adv) ? File.GetLastWriteTimeUtc(adv).Ticks : 0;
            string sp = Path.Combine(dir, "source.properties");
            long spTicks = File.Exists(sp) ? File.GetLastWriteTimeUtc(sp).Ticks : 0;
            string kr = Path.Combine(dir, "kernel-ranchu");
            long krTicks = File.Exists(kr) ? File.GetLastWriteTimeUtc(kr).Ticks : 0;
            return $"{advTicks}|{spTicks}|{krTicks}|{avdSha}";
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

