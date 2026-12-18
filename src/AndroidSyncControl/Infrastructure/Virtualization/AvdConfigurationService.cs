using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Host.Resources;
using AndroidSyncControl.Infrastructure.Host.Storage;

namespace AndroidSyncControl.Infrastructure.Virtualization
{
    public enum AvdValidationStatus
    {
        Unknown = 0,
        Valid = 1,
        Invalid = 2,
        Unsupported = 3,
        RuntimeBlocked = 4,
    }

    public sealed record AvdIniParseResult(
        bool Exists,
        bool IsMalformed,
        IReadOnlyDictionary<string, string> Values,
        IReadOnlyList<string> DuplicateKeys,
        IReadOnlyList<string> MalformedLines,
        IReadOnlyList<string> RawLines,
        string? FileSha256);

    public sealed record ParsedAvdConfiguration(
        string AvdName,
        string RootIniPath,
        string? DataDirPath,
        string? ConfigIniPath,
        bool HasConfigIni,
        string? TargetApi,
        string? SystemImageRelPath,
        string? ResolvedSystemImagePath,
        string? GuestAbi,
        string? CpuArch,
        int? ConfiguredRamMb,
        int? ConfiguredVcpuCores,
        int? DisplayWidthPx,
        int? DisplayHeightPx,
        int? DisplayDensityDpi,
        long? DataPartitionSizeMb,
        string? GpuEnabled,
        string? GpuMode,
        IReadOnlyDictionary<string, string> UnknownKeys,
        IReadOnlyList<string> ParseWarnings,
        IReadOnlyList<string> ParseErrors,
        string? ConfigSha256);

    public sealed record AvdResourceEvaluation(
        int? RequestedRamMb,
        int? RequestedVcpuCores,
        int? RecommendedRamMb,
        int? RecommendedVcpuCores,
        int MinSupportedRamMb,
        int MaxSupportedRamMb,
        int MaxSupportedVcpuCores,
        AdmissionDecision? CurrentHostMemoryAdmission,
        string? CurrentHostAdmissionReason);

    public sealed record AvdSnapshotCompatibility(
        int TotalSnapshotsFound,
        int CompatibleSnapshots,
        int IncompatibleSnapshots,
        bool CleanBootRecommended,
        IReadOnlyList<string> Diagnostics);

    public sealed record AvdValidationReport(
        string AvdName,
        AvdValidationStatus OverallStatus,
        AvdValidationStatus ConfigurationStatus,
        AvdValidationStatus ImageCompatibilityStatus,
        AvdValidationStatus ArchitectureCompatibilityStatus,
        AvdValidationStatus ResourceCompatibilityStatus,
        CapabilityState HypervisorStatus,
        CapabilityState GraphicsStatus,
        string? RecommendedGraphicsBackend,
        ParsedAvdConfiguration Configuration,
        AvdResourceEvaluation ResourceEvaluation,
        HostAdmissionResult? HostAdmission,
        AvdSnapshotCompatibility SnapshotCompatibility,
        IReadOnlyList<string> Warnings,
        IReadOnlyList<string> Errors,
        DateTimeOffset ValidatedAtUtc);

    /// <summary>
    /// L2.2 — Standard AVD Configuration Engineering.
    /// Safe INI parser, read-only compatibility &amp; resource validator, version-aware metadata cache,
    /// snapshot compatibility checker, and explicit atomic config update with backup/rollback.
    /// Zero hardcoded AVD names or machine paths; never mutates unmanaged AVDs.
    /// </summary>
    public sealed class AvdConfigurationService
    {
        private const long MaxIniFileBytes = 1024 * 1024; // 1 MB safety cap

        private static readonly HashSet<string> KnownConfigKeys = new(StringComparer.OrdinalIgnoreCase)
        {
            "avd.ini.displayname", "avd.ini.encoding", "AvdId",
            "image.sysdir.1", "abi.type", "hw.cpu.arch", "hw.cpu.ncore",
            "hw.ramSize", "hw.lcd.width", "hw.lcd.height", "hw.lcd.density",
            "disk.dataPartition.size", "sdcard.size", "hw.gpu.enabled", "hw.gpu.mode",
            "tag.id", "tag.display", "target",
        };

        private static readonly HashSet<string> KnownGpuModes = new(StringComparer.OrdinalIgnoreCase)
        {
            "auto", "host", "angle_indirect", "swiftshader_indirect", "guest", "off",
        };

        private readonly AndroidSdkDiscoveryService _sdkDiscovery;
        private readonly HostInfrastructureController? _hostController;
        private readonly ConcurrentDictionary<string, (string CacheVersionKey, AvdValidationReport Report)> _validationCache =
            new(StringComparer.OrdinalIgnoreCase);

        public int ValidationCacheCount => _validationCache.Count;

        public AvdConfigurationService(
            AndroidSdkDiscoveryService sdkDiscovery,
            HostInfrastructureController? hostController = null)
        {
            _sdkDiscovery = sdkDiscovery ?? throw new ArgumentNullException(nameof(sdkDiscovery));
            _hostController = hostController;
        }

        public void InvalidateCache() => _validationCache.Clear();

        /// <summary>
        /// Safely parses an Android Emulator INI file without mutating unknown keys.
        /// Detects missing files, oversized files, malformed lines, and duplicate keys.
        /// </summary>
        public static AvdIniParseResult ParseIniFileSafe(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath) || filePath.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || !File.Exists(filePath))
            {
                return new AvdIniParseResult(
                    Exists: false,
                    IsMalformed: false,
                    Values: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                    DuplicateKeys: Array.Empty<string>(),
                    MalformedLines: Array.Empty<string>(),
                    RawLines: Array.Empty<string>(),
                    FileSha256: null);
            }

            var fi = new FileInfo(filePath);
            if (fi.Length > MaxIniFileBytes)
            {
                return new AvdIniParseResult(
                    Exists: true,
                    IsMalformed: true,
                    Values: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                    DuplicateKeys: Array.Empty<string>(),
                    MalformedLines: new[] { $"INI file exceeds safety bound ({fi.Length} bytes > {MaxIniFileBytes} bytes)." },
                    RawLines: Array.Empty<string>(),
                    FileSha256: null);
            }

            byte[] rawBytes = File.ReadAllBytes(filePath);
            string sha = Convert.ToHexString(SHA256.HashData(rawBytes)).ToLowerInvariant();
            string content = Encoding.UTF8.GetString(rawBytes);

            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var duplicates = new List<string>();
            var malformed = new List<string>();
            var rawLines = new List<string>();

            using var reader = new StringReader(content);
            string? line;
            int lineNo = 0;
            while ((line = reader.ReadLine()) is not null)
            {
                lineNo++;
                rawLines.Add(line);
                string trimmed = line.Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith('#') || trimmed.StartsWith(';'))
                    continue;

                int eq = line.IndexOf('=');
                if (eq <= 0)
                {
                    malformed.Add($"Line {lineNo}: missing '=' delimiter ('{trimmed}').");
                    continue;
                }

                string key = line[..eq].Trim();
                string val = line[(eq + 1)..].Trim();
                if (key.Length == 0)
                {
                    malformed.Add($"Line {lineNo}: empty configuration key.");
                    continue;
                }

                if (values.ContainsKey(key))
                    duplicates.Add(key);

                values[key] = val;
            }

            bool isMalformed = malformed.Count > 0 && values.Count == 0;
            return new AvdIniParseResult(
                Exists: true,
                IsMalformed: isMalformed,
                Values: values,
                DuplicateKeys: duplicates.AsReadOnly(),
                MalformedLines: malformed.AsReadOnly(),
                RawLines: rawLines.AsReadOnly(),
                FileSha256: sha);
        }

        /// <summary>
        /// Discovers and validates all AVDs known to AndroidSdkDiscoveryService (read-only).
        /// </summary>
        public async Task<IReadOnlyList<AvdValidationReport>> ValidateAllDiscoveredAvdsAsync(
            bool forceRefresh = false,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            var caps = await _sdkDiscovery.DiscoverAsync(forceRefresh: forceRefresh, ct: ct).ConfigureAwait(false);
            var reports = new List<AvdValidationReport>(caps.AvailableAvds.Count);

            foreach (var avd in caps.AvailableAvds)
            {
                ct.ThrowIfCancellationRequested();
                var report = await ValidateAvdAsync(avd, caps, forceRefresh, ct).ConfigureAwait(false);
                reports.Add(report);
            }

            return reports.AsReadOnly();
        }

        /// <summary>
        /// Validates a single AVD by its root .ini path (read-only, version-aware cached).
        /// Never modifies config.ini or launches the AVD.
        /// </summary>
        public async Task<AvdValidationReport> ValidateAvdIniPathAsync(
            string rootIniPath,
            bool forceRefresh = false,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            var caps = await _sdkDiscovery.DiscoverAsync(forceRefresh: false, ct: ct).ConfigureAwait(false);
            string name = Path.GetFileNameWithoutExtension(rootIniPath);
            var rootIni = ParseIniFileSafe(rootIniPath);
            rootIni.Values.TryGetValue("path", out string? dataDir);
            rootIni.Values.TryGetValue("target", out string? target);

            string? cfgPath = !string.IsNullOrWhiteSpace(dataDir) ? Path.Combine(dataDir, "config.ini") : null;
            bool hasCfg = !string.IsNullOrWhiteSpace(cfgPath) && File.Exists(cfgPath);
            var info = new AvailableAvdInfo(name, rootIniPath, dataDir, target, null, hasCfg);

            return await ValidateAvdAsync(info, caps, forceRefresh, ct).ConfigureAwait(false);
        }

        private async Task<AvdValidationReport> ValidateAvdAsync(
            AvailableAvdInfo avd,
            VirtualizationEngineCapabilities sdkCaps,
            bool forceRefresh,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            // Version-aware cache key incorporates root .ini mtime, config.ini mtime, and SDK discovery timestamp
            string cacheVersion = BuildCacheVersionKey(avd, sdkCaps);
            if (!forceRefresh &&
                _validationCache.TryGetValue(avd.IniPath, out var cached) &&
                string.Equals(cached.CacheVersionKey, cacheVersion, StringComparison.Ordinal))
            {
                return cached.Report;
            }

            var warnings = new List<string>();
            var errors = new List<string>();

            // 1. Parse root .ini & config.ini safely
            var parsed = ParseAvdConfiguration(avd, sdkCaps.SdkRootPath);
            warnings.AddRange(parsed.ParseWarnings);
            errors.AddRange(parsed.ParseErrors);

            // 2. Configuration structural validity
            AvdValidationStatus configStatus = EvaluateConfigurationStatus(parsed, errors, warnings);

            // 3. Architecture compatibility (strictly based on parsed ABI, NEVER AVD name)
            AvdValidationStatus archStatus = EvaluateArchitectureCompatibility(parsed, sdkCaps, errors, warnings);

            // 4. System image compatibility (strictly based on resolved image path & installed SDK images)
            AvdValidationStatus imgStatus = EvaluateImageCompatibility(parsed, sdkCaps, errors, warnings);

            // 5. Resource validation & L1 Host Admission (NEVER auto-mutates AVD RAM/vCPU)
            var (resStatus, resEval, hostAdmission, graphicsStatus, recommendedGpu) =
                await EvaluateResourcesAndAdmissionAsync(parsed, sdkCaps, errors, warnings, ct).ConfigureAwait(false);

            // 6. Snapshot compatibility (read-only via L1 SnapshotIntegrityManager)
            var snapCompat = EvaluateSnapshotCompatibility(parsed, sdkCaps);
            warnings.AddRange(snapCompat.Diagnostics);

            // 7. Compute overall status without conflating technical validity with runtime resource blocking
            AvdValidationStatus overall;
            if (configStatus == AvdValidationStatus.Invalid)
            {
                overall = AvdValidationStatus.Invalid;
            }
            else if (archStatus == AvdValidationStatus.Unsupported || imgStatus == AvdValidationStatus.Unsupported)
            {
                overall = AvdValidationStatus.Unsupported;
            }
            else if (imgStatus == AvdValidationStatus.Invalid)
            {
                overall = AvdValidationStatus.Invalid;
            }
            else if (resStatus == AvdValidationStatus.Invalid)
            {
                overall = AvdValidationStatus.Invalid;
            }
            else if (sdkCaps.HypervisorState == CapabilityState.Unavailable ||
                     sdkCaps.HypervisorState == CapabilityState.Unsupported ||
                     (hostAdmission is not null && !hostAdmission.Allowed))
            {
                overall = AvdValidationStatus.RuntimeBlocked;
            }
            else if (imgStatus == AvdValidationStatus.Unknown || archStatus == AvdValidationStatus.Unknown)
            {
                overall = AvdValidationStatus.Unknown;
            }
            else
            {
                overall = AvdValidationStatus.Valid;
            }

            var report = new AvdValidationReport(
                AvdName: avd.Name,
                OverallStatus: overall,
                ConfigurationStatus: configStatus,
                ImageCompatibilityStatus: imgStatus,
                ArchitectureCompatibilityStatus: archStatus,
                ResourceCompatibilityStatus: resStatus,
                HypervisorStatus: sdkCaps.HypervisorState,
                GraphicsStatus: graphicsStatus,
                RecommendedGraphicsBackend: recommendedGpu,
                Configuration: parsed,
                ResourceEvaluation: resEval,
                HostAdmission: hostAdmission,
                SnapshotCompatibility: snapCompat,
                Warnings: warnings.AsReadOnly(),
                Errors: errors.AsReadOnly(),
                ValidatedAtUtc: DateTimeOffset.UtcNow);

            _validationCache[avd.IniPath] = (cacheVersion, report);
            return report;
        }

        /// <summary>
        /// Applies explicitly approved key updates to an owned AVD's config.ini with backup (.bak),
        /// unknown-key preservation, and atomic replacement. Refuses to touch unmanaged AVDs.
        /// </summary>
        public Task<bool> ApplyApprovedConfigUpdateAsync(
            string avdName,
            string avdDataDir,
            IReadOnlyDictionary<string, string> approvedUpdates,
            IReadOnlyCollection<string> ownedAvdNames,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(avdName)) throw new ArgumentException("AVD name is required.", nameof(avdName));
            if (ownedAvdNames is null || !ownedAvdNames.Contains(avdName, StringComparer.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException($"AVD '{avdName}' is outside managed ownership scope; mutation denied.");

            if (string.IsNullOrWhiteSpace(avdDataDir) || !Directory.Exists(avdDataDir))
                throw new DirectoryNotFoundException($"AVD directory not found: '{avdDataDir}'.");

            string cfgPath = Path.Combine(avdDataDir, "config.ini");
            if (!File.Exists(cfgPath))
                throw new FileNotFoundException($"config.ini not found for AVD '{avdName}'.", cfgPath);

            var parsed = ParseIniFileSafe(cfgPath);
            if (parsed.IsMalformed)
                throw new InvalidDataException($"Cannot update malformed config.ini for AVD '{avdName}'.");

            // Create verified backup before any modification
            string backupPath = cfgPath + ".bak";
            File.Copy(cfgPath, backupPath, overwrite: true);

            // Preserve all existing lines, comments, and unknown keys; update only explicitly approved keys
            var remaining = new Dictionary<string, string>(approvedUpdates, StringComparer.OrdinalIgnoreCase);
            var outputLines = new List<string>(parsed.RawLines.Count + remaining.Count);

            foreach (var rawLine in parsed.RawLines)
            {
                int eq = rawLine.IndexOf('=');
                if (eq > 0 && !rawLine.TrimStart().StartsWith('#') && !rawLine.TrimStart().StartsWith(';'))
                {
                    string key = rawLine[..eq].Trim();
                    if (remaining.TryGetValue(key, out string? newVal))
                    {
                        outputLines.Add($"{key}={newVal}");
                        remaining.Remove(key);
                        continue;
                    }
                }
                outputLines.Add(rawLine);
            }

            foreach (var kv in remaining)
                outputLines.Add($"{kv.Key}={kv.Value}");

            string newContent = string.Join("\n", outputLines) + "\n";
            SnapshotIntegrityManager.WriteAllTextAtomic(cfgPath, newContent);
            InvalidateCache();
            return Task.FromResult(true);
        }

        public bool TryRollbackConfig(string avdDataDir)
        {
            if (string.IsNullOrWhiteSpace(avdDataDir)) return false;
            string cfgPath = Path.Combine(avdDataDir, "config.ini");
            string backupPath = cfgPath + ".bak";
            if (!File.Exists(backupPath)) return false;

            var parsedBak = ParseIniFileSafe(backupPath);
            if (parsedBak.IsMalformed) return false;

            string content = File.ReadAllText(backupPath, Encoding.UTF8);
            SnapshotIntegrityManager.WriteAllTextAtomic(cfgPath, content);
            InvalidateCache();
            return true;
        }

        private static ParsedAvdConfiguration ParseAvdConfiguration(AvailableAvdInfo avd, string? sdkRoot)
        {
            var warnings = new List<string>();
            var errors = new List<string>();

            var rootIni = ParseIniFileSafe(avd.IniPath);
            if (!rootIni.Exists)
                errors.Add($"Root AVD .ini file not found: '{avd.IniPath}'.");
            else if (rootIni.IsMalformed)
                errors.Add($"Root AVD .ini file is malformed: '{avd.IniPath}'.");

            foreach (var dup in rootIni.DuplicateKeys)
                warnings.Add($"Duplicate key '{dup}' in '{Path.GetFileName(avd.IniPath)}'.");
            foreach (var bad in rootIni.MalformedLines)
                warnings.Add($"Root .ini: {bad}");

            string? dataDir = avd.DataDirPath;
            if (string.IsNullOrWhiteSpace(dataDir) && rootIni.Values.TryGetValue("path", out string? pathVal))
                dataDir = pathVal;

            string? targetApi = avd.Target;
            if (string.IsNullOrWhiteSpace(targetApi) && rootIni.Values.TryGetValue("target", out string? tgtVal))
                targetApi = tgtVal;

            if (string.IsNullOrWhiteSpace(dataDir) || dataDir.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            {
                errors.Add($"Invalid or missing AVD data directory path in '{Path.GetFileName(avd.IniPath)}'.");
            }
            else if (!Directory.Exists(dataDir))
            {
                errors.Add($"AVD data directory does not exist: '{dataDir}'.");
            }

            string? cfgPath = !string.IsNullOrWhiteSpace(dataDir) ? Path.Combine(dataDir, "config.ini") : null;
            var cfgIni = cfgPath is not null ? ParseIniFileSafe(cfgPath) : new AvdIniParseResult(false, false, new Dictionary<string, string>(), Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), null);

            if (!cfgIni.Exists)
                errors.Add($"Missing config.ini in AVD directory '{dataDir ?? "(null)"}'.");
            else if (cfgIni.IsMalformed)
                errors.Add($"Corrupted or malformed config.ini in '{dataDir}'.");

            foreach (var dup in cfgIni.DuplicateKeys)
                warnings.Add($"Duplicate key '{dup}' in config.ini (last value used).");
            foreach (var bad in cfgIni.MalformedLines)
                warnings.Add($"config.ini: {bad}");

            var vals = cfgIni.Values;
            vals.TryGetValue("image.sysdir.1", out string? sysImgRel);
            vals.TryGetValue("abi.type", out string? abi);
            vals.TryGetValue("hw.cpu.arch", out string? cpuArch);
            vals.TryGetValue("hw.gpu.enabled", out string? gpuEnabled);
            vals.TryGetValue("hw.gpu.mode", out string? gpuMode);

            int? ramMb = ParseOptionalSizeMb(vals, "hw.ramSize", errors);
            int? vcpu = ParseOptionalPositiveInt(vals, "hw.cpu.ncore", errors);
            int? lcdW = ParseOptionalPositiveInt(vals, "hw.lcd.width", errors);
            int? lcdH = ParseOptionalPositiveInt(vals, "hw.lcd.height", errors);
            int? lcdDpi = ParseOptionalPositiveInt(vals, "hw.lcd.density", errors);
            long? dataPartMb = ParseOptionalSizeMb(vals, "disk.dataPartition.size", errors);

            if (!string.IsNullOrWhiteSpace(gpuMode) && !KnownGpuModes.Contains(gpuMode))
                warnings.Add($"Unrecognized hw.gpu.mode value '{gpuMode}'.");

            // Resolve system image path safely against SDK root
            string? resolvedImgPath = null;
            if (!string.IsNullOrWhiteSpace(sysImgRel))
            {
                if (sysImgRel.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
                {
                    errors.Add($"Invalid characters in image.sysdir.1: '{sysImgRel}'.");
                }
                else if (Path.IsPathRooted(sysImgRel))
                {
                    resolvedImgPath = Path.GetFullPath(sysImgRel);
                }
                else if (!string.IsNullOrWhiteSpace(sdkRoot))
                {
                    string normalizedRel = sysImgRel.TrimEnd('/', '\\').Replace('/', Path.DirectorySeparatorChar);
                    resolvedImgPath = Path.GetFullPath(Path.Combine(sdkRoot, normalizedRel));
                }
            }

            // Preserve all unknown keys for transparency & safe round-tripping
            var unknown = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in vals)
            {
                if (!KnownConfigKeys.Contains(kv.Key))
                    unknown[kv.Key] = kv.Value;
            }

            return new ParsedAvdConfiguration(
                AvdName: avd.Name,
                RootIniPath: avd.IniPath,
                DataDirPath: dataDir,
                ConfigIniPath: cfgPath,
                HasConfigIni: cfgIni.Exists,
                TargetApi: targetApi,
                SystemImageRelPath: sysImgRel,
                ResolvedSystemImagePath: resolvedImgPath,
                GuestAbi: abi,
                CpuArch: cpuArch,
                ConfiguredRamMb: ramMb,
                ConfiguredVcpuCores: vcpu,
                DisplayWidthPx: lcdW,
                DisplayHeightPx: lcdH,
                DisplayDensityDpi: lcdDpi,
                DataPartitionSizeMb: dataPartMb,
                GpuEnabled: gpuEnabled,
                GpuMode: gpuMode,
                UnknownKeys: unknown,
                ParseWarnings: warnings.AsReadOnly(),
                ParseErrors: errors.AsReadOnly(),
                ConfigSha256: cfgIni.FileSha256);
        }

        private static AvdValidationStatus EvaluateConfigurationStatus(
            ParsedAvdConfiguration cfg,
            List<string> errors,
            List<string> warnings)
        {
            if (!cfg.HasConfigIni || errors.Count > 0)
                return AvdValidationStatus.Invalid;

            if (string.IsNullOrWhiteSpace(cfg.GuestAbi))
            {
                errors.Add("Missing required 'abi.type' in config.ini.");
                return AvdValidationStatus.Invalid;
            }

            if (cfg.ConfiguredRamMb.HasValue && cfg.ConfiguredRamMb.Value < 512)
            {
                errors.Add($"Configured hw.ramSize ({cfg.ConfiguredRamMb.Value} MB) is below minimum viable Android RAM (512 MB).");
                return AvdValidationStatus.Invalid;
            }

            if (cfg.ConfiguredVcpuCores.HasValue && cfg.ConfiguredVcpuCores.Value > 64)
            {
                errors.Add($"Configured hw.cpu.ncore ({cfg.ConfiguredVcpuCores.Value}) exceeds valid bounds (1..64).");
                return AvdValidationStatus.Invalid;
            }

            if (!cfg.ConfiguredRamMb.HasValue)
                warnings.Add("hw.ramSize not specified in config.ini; emulator default will apply.");
            if (!cfg.ConfiguredVcpuCores.HasValue)
                warnings.Add("hw.cpu.ncore not specified in config.ini; emulator default will apply.");

            return AvdValidationStatus.Valid;
        }

        private static AvdValidationStatus EvaluateArchitectureCompatibility(
            ParsedAvdConfiguration cfg,
            VirtualizationEngineCapabilities sdkCaps,
            List<string> errors,
            List<string> warnings)
        {
            if (sdkCaps.ArchitectureState == CapabilityState.Unsupported)
                return AvdValidationStatus.Unsupported;
            if (string.IsNullOrWhiteSpace(cfg.GuestAbi))
                return AvdValidationStatus.Unknown;

            // Explicitly warn if AVD name implies ARM bridge while ABI is x86_64 (never trust profile names as capability proof)
            if (cfg.AvdName.Contains("arm", StringComparison.OrdinalIgnoreCase) &&
                cfg.GuestAbi.StartsWith("x86", StringComparison.OrdinalIgnoreCase))
            {
                warnings.Add($"AVD name '{cfg.AvdName}' references ARM, but configured abi.type is '{cfg.GuestAbi}'; ARM64 native execution is not assumed from profile name.");
            }

            bool supported = sdkCaps.SupportedGuestAbis.Any(a =>
                string.Equals(a, cfg.GuestAbi, StringComparison.OrdinalIgnoreCase));

            if (!supported)
            {
                errors.Add($"Guest ABI '{cfg.GuestAbi}' is unsupported on host architecture '{sdkCaps.HostArchitecture}' (supported: {string.Join(", ", sdkCaps.SupportedGuestAbis)}).");
                return AvdValidationStatus.Unsupported;
            }

            return AvdValidationStatus.Valid;
        }

        private static AvdValidationStatus EvaluateImageCompatibility(
            ParsedAvdConfiguration cfg,
            VirtualizationEngineCapabilities sdkCaps,
            List<string> errors,
            List<string> warnings)
        {
            if (sdkCaps.SdkState != CapabilityState.Available)
            {
                warnings.Add("Cannot verify system image installation because Android SDK is unavailable.");
                return AvdValidationStatus.Unknown;
            }

            if (!string.IsNullOrWhiteSpace(cfg.ResolvedSystemImagePath))
            {
                if (!Directory.Exists(cfg.ResolvedSystemImagePath))
                {
                    errors.Add($"Configured system image directory not found: '{cfg.ResolvedSystemImagePath}'.");
                    return AvdValidationStatus.Invalid;
                }

                var match = sdkCaps.InstalledSystemImages.FirstOrDefault(img =>
                    string.Equals(Path.GetFullPath(img.InstallPath), cfg.ResolvedSystemImagePath, StringComparison.OrdinalIgnoreCase));
                if (match is not null)
                    return match.IsHostArchitectureCompatible ? AvdValidationStatus.Valid : AvdValidationStatus.Unsupported;

                return Directory.Exists(cfg.ResolvedSystemImagePath) ? AvdValidationStatus.Valid : AvdValidationStatus.Invalid;
            }

            // Fallback match by target API + Guest ABI when image.sysdir.1 is absent
            if (!string.IsNullOrWhiteSpace(cfg.TargetApi) && !string.IsNullOrWhiteSpace(cfg.GuestAbi))
            {
                var match = sdkCaps.InstalledSystemImages.FirstOrDefault(img =>
                    string.Equals(img.ApiLevel, cfg.TargetApi, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(img.Abi, cfg.GuestAbi, StringComparison.OrdinalIgnoreCase));
                if (match is not null)
                    return match.IsHostArchitectureCompatible ? AvdValidationStatus.Valid : AvdValidationStatus.Unsupported;

                errors.Add($"No installed system image matches target '{cfg.TargetApi}' and ABI '{cfg.GuestAbi}'.");
                return AvdValidationStatus.Invalid;
            }

            warnings.Add("AVD configuration lacks both 'image.sysdir.1' and 'target'; system image compatibility is Unknown.");
            return AvdValidationStatus.Unknown;
        }

        private async Task<(
            AvdValidationStatus ResourceStatus,
            AvdResourceEvaluation Evaluation,
            HostAdmissionResult? Admission,
            CapabilityState GraphicsState,
            string? RecommendedGpu)> EvaluateResourcesAndAdmissionAsync(
            ParsedAvdConfiguration cfg,
            VirtualizationEngineCapabilities sdkCaps,
            List<string> errors,
            List<string> warnings,
            CancellationToken ct)
        {
            var policy = _hostController?.Config.ResourcePolicy ?? new ResourcePolicyConfig();

            if (_hostController is null)
            {
                var basicEval = new AvdResourceEvaluation(
                    cfg.ConfiguredRamMb, cfg.ConfiguredVcpuCores, null, null,
                    policy.MinGuestRamMb, policy.MaxGuestRamMb, policy.MaxGuestVcpu,
                    null, null);
                return (AvdValidationStatus.Unknown, basicEval, null, sdkCaps.GraphicsState, sdkCaps.RecommendedGraphicsBackend);
            }

            var req = new GuestResourceRequest(
                RequestedRamMb: cfg.ConfiguredRamMb,
                RequestedVcpuCores: cfg.ConfiguredVcpuCores,
                ActiveInstances: 1);

            string storageDir = (!string.IsNullOrWhiteSpace(cfg.DataDirPath) && Directory.Exists(cfg.DataDirPath))
                ? cfg.DataDirPath
                : _hostController.DefaultStorageDirectory;

            var admission = await _hostController.EvaluateAdmissionAsync(
                storageDir, req, additionalStorageBytes: 0, requireHypervisor: true, ct: ct).ConfigureAwait(false);

            var plan = admission.ResourcePlan;
            var hw = _hostController.GetStatusSnapshot().Hardware;

            // Independent GPU capability evaluation (NEVER masked by RAM admission rejection)
            string? recGpu = plan?.RecommendedGpuBackend ?? sdkCaps.RecommendedGraphicsBackend;
            CapabilityState gpuState;
            if (hw is not null && !hw.HasKnownGpuCapability)
            {
                gpuState = CapabilityState.Unknown;
            }
            else if (string.IsNullOrWhiteSpace(recGpu))
            {
                gpuState = CapabilityState.Unknown;
            }
            else if (string.Equals(recGpu, policy.SoftwareFallbackGpuBackend, StringComparison.OrdinalIgnoreCase))
            {
                gpuState = CapabilityState.Unsupported;
            }
            else
            {
                gpuState = CapabilityState.Available;
            }

            bool requestedBoundsInvalid =
                (cfg.ConfiguredRamMb.HasValue && (cfg.ConfiguredRamMb.Value <= 0 || cfg.ConfiguredRamMb.Value > policy.MaxGuestRamMb * 4)) ||
                (cfg.ConfiguredVcpuCores.HasValue && (cfg.ConfiguredVcpuCores.Value <= 0 || cfg.ConfiguredVcpuCores.Value > 64));

            AvdValidationStatus resStatus;
            if (requestedBoundsInvalid)
            {
                resStatus = AvdValidationStatus.Invalid;
                errors.Add($"Requested AVD resources (RAM={cfg.ConfiguredRamMb}MB, vCPU={cfg.ConfiguredVcpuCores}) are outside valid policy limits.");
            }
            else if (!admission.Allowed)
            {
                resStatus = AvdValidationStatus.RuntimeBlocked;
                warnings.Add($"AVD is technically configured, but current host admission is blocked: {admission.Reason}");
            }
            else
            {
                resStatus = AvdValidationStatus.Valid;
            }

            var eval = new AvdResourceEvaluation(
                RequestedRamMb: cfg.ConfiguredRamMb,
                RequestedVcpuCores: cfg.ConfiguredVcpuCores,
                RecommendedRamMb: plan is { GuestRamMb: > 0 } ? plan.GuestRamMb : null,
                RecommendedVcpuCores: plan is { GuestVcpuCores: > 0 } ? plan.GuestVcpuCores : null,
                MinSupportedRamMb: policy.MinGuestRamMb,
                MaxSupportedRamMb: policy.MaxGuestRamMb,
                MaxSupportedVcpuCores: policy.MaxGuestVcpu,
                CurrentHostMemoryAdmission: plan?.Admission,
                CurrentHostAdmissionReason: admission.Reason);

            return (resStatus, eval, admission, gpuState, recGpu);
        }

        private AvdSnapshotCompatibility EvaluateSnapshotCompatibility(
            ParsedAvdConfiguration cfg,
            VirtualizationEngineCapabilities sdkCaps)
        {
            if (string.IsNullOrWhiteSpace(cfg.DataDirPath) || string.IsNullOrWhiteSpace(cfg.ConfigIniPath) || !cfg.HasConfigIni)
                return new AvdSnapshotCompatibility(0, 0, 0, false, Array.Empty<string>());

            string snapshotsRoot = Path.Combine(cfg.DataDirPath, "snapshots");
            if (!Directory.Exists(snapshotsRoot))
                return new AvdSnapshotCompatibility(0, 0, 0, false, Array.Empty<string>());

            var mgr = _hostController?.StorageManager ?? new SnapshotIntegrityManager();
            int total = 0, compatible = 0, incompatible = 0;
            var diags = new List<string>();

            try
            {
                var enumOpts = new EnumerationOptions
                {
                    RecurseSubdirectories = false,
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint,
                };

                foreach (var snapDir in Directory.EnumerateDirectories(snapshotsRoot, "*", enumOpts))
                {
                    total++;
                    string snapName = Path.GetFileName(snapDir);
                    string manifestPath = Path.Combine(snapDir, SnapshotIntegrityManager.ManifestFileName);
                    if (!File.Exists(manifestPath))
                    {
                        incompatible++;
                        diags.Add($"Snapshot '{snapName}' lacks managed manifest; clean boot recommended if config changed.");
                        continue;
                    }

                    var res = mgr.ValidateManifest(
                        snapDir,
                        sdkCaps.EmulatorVersion ?? string.Empty,
                        cfg.SystemImageRelPath ?? cfg.TargetApi ?? string.Empty,
                        cfg.ConfigIniPath,
                        SnapshotVerificationMode.FastMetadata);

                    if (res.IsValid)
                        compatible++;
                    else
                    {
                        incompatible++;
                        diags.Add($"Snapshot '{snapName}' incompatible: {res.Reason}");
                    }
                }
            }
            catch (Exception ex)
            {
                diags.Add($"Snapshot inspection warning: {ex.Message}");
            }

            return new AvdSnapshotCompatibility(total, compatible, incompatible, incompatible > 0, diags.AsReadOnly());
        }

        private static string BuildCacheVersionKey(AvailableAvdInfo avd, VirtualizationEngineCapabilities sdkCaps)
        {
            long rootTicks = File.Exists(avd.IniPath) ? File.GetLastWriteTimeUtc(avd.IniPath).Ticks : 0;
            string? cfgPath = !string.IsNullOrWhiteSpace(avd.DataDirPath) ? Path.Combine(avd.DataDirPath, "config.ini") : null;
            long cfgTicks = cfgPath is not null && File.Exists(cfgPath) ? File.GetLastWriteTimeUtc(cfgPath).Ticks : 0;
            return $"{rootTicks}|{cfgTicks}|{sdkCaps.CapturedAtUtc.Ticks}|{sdkCaps.SdkRootPath}";
        }

        private static int? ParseOptionalPositiveInt(IReadOnlyDictionary<string, string> vals, string key, List<string> errors)
        {
            if (!vals.TryGetValue(key, out string? raw) || string.IsNullOrWhiteSpace(raw))
                return null;
            if (int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) && parsed > 0)
                return parsed;

            errors.Add($"Malformed integer value for '{key}': '{raw}' (expected positive integer).");
            return null;
        }

        private static int? ParseOptionalSizeMb(IReadOnlyDictionary<string, string> vals, string key, List<string> errors)
        {
            if (!vals.TryGetValue(key, out string? raw) || string.IsNullOrWhiteSpace(raw))
                return null;

            string s = raw.Trim().ToUpperInvariant();
            double multiplier = 1.0;
            if (s.EndsWith("GB", StringComparison.Ordinal)) { multiplier = 1024.0; s = s[..^2].Trim(); }
            else if (s.EndsWith('G')) { multiplier = 1024.0; s = s[..^1].Trim(); }
            else if (s.EndsWith("MB", StringComparison.Ordinal)) { multiplier = 1.0; s = s[..^2].Trim(); }
            else if (s.EndsWith('M')) { multiplier = 1.0; s = s[..^1].Trim(); }
            else if (s.EndsWith("KB", StringComparison.Ordinal)) { multiplier = 1.0 / 1024.0; s = s[..^2].Trim(); }
            else if (s.EndsWith('K')) { multiplier = 1.0 / 1024.0; s = s[..^1].Trim(); }

            if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double num) && num > 0)
                return (int)Math.Round(num * multiplier);

            errors.Add($"Malformed memory/storage size for '{key}': '{raw}'.");
            return null;
        }
    }
}

