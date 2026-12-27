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
    public sealed record BinderAidlContractValidation(
        bool IsValid,
        DeviceCapabilityState InterfaceState,
        string? PackageName,
        string? InterfaceName,
        IReadOnlyList<string> DeclaredMethods,
        bool EnforcesAuthorizedNamespace,
        bool HasBoundedPayloadPolicy,
        string Evidence,
        IReadOnlyList<string> Errors);

    public sealed record BinderIpcBenchmarkMetrics(
        bool ExecutedOnLiveGuest,
        double? RequestLatencyMs,
        double? ResponseLatencyMs,
        int? SyntheticPayloadBytes,
        double? AuthorizedThroughputOpsPerSec,
        long? ManagedOverheadBytes,
        bool? CleanupVerified,
        string StatusNote);

    public sealed record BinderIpcCompatibilityReport(
        string SystemImagePath,
        KernelVerificationStatus OverallStaticStatus,
        DeviceCapabilityState KernelBinderCapability,
        DeviceCapabilityState UserspaceBinderCompatibility,
        DeviceCapabilityState AuthorizedServiceAvailability,
        DeviceCapabilityState InterfaceCompatibility,
        DeviceCapabilityState RuntimeVerificationState,
        ImageProvenanceStatus ImageProvenance,
        bool PermissionIsolationEnforced,
        BinderAidlContractValidation? AidlContract,
        BinderIpcBenchmarkMetrics RuntimeBenchmark,
        bool LowMemoryBackpressureActive,
        bool BackgroundWorkDeferred,
        IReadOnlyList<string> Warnings,
        IReadOnlyList<string> Errors,
        DateTimeOffset VerifiedAtUtc,
        long VerificationDurationMs);

    /// <summary>
    /// L3.3 — Host-Side Binder IPC Architecture &amp; Compatibility Validation Service.
    /// Note: Validates static kernel/image provenance, authorized AIDL interface contracts, and permission boundaries
    /// from the Windows host (C#). Actual Binder driver (/dev/binder) transaction tests run strictly inside a live
    /// Android Guest using the project-owned AndroidBinderFixture APK when Host Admission allows.
    /// Never claims Binder driver is active solely from Android API level or kernel version.
    /// </summary>
    public sealed class BinderIpcValidationService : IDisposable
    {
        public const string AuthorizedPackagePrefix = "com.androidsynccontrol.qa.";
        public const int MaxSafeBinderTestPayloadBytes = 64 * 1024; // 64 KB cap (well below 1 MB Binder buffer)
        private const int MaxCacheEntries = 64;
        private const long MaxAidlFileBytes = 64 * 1024;

        private static readonly Regex BlockCommentRegex = new(@"/\*[\s\S]*?\*/", RegexOptions.Compiled);
        private static readonly Regex LineCommentRegex = new(@"//[^\r\n]*", RegexOptions.Compiled);
        private static readonly Regex PackageRegex = new(@"^\s*package\s+(?<pkg>[a-zA-Z0-9_.]+)\s*;", RegexOptions.Multiline | RegexOptions.Compiled);
        private static readonly Regex InterfaceRegex = new(@"\binterface\s+(?<iface>[A-Za-z_][A-Za-z0-9_]*)\s*\{(?<body>[\s\S]*?)\}", RegexOptions.Compiled);
        private static readonly Regex MethodRegex = new(@"(?<ret>[A-Za-z0-9_<>\[\].]+)\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*\([^)]*\)\s*;", RegexOptions.Compiled);

        private readonly DeviceDriverCompatibilityService _driverCompatibility;
        private readonly AndroidSdkDiscoveryService _sdkDiscovery;
        private readonly HostInfrastructureController? _hostController;

        private readonly SemaphoreSlim _singleFlightGate = new(1, 1);
        private readonly ConcurrentDictionary<string, (string VersionKey, BinderIpcCompatibilityReport Report)> _cache =
            new(StringComparer.OrdinalIgnoreCase);

        private int _evaluationsExecuted;
        private int _cacheHits;
        private int _disposed;

        public int EvaluationsExecuted => Volatile.Read(ref _evaluationsExecuted);
        public int CacheHits => Volatile.Read(ref _cacheHits);

        public BinderIpcValidationService(
            DeviceDriverCompatibilityService driverCompatibility,
            AndroidSdkDiscoveryService sdkDiscovery,
            HostInfrastructureController? hostController = null)
        {
            _driverCompatibility = driverCompatibility ?? throw new ArgumentNullException(nameof(driverCompatibility));
            _sdkDiscovery = sdkDiscovery ?? throw new ArgumentNullException(nameof(sdkDiscovery));
            _hostController = hostController;
        }

        public void InvalidateCache() => _cache.Clear();

        /// <summary>
        /// Enforces strict permission isolation: only project-owned QA Binder services under
        /// 'com.androidsynccontrol.qa.' are permitted for automated IPC testing.
        /// Rejects any attempt to target third-party or unauthorized system services.
        /// </summary>
        public static bool IsAuthorizedTargetService(string? serviceComponentOrPackage, out string reason)
        {
            if (string.IsNullOrWhiteSpace(serviceComponentOrPackage))
            {
                reason = "Permission denied: target Binder service identifier is empty.";
                return false;
            }

            string trimmed = serviceComponentOrPackage.Trim();
            if (!trimmed.StartsWith(AuthorizedPackagePrefix, StringComparison.Ordinal))
            {
                reason = $"Permission denied: service '{trimmed}' is outside authorized project-owned QA namespace '{AuthorizedPackagePrefix}'.";
                return false;
            }

            reason = $"Authorized project-owned QA Binder target '{trimmed}'.";
            return true;
        }

        /// <summary>
        /// Validates a project-owned AIDL interface file (read-only, bounded 64 KB read).
        /// Verifies syntax structure, authorized namespace, and bounded payload policy.
        /// </summary>
        public static BinderAidlContractValidation ValidateAidlContractFile(string aidlFilePath, int configuredMaxPayloadBytes = 16 * 1024)
        {
            var errors = new List<string>();
            if (string.IsNullOrWhiteSpace(aidlFilePath) || aidlFilePath.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || !File.Exists(aidlFilePath))
            {
                return new BinderAidlContractValidation(
                    IsValid: false,
                    InterfaceState: DeviceCapabilityState.Unavailable,
                    PackageName: null,
                    InterfaceName: null,
                    DeclaredMethods: Array.Empty<string>(),
                    EnforcesAuthorizedNamespace: false,
                    HasBoundedPayloadPolicy: false,
                    Evidence: $"AIDL contract file not found: '{aidlFilePath}'.",
                    Errors: new[] { "AIDL interface contract file is missing." });
            }

            var fi = new FileInfo(aidlFilePath);
            if (fi.Length == 0 || fi.Length > MaxAidlFileBytes)
            {
                return new BinderAidlContractValidation(
                    false, DeviceCapabilityState.Unavailable, null, null, Array.Empty<string>(), false, false,
                    $"AIDL file size ({fi.Length} B) out of safe bounds (1..{MaxAidlFileBytes} B).",
                    new[] { "AIDL contract file is empty or exceeds size safety bound." });
            }

            string rawContent = File.ReadAllText(aidlFilePath);
            string content = LineCommentRegex.Replace(BlockCommentRegex.Replace(rawContent, " "), string.Empty);
            var pkgMatch = PackageRegex.Match(content);
            var ifaceMatch = InterfaceRegex.Match(content);

            string? pkg = pkgMatch.Success ? pkgMatch.Groups["pkg"].Value : null;
            string? iface = ifaceMatch.Success ? ifaceMatch.Groups["iface"].Value : null;
            string ifaceBody = ifaceMatch.Success ? ifaceMatch.Groups["body"].Value : string.Empty;

            if (string.IsNullOrWhiteSpace(pkg))
                errors.Add("AIDL contract missing valid 'package' declaration.");
            if (string.IsNullOrWhiteSpace(iface))
                errors.Add("AIDL contract missing valid 'interface' declaration.");

            bool authorizedNs = !string.IsNullOrWhiteSpace(pkg) &&
                                (string.Equals(pkg, AuthorizedPackagePrefix.TrimEnd('.'), StringComparison.Ordinal) ||
                                 pkg.StartsWith(AuthorizedPackagePrefix, StringComparison.Ordinal));
            if (!authorizedNs)
                errors.Add($"AIDL package '{pkg ?? "(none)"}' violates authorized project-owned namespace '{AuthorizedPackagePrefix}'.");

            bool boundedPayload = configuredMaxPayloadBytes is > 0 and <= MaxSafeBinderTestPayloadBytes;
            if (!boundedPayload)
                errors.Add($"Configured test payload size ({configuredMaxPayloadBytes} B) exceeds safe Binder test cap ({MaxSafeBinderTestPayloadBytes} B).");

            var methods = MethodRegex.Matches(ifaceBody)
                .Select(m => m.Groups["name"].Value)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (methods.Count == 0)
                errors.Add("AIDL interface declares zero IPC methods.");

            bool valid = errors.Count == 0;
            return new BinderAidlContractValidation(
                IsValid: valid,
                InterfaceState: valid ? DeviceCapabilityState.Supported : DeviceCapabilityState.Unavailable,
                PackageName: pkg,
                InterfaceName: iface,
                DeclaredMethods: methods.AsReadOnly(),
                EnforcesAuthorizedNamespace: authorizedNs,
                HasBoundedPayloadPolicy: boundedPayload,
                Evidence: valid
                    ? $"Validated AIDL '{pkg}.{iface}' ({methods.Count} methods, payload cap {configuredMaxPayloadBytes} B)."
                    : $"AIDL validation failed: {string.Join("; ", errors)}",
                Errors: errors.AsReadOnly());
        }

        /// <summary>
        /// Evaluates static Binder IPC architecture compatibility, provenance, AIDL interface contract,
        /// and permission boundaries for a system image (read-only, single-flight cached).
        /// RuntimeVerificationState ALWAYS remains NotTested until executed in a live Android Guest.
        /// </summary>
        public async Task<BinderIpcCompatibilityReport> EvaluateSystemImageAsync(
            string systemImageDir,
            string? aidlContractPath = null,
            string? targetServiceName = null,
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
                return new BinderIpcCompatibilityReport(
                    SystemImagePath: systemImageDir,
                    OverallStaticStatus: KernelVerificationStatus.NotTested,
                    KernelBinderCapability: DeviceCapabilityState.NotTested,
                    UserspaceBinderCompatibility: DeviceCapabilityState.NotTested,
                    AuthorizedServiceAvailability: DeviceCapabilityState.NotTested,
                    InterfaceCompatibility: DeviceCapabilityState.NotTested,
                    RuntimeVerificationState: DeviceCapabilityState.NotTested,
                    ImageProvenance: ImageProvenanceStatus.UnverifiedImage,
                    PermissionIsolationEnforced: true,
                    AidlContract: null,
                    RuntimeBenchmark: CreateNotTestedBenchmark("Background evaluation deferred due to high host memory pressure."),
                    LowMemoryBackpressureActive: true,
                    BackgroundWorkDeferred: true,
                    Warnings: new[] { "Background Binder IPC compatibility evaluation deferred due to high host memory pressure." },
                    Errors: Array.Empty<string>(),
                    VerifiedAtUtc: DateTimeOffset.UtcNow,
                    VerificationDurationMs: sw.ElapsedMilliseconds);
            }

            string normalizedDir = Path.GetFullPath(systemImageDir);
            string cacheKey = $"{normalizedDir}|{aidlContractPath}|{targetServiceName}";

            await _singleFlightGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                ct.ThrowIfCancellationRequested();

                string versionKey = BuildVersionKey(normalizedDir, aidlContractPath, targetServiceName);
                if (!forceRefresh &&
                    _cache.TryGetValue(cacheKey, out var cached) &&
                    string.Equals(cached.VersionKey, versionKey, StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref _cacheHits);
                    return cached.Report;
                }

                Interlocked.Increment(ref _evaluationsExecuted);
                var report = await ExecuteEvaluationCoreAsync(normalizedDir, aidlContractPath, targetServiceName, lowMemory, forceRefresh, ct).ConfigureAwait(false);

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

        public async Task<IReadOnlyList<BinderIpcCompatibilityReport>> EvaluateAllInstalledSystemImagesAsync(
            string? aidlContractPath = null,
            bool forceRefresh = false,
            CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ct.ThrowIfCancellationRequested();

            var sdkCaps = await _sdkDiscovery.DiscoverAsync(forceRefresh: false, ct: ct).ConfigureAwait(false);
            var list = new List<BinderIpcCompatibilityReport>(sdkCaps.InstalledSystemImages.Count);
            foreach (var img in sdkCaps.InstalledSystemImages)
            {
                ct.ThrowIfCancellationRequested();
                var rep = await EvaluateSystemImageAsync(img.InstallPath, aidlContractPath, forceRefresh: forceRefresh, ct: ct).ConfigureAwait(false);
                list.Add(rep);
            }
            return list.AsReadOnly();
        }

        private async Task<BinderIpcCompatibilityReport> ExecuteEvaluationCoreAsync(
            string systemImageDir,
            string? aidlContractPath,
            string? targetServiceName,
            bool lowMemory,
            bool forceRefresh,
            CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();
            var warnings = new List<string>();
            var errors = new List<string>();

            // 1. Permission boundary enforcement (if a target service was requested)
            bool permissionEnforced = true;
            if (!string.IsNullOrWhiteSpace(targetServiceName) &&
                !IsAuthorizedTargetService(targetServiceName, out string permReason))
            {
                permissionEnforced = false;
                errors.Add(permReason);
            }

            // 2. Reuse L3.2 DeviceDriverCompatibility + L2.1 SDK discovery (zero duplicate scans)
            var drvTask = _driverCompatibility.EvaluateSystemImageAsync(systemImageDir, forceRefresh: forceRefresh, ct: ct);
            var sdkTask = _sdkDiscovery.DiscoverAsync(forceRefresh: false, ct: ct);
            await Task.WhenAll(drvTask, sdkTask).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            var drvRep = await drvTask.ConfigureAwait(false);
            var sdkCaps = await sdkTask.ConfigureAwait(false);

            // 3. Kernel Binder Capability — NEVER claim Supported/RuntimeVerified solely from API level or kernel version!
            DeviceCapabilityState kernelBinderState;
            if (drvRep.KernelReport.OverallStaticStatus == KernelVerificationStatus.Invalid)
            {
                kernelBinderState = DeviceCapabilityState.Unavailable;
                errors.Add("Kernel image invalid or missing; Kernel Binder capability unavailable.");
            }
            else if (drvRep.KernelReport.OverallStaticStatus == KernelVerificationStatus.Unsupported)
            {
                kernelBinderState = DeviceCapabilityState.Unavailable;
                errors.Add("Kernel architecture/version unsupported; Kernel Binder capability unavailable.");
            }
            else if (drvRep.KmiCompatibility.Status == KernelVerificationStatus.Valid)
            {
                // Android GKI images include standard Binder IPC, but actual /dev/binder runtime binding is NOT verified statically
                kernelBinderState = DeviceCapabilityState.Configured;
                warnings.Add($"GKI kernel metadata ({drvRep.KmiCompatibility.ParsedGkiRelease}) present, but live /dev/binder kernel driver execution is NotTested until Guest boots.");
            }
            else
            {
                kernelBinderState = DeviceCapabilityState.Unknown;
                warnings.Add("Kernel GKI/KMI metadata unavailable; Kernel Binder configuration cannot be inferred statically.");
            }

            // 4. Userspace Binder Compatibility (requires verified system.img + ramdisk + source.properties)
            DeviceCapabilityState userspaceState;
            if (drvRep.KernelReport.SystemImageCompatibilityStatus == KernelVerificationStatus.Invalid)
            {
                userspaceState = DeviceCapabilityState.Unavailable;
                errors.Add("System image artifacts incomplete; userspace Binder compatibility unavailable.");
            }
            else if (drvRep.KernelReport.SystemImageCompatibilityStatus == KernelVerificationStatus.Valid)
            {
                userspaceState = DeviceCapabilityState.Configured;
            }
            else
            {
                userspaceState = DeviceCapabilityState.Unknown;
                warnings.Add("System image metadata incomplete; userspace Binder compatibility is Unknown.");
            }

            // 5. Image provenance awareness
            if (drvRep.ProvenanceStatus == ImageProvenanceStatus.ModifiedOrUnknownProvenance)
                warnings.Add("System image provenance is ModifiedOrUnknown; Binder QA results on this image are excluded from clean baseline acceptance.");
            else if (drvRep.ProvenanceStatus == ImageProvenanceStatus.UnverifiedImage)
                warnings.Add("System image provenance is Unverified.");

            // 6. AIDL Interface Contract Validation
            BinderAidlContractValidation? aidlValidation = null;
            DeviceCapabilityState ifaceState;
            if (!string.IsNullOrWhiteSpace(aidlContractPath))
            {
                aidlValidation = ValidateAidlContractFile(aidlContractPath);
                ifaceState = aidlValidation.InterfaceState;
                if (!aidlValidation.IsValid)
                    errors.AddRange(aidlValidation.Errors);
            }
            else
            {
                ifaceState = DeviceCapabilityState.Unknown;
                warnings.Add("No AIDL contract file supplied; interface compatibility is Unknown.");
            }

            // 7. Authorized Service Availability (host-side readiness: permission valid + AIDL valid + ADB available; live binding is NotTested)
            DeviceCapabilityState authSvcState;
            if (!permissionEnforced)
            {
                authSvcState = DeviceCapabilityState.Unavailable;
            }
            else if (aidlValidation is { IsValid: true } && sdkCaps.PlatformToolsState == CapabilityState.Available)
            {
                authSvcState = DeviceCapabilityState.Configured;
            }
            else if (aidlValidation is { IsValid: false })
            {
                authSvcState = DeviceCapabilityState.Unavailable;
            }
            else
            {
                authSvcState = DeviceCapabilityState.Unknown;
            }

            // 8. Overall static compatibility status (strictly distinct from RuntimeVerificationState = NotTested!)
            KernelVerificationStatus overallStatic;
            if (!permissionEnforced ||
                kernelBinderState == DeviceCapabilityState.Unavailable ||
                userspaceState == DeviceCapabilityState.Unavailable ||
                (aidlValidation is not null && !aidlValidation.IsValid))
            {
                overallStatic = drvRep.OverallStaticCompatibility == KernelVerificationStatus.Unsupported
                    ? KernelVerificationStatus.Unsupported
                    : KernelVerificationStatus.Invalid;
            }
            else if (drvRep.OverallStaticCompatibility == KernelVerificationStatus.Unsupported)
            {
                overallStatic = KernelVerificationStatus.Unsupported;
            }
            else if (kernelBinderState == DeviceCapabilityState.Unknown ||
                     userspaceState == DeviceCapabilityState.Unknown ||
                     ifaceState == DeviceCapabilityState.Unknown)
            {
                overallStatic = KernelVerificationStatus.Unknown;
            }
            else
            {
                overallStatic = KernelVerificationStatus.Valid;
            }

            sw.Stop();
            return new BinderIpcCompatibilityReport(
                SystemImagePath: systemImageDir,
                OverallStaticStatus: overallStatic,
                KernelBinderCapability: kernelBinderState,
                UserspaceBinderCompatibility: userspaceState,
                AuthorizedServiceAvailability: authSvcState,
                InterfaceCompatibility: ifaceState,
                RuntimeVerificationState: DeviceCapabilityState.NotTested,
                ImageProvenance: drvRep.ProvenanceStatus,
                PermissionIsolationEnforced: permissionEnforced,
                AidlContract: aidlValidation,
                RuntimeBenchmark: CreateNotTestedBenchmark("Live Android Guest blocked by Host Admission; Binder APK runtime benchmark NOT MEASURED."),
                LowMemoryBackpressureActive: lowMemory,
                BackgroundWorkDeferred: false,
                Warnings: warnings.Distinct(StringComparer.Ordinal).ToList().AsReadOnly(),
                Errors: errors.Distinct(StringComparer.Ordinal).ToList().AsReadOnly(),
                VerifiedAtUtc: DateTimeOffset.UtcNow,
                VerificationDurationMs: sw.ElapsedMilliseconds);
        }

        private static BinderIpcBenchmarkMetrics CreateNotTestedBenchmark(string note)
            => new(false, null, null, null, null, null, null, note);

        private static string BuildVersionKey(string dir, string? aidlPath, string? targetService)
        {
            string sp = Path.Combine(dir, "source.properties");
            long spTicks = File.Exists(sp) ? File.GetLastWriteTimeUtc(sp).Ticks : 0;
            long aidlTicks = !string.IsNullOrWhiteSpace(aidlPath) && File.Exists(aidlPath)
                ? File.GetLastWriteTimeUtc(aidlPath).Ticks
                : 0;
            return $"{spTicks}|{aidlTicks}|{targetService}";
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
