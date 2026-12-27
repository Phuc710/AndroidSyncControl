using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Host.Virtualization;

namespace AndroidSyncControl.Infrastructure.Virtualization
{
    public enum CapabilityState
    {
        Unknown = 0,
        Unavailable = 1,
        Unsupported = 2,
        Available = 3,
    }

    /// <summary>
    /// Centralized configuration policy for L2 Virtualization Engine Discovery.
    /// Persisted inside HostInfrastructureConfig via L1 AtomicConfigStore (SSOT).
    /// Zero hardcoded machine-specific paths.
    /// </summary>
    public sealed record VirtualizationEnginePolicyConfig
    {
        public string? ConfiguredSdkPath { get; init; }
        public string? ConfiguredAvdHome { get; init; }
        public TimeSpan ProbeCommandTimeout { get; init; } = TimeSpan.FromSeconds(5);
        public TimeSpan DiscoveryCacheTtl { get; init; } = TimeSpan.FromMinutes(2);
        public TimeSpan AccelerationCacheTtl { get; init; } = TimeSpan.FromMinutes(2);
        public TimeSpan GraphicsCacheTtl { get; init; } = TimeSpan.FromMinutes(2);
        public HypervisorBackend PreferredAcceleratorBackend { get; init; } = HypervisorBackend.Whpx;
        public bool RequireWhpxOverLegacyAehd { get; init; } = false;
        public bool RequireHardwareAcceleration { get; init; } = true;
        public bool AllowSoftwareCpuFallback { get; init; } = false;
        public bool AllowSoftwareGraphicsFallback { get; init; } = false;
        public bool WarnOnLegacyAehdBackend { get; init; } = true;

        public void Validate()
        {
            ValidateOptionalPath(ConfiguredSdkPath, nameof(ConfiguredSdkPath));
            ValidateOptionalPath(ConfiguredAvdHome, nameof(ConfiguredAvdHome));

            if (ProbeCommandTimeout < TimeSpan.FromMilliseconds(100) || ProbeCommandTimeout > TimeSpan.FromSeconds(60))
                throw new ArgumentOutOfRangeException(nameof(ProbeCommandTimeout), "ProbeCommandTimeout must be between 100ms and 60s.");
            if (DiscoveryCacheTtl < TimeSpan.Zero || DiscoveryCacheTtl > TimeSpan.FromHours(1))
                throw new ArgumentOutOfRangeException(nameof(DiscoveryCacheTtl), "DiscoveryCacheTtl must be between 0 and 60 minutes.");
            if (AccelerationCacheTtl < TimeSpan.Zero || AccelerationCacheTtl > TimeSpan.FromHours(1))
                throw new ArgumentOutOfRangeException(nameof(AccelerationCacheTtl), "AccelerationCacheTtl must be between 0 and 60 minutes.");
            if (GraphicsCacheTtl < TimeSpan.Zero || GraphicsCacheTtl > TimeSpan.FromHours(1))
                throw new ArgumentOutOfRangeException(nameof(GraphicsCacheTtl), "GraphicsCacheTtl must be between 0 and 60 minutes.");
            if (!Enum.IsDefined(typeof(HypervisorBackend), PreferredAcceleratorBackend))
                throw new ArgumentOutOfRangeException(nameof(PreferredAcceleratorBackend), "Invalid PreferredAcceleratorBackend.");
            if (RequireHardwareAcceleration && AllowSoftwareCpuFallback)
                throw new ArgumentException("RequireHardwareAcceleration and AllowSoftwareCpuFallback cannot both be true.");
        }

        private static void ValidateOptionalPath(string? path, string paramName)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            if (path.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
                throw new ArgumentException($"{paramName} contains invalid path characters.", paramName);
            if (!Path.IsPathRooted(path))
                throw new ArgumentException($"{paramName} must be an absolute rooted path.", paramName);
        }
    }

    public sealed record InstalledSystemImage(
        string ApiLevel,
        string Tag,
        string Abi,
        string InstallPath,
        bool IsHostArchitectureCompatible);

    public sealed record AvailableAvdInfo(
        string Name,
        string IniPath,
        string? DataDirPath,
        string? Target,
        string? TargetAbi,
        bool HasConfigIni);

    public sealed record VirtualizationEngineCapabilities(
        CapabilityState SdkState,
        string? SdkRootPath,
        string SdkResolutionSource,
        CapabilityState EmulatorState,
        string? EmulatorExecutablePath,
        string? EmulatorVersion,
        string? QemuVersion,
        CapabilityState PlatformToolsState,
        string? AdbExecutablePath,
        string? PlatformToolsVersion,
        CapabilityState ArchitectureState,
        string HostArchitecture,
        IReadOnlyList<string> SupportedGuestAbis,
        CapabilityState SystemImagesState,
        IReadOnlyList<InstalledSystemImage> InstalledSystemImages,
        IReadOnlyList<AvailableAvdInfo> AvailableAvds,
        CapabilityState HypervisorState,
        HypervisorCapabilityReport? HypervisorReport,
        int? EmulatorAccelCheckExitCode,
        string? EmulatorAccelCheckOutput,
        CapabilityState GraphicsState,
        string? RecommendedGraphicsBackend,
        HostAdmissionResult? HostAdmission,
        IReadOnlyList<string> Diagnostics,
        DateTimeOffset CapturedAtUtc,
        long DiscoveryDurationMs,
        CapabilityState PlatformsState = CapabilityState.Unknown)
    {
        public bool IsEngineReady =>
            SdkState == CapabilityState.Available &&
            EmulatorState == CapabilityState.Available &&
            PlatformToolsState == CapabilityState.Available &&
            ArchitectureState == CapabilityState.Available &&
            SystemImagesState == CapabilityState.Available &&
            HypervisorState == CapabilityState.Available &&
            (HostAdmission is null || HostAdmission.Allowed);
    }

    /// <summary>
    /// L2.1 — Official Android SDK &amp; Virtualization Engine Capability Discovery.
    /// Reuses L1 HypervisorCapabilityService (native probe + deadlock-free RunProcessAsync) and
    /// HostInfrastructureController (resource/storage admission). Thread-safe, single-flight cached,
    /// cancellation-aware, zero hardcoded paths, and preserves transparent emulator identity.
    /// </summary>
    public sealed class AndroidSdkDiscoveryService : IDisposable
    {
        private static readonly Regex EmulatorVersionRegex = new(
            @"Android emulator version\s+([^\r\n(]+)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex QemuVersionRegex = new(
            @"QEMU(?:\s+emulator)?\s+version\s+([^\r\n(]+)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex AdbVersionRegex = new(
            @"Android Debug Bridge version\s+([^\r\n]+)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private readonly VirtualizationEnginePolicyConfig _policy;
        private readonly HypervisorCapabilityService _hypervisorService;
        private readonly HostInfrastructureController? _hostController;
        private readonly Func<string, string, TimeSpan, CancellationToken, Task<ProcessExecutionResult>> _processRunner;
        private readonly Func<string, string?> _envReader;
        private readonly Architecture _hostArchOverride;

        private readonly SemaphoreSlim _gate = new(1, 1);
        private volatile VirtualizationEngineCapabilities? _cached;
        private int _probeCount;
        private int _disposed;

        public int ExecutedProbeCount => Volatile.Read(ref _probeCount);

        public AndroidSdkDiscoveryService(
            VirtualizationEnginePolicyConfig? policy = null,
            HypervisorCapabilityService? hypervisorService = null,
            HostInfrastructureController? hostController = null,
            Func<string, string, TimeSpan, CancellationToken, Task<ProcessExecutionResult>>? processRunnerOverride = null,
            Func<string, string?>? envReaderOverride = null,
            Architecture? hostArchitectureOverride = null)
        {
            _policy = policy ?? new VirtualizationEnginePolicyConfig();
            _policy.Validate();
            _hypervisorService = hypervisorService ?? new HypervisorCapabilityService();
            _hostController = hostController;
            _processRunner = processRunnerOverride ?? HypervisorCapabilityService.RunProcessAsync;
            _envReader = envReaderOverride ?? Environment.GetEnvironmentVariable;
            _hostArchOverride = hostArchitectureOverride ?? RuntimeInformation.OSArchitecture;
        }

        public void InvalidateCache()
        {
            _cached = null;
        }

        public async Task<VirtualizationEngineCapabilities> DiscoverAsync(
            bool forceRefresh = false,
            CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ct.ThrowIfCancellationRequested();

            var now = DateTimeOffset.UtcNow;
            var snapshot = _cached;
            if (!forceRefresh && snapshot is not null && (now - snapshot.CapturedAtUtc) < _policy.DiscoveryCacheTtl)
                return snapshot;

            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                ct.ThrowIfCancellationRequested();

                now = DateTimeOffset.UtcNow;
                snapshot = _cached;
                if (!forceRefresh && snapshot is not null && (now - snapshot.CapturedAtUtc) < _policy.DiscoveryCacheTtl)
                    return snapshot;

                var result = await ExecuteDiscoveryCoreAsync(ct).ConfigureAwait(false);
                _cached = result;
                return result;
            }
            finally
            {
                _gate.Release();
            }
        }

        private async Task<VirtualizationEngineCapabilities> ExecuteDiscoveryCoreAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref _probeCount);
            var sw = Stopwatch.StartNew();
            var diagnostics = new List<string>();

            // 1. Architecture capability
            var (archState, supportedAbis) = EvaluateArchitecture(_hostArchOverride, diagnostics);

            // 2. Android SDK root resolution (zero hardcoded machine paths)
            var (sdkState, sdkRoot, sdkSource) = ResolveSdkRoot(diagnostics);

            // 3. Emulator & Platform Tools binaries
            string? emulatorExe = null;
            CapabilityState emulatorState = CapabilityState.Unavailable;
            if (sdkState == CapabilityState.Available && sdkRoot is not null)
            {
                string candidate = Path.Combine(sdkRoot, "emulator", "emulator.exe");
                if (File.Exists(candidate))
                {
                    emulatorExe = Path.GetFullPath(candidate);
                    emulatorState = CapabilityState.Available;
                }
                else
                {
                    diagnostics.Add($"Android Emulator binary not found at '{candidate}'.");
                }
            }

            string? adbExe = null;
            CapabilityState platformToolsState = CapabilityState.Unavailable;
            if (sdkState == CapabilityState.Available && sdkRoot is not null)
            {
                string candidate = Path.Combine(sdkRoot, "platform-tools", "adb.exe");
                if (File.Exists(candidate))
                {
                    adbExe = Path.GetFullPath(candidate);
                    platformToolsState = CapabilityState.Available;
                }
                else
                {
                    diagnostics.Add($"Android Platform Tools (adb.exe) not found at '{candidate}'.");
                }
            }

            // 4. Independent async probes in parallel (hypervisor L1 + emulator -version + emulator -accel-check + adb version)
            Task<HypervisorCapabilityReport> hvTask = _hypervisorService.ProbeAsync(ct);

            Task<ProcessExecutionResult?> emuVersionTask = emulatorExe is not null
                ? RunOptionalProbeAsync(emulatorExe, "-version", ct)
                : Task.FromResult<ProcessExecutionResult?>(null);

            Task<ProcessExecutionResult?> emuAccelTask = emulatorExe is not null
                ? RunOptionalProbeAsync(emulatorExe, "-accel-check", ct)
                : Task.FromResult<ProcessExecutionResult?>(null);

            Task<ProcessExecutionResult?> adbVersionTask = adbExe is not null
                ? RunOptionalProbeAsync(adbExe, "version", ct)
                : Task.FromResult<ProcessExecutionResult?>(null);

            // 5. Enumerate installed system images & AVD configurations (filesystem scan, off UI thread)
            var systemImages = sdkState == CapabilityState.Available && sdkRoot is not null
                ? DiscoverSystemImages(sdkRoot, supportedAbis)
                : Array.Empty<InstalledSystemImage>();

            var avds = DiscoverAvailableAvds();

            await Task.WhenAll(hvTask, emuVersionTask, emuAccelTask, adbVersionTask).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            var hvReport = await hvTask.ConfigureAwait(false);
            var emuVerRes = await emuVersionTask.ConfigureAwait(false);
            var emuAccelRes = await emuAccelTask.ConfigureAwait(false);
            var adbVerRes = await adbVersionTask.ConfigureAwait(false);

            // Parse emulator version & verify command health
            string? emulatorVersion = null;
            string? qemuVersion = null;
            if (emuVerRes is not null)
            {
                if (emuVerRes.Status == ProcessExecutionStatus.Success)
                {
                    emulatorVersion = ExtractMatch(EmulatorVersionRegex, emuVerRes.Stdout)
                        ?? ReadFirstNonEmptyLine(emuVerRes.Stdout);
                    qemuVersion = ExtractMatch(QemuVersionRegex, emuVerRes.Stdout);
                }
                else
                {
                    emulatorState = emuVerRes.Status == ProcessExecutionStatus.UnsupportedCapability
                        ? CapabilityState.Unsupported
                        : CapabilityState.Unknown;
                    diagnostics.Add($"Emulator version probe failed ({emuVerRes.Status}): {emuVerRes.ErrorMessage}");
                }
            }

            // Parse platform-tools version
            string? platformToolsVersion = null;
            if (adbVerRes is not null)
            {
                if (adbVerRes.Status == ProcessExecutionStatus.Success)
                {
                    platformToolsVersion = ExtractMatch(AdbVersionRegex, adbVerRes.Stdout)
                        ?? ReadFirstNonEmptyLine(adbVerRes.Stdout);
                }
                else
                {
                    platformToolsState = CapabilityState.Unknown;
                    diagnostics.Add($"Platform Tools (adb) version probe failed ({adbVerRes.Status}): {adbVerRes.ErrorMessage}");
                }
            }

            // Parse emulator -accel-check
            int? accelExitCode = emuAccelRes?.ExitCode;
            string? accelOutput = emuAccelRes is not null
                ? (string.IsNullOrWhiteSpace(emuAccelRes.Stdout) ? emuAccelRes.Stderr.Trim() : emuAccelRes.Stdout.Trim())
                : null;
            if (emuAccelRes is not null && emuAccelRes.Status == ProcessExecutionStatus.Timeout)
                diagnostics.Add($"Emulator -accel-check timed out after {_policy.ProbeCommandTimeout.TotalMilliseconds:F0} ms.");

            // System image compatibility state
            CapabilityState sysImgState;
            if (sdkState != CapabilityState.Available)
            {
                sysImgState = CapabilityState.Unavailable;
            }
            else if (systemImages.Count == 0)
            {
                sysImgState = CapabilityState.Unavailable;
                diagnostics.Add("No Android system images found under SDK 'system-images' directory.");
            }
            else if (!systemImages.Any(img => img.IsHostArchitectureCompatible))
            {
                sysImgState = CapabilityState.Unsupported;
                diagnostics.Add($"Installed system images ({systemImages.Count}) do not match host architecture '{_hostArchOverride}'.");
            }
            else
            {
                sysImgState = CapabilityState.Available;
            }

            // Hypervisor state (reuses L1 HypervisorCapabilityReport + optional emulator -accel-check confirmation)
            CapabilityState hvState = EvaluateHypervisorState(hvReport, diagnostics);

            // Host admission & graphics backend (reuses L1 HostInfrastructureController if attached)
            HostAdmissionResult? hostAdmission = null;
            CapabilityState graphicsState = CapabilityState.Unknown;
            string? recommendedGraphics = null;

            if (_hostController is not null)
            {
                string storageDir = _hostController.DefaultStorageDirectory;
                hostAdmission = await _hostController.EvaluateAdmissionAsync(
                    storageDir,
                    requireHypervisor: true,
                    ct: ct).ConfigureAwait(false);

                if (!hostAdmission.Allowed)
                    diagnostics.Add($"L1 Host Admission rejected: {hostAdmission.Reason}");

                if (hostAdmission.ResourcePlan is not null &&
                    !string.IsNullOrWhiteSpace(hostAdmission.ResourcePlan.RecommendedGpuBackend))
                {
                    recommendedGraphics = hostAdmission.ResourcePlan.RecommendedGpuBackend;
                    var hw = _hostController.GetStatusSnapshot().Hardware;
                    if (hw is not null && !hw.HasKnownGpuCapability)
                    {
                        graphicsState = CapabilityState.Unknown;
                    }
                    else
                    {
                        graphicsState = string.Equals(recommendedGraphics, "swiftshader_indirect", StringComparison.OrdinalIgnoreCase)
                            ? CapabilityState.Unsupported
                            : CapabilityState.Available;
                    }
                }
            }

            CapabilityState platformsState = CapabilityState.Unavailable;
            if (sdkState == CapabilityState.Available && sdkRoot is not null)
            {
                string platRoot = Path.Combine(sdkRoot, "platforms");
                if (Directory.Exists(platRoot) && Directory.EnumerateDirectories(platRoot, "android-*").Any())
                    platformsState = CapabilityState.Available;
            }

            sw.Stop();
            return new VirtualizationEngineCapabilities(
                SdkState: sdkState,
                SdkRootPath: sdkRoot,
                SdkResolutionSource: sdkSource,
                EmulatorState: emulatorState,
                EmulatorExecutablePath: emulatorExe,
                EmulatorVersion: emulatorVersion,
                QemuVersion: qemuVersion,
                PlatformToolsState: platformToolsState,
                AdbExecutablePath: adbExe,
                PlatformToolsVersion: platformToolsVersion,
                ArchitectureState: archState,
                HostArchitecture: _hostArchOverride.ToString(),
                SupportedGuestAbis: supportedAbis,
                SystemImagesState: sysImgState,
                InstalledSystemImages: systemImages,
                AvailableAvds: avds,
                HypervisorState: hvState,
                HypervisorReport: hvReport,
                EmulatorAccelCheckExitCode: accelExitCode,
                EmulatorAccelCheckOutput: accelOutput,
                GraphicsState: graphicsState,
                RecommendedGraphicsBackend: recommendedGraphics,
                HostAdmission: hostAdmission,
                Diagnostics: diagnostics.AsReadOnly(),
                CapturedAtUtc: DateTimeOffset.UtcNow,
                DiscoveryDurationMs: sw.ElapsedMilliseconds,
                PlatformsState: platformsState);
        }

        private async Task<ProcessExecutionResult?> RunOptionalProbeAsync(
            string executablePath,
            string arguments,
            CancellationToken ct)
        {
            return await _processRunner(executablePath, arguments, _policy.ProbeCommandTimeout, ct)
                .ConfigureAwait(false);
        }

        private (CapabilityState State, string? RootPath, string Source) ResolveSdkRoot(List<string> diagnostics)
        {
            // 1. Explicit configured SDK path takes absolute precedence (never silently fall back if misconfigured)
            if (!string.IsNullOrWhiteSpace(_policy.ConfiguredSdkPath))
            {
                if (Directory.Exists(_policy.ConfiguredSdkPath))
                    return (CapabilityState.Available, Path.GetFullPath(_policy.ConfiguredSdkPath), "Configured");

                diagnostics.Add($"Configured Android SDK path does not exist: '{_policy.ConfiguredSdkPath}'.");
                return (CapabilityState.Unavailable, _policy.ConfiguredSdkPath, "Configured");
            }

            // 2. Standard environment variables
            string? androidHome = _envReader("ANDROID_HOME");
            if (!string.IsNullOrWhiteSpace(androidHome) && Directory.Exists(androidHome))
                return (CapabilityState.Available, Path.GetFullPath(androidHome), "ANDROID_HOME");

            string? androidSdkRoot = _envReader("ANDROID_SDK_ROOT");
            if (!string.IsNullOrWhiteSpace(androidSdkRoot) && Directory.Exists(androidSdkRoot))
                return (CapabilityState.Available, Path.GetFullPath(androidSdkRoot), "ANDROID_SDK_ROOT");

            // 3. Standard OS user-local Android Studio SDK directory
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                string defaultLocalSdk = Path.Combine(localAppData, "Android", "Sdk");
                if (Directory.Exists(defaultLocalSdk))
                    return (CapabilityState.Available, Path.GetFullPath(defaultLocalSdk), "LocalAppData");
            }

            // 4. Derive from PATH if emulator.exe or adb.exe is on PATH
            string? pathEnv = _envReader("PATH");
            if (!string.IsNullOrWhiteSpace(pathEnv))
            {
                foreach (var entry in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    try
                    {
                        if (!Directory.Exists(entry)) continue;
                        string folderName = Path.GetFileName(entry.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                        if ((string.Equals(folderName, "emulator", StringComparison.OrdinalIgnoreCase) && File.Exists(Path.Combine(entry, "emulator.exe"))) ||
                            (string.Equals(folderName, "platform-tools", StringComparison.OrdinalIgnoreCase) && File.Exists(Path.Combine(entry, "adb.exe"))))
                        {
                            var parent = Directory.GetParent(entry);
                            if (parent is not null && parent.Exists)
                                return (CapabilityState.Available, parent.FullName, "PathEnvironment");
                        }
                    }
                    catch { /* ignore malformed PATH entries */ }
                }
            }

            diagnostics.Add("Android SDK not found. Configure VirtualizationPolicy.ConfiguredSdkPath or set ANDROID_HOME / ANDROID_SDK_ROOT.");
            return (CapabilityState.Unavailable, null, "None");
        }

        private static (CapabilityState State, IReadOnlyList<string> Abis) EvaluateArchitecture(
            Architecture arch,
            List<string> diagnostics)
        {
            return arch switch
            {
                Architecture.X64 => (CapabilityState.Available, Array.AsReadOnly(new[] { "x86_64", "x86" })),
                Architecture.Arm64 => (CapabilityState.Available, Array.AsReadOnly(new[] { "arm64-v8a" })),
                _ => AddUnsupportedArch(arch, diagnostics),
            };
        }

        private static (CapabilityState, IReadOnlyList<string>) AddUnsupportedArch(Architecture arch, List<string> diagnostics)
        {
            diagnostics.Add($"Host CPU architecture '{arch}' is not supported for hardware-accelerated Android virtualization.");
            return (CapabilityState.Unsupported, Array.Empty<string>());
        }

        private CapabilityState EvaluateHypervisorState(HypervisorCapabilityReport report, List<string> diagnostics)
        {
            if (report.PreferredBackend == HypervisorBackend.Whpx)
                return CapabilityState.Available;

            if (report.PreferredBackend == HypervisorBackend.AehdLegacy)
            {
                if (_policy.RequireWhpxOverLegacyAehd)
                {
                    diagnostics.Add("Policy requires WHPX, but only legacy AEHD is installed.");
                    return CapabilityState.Unsupported;
                }
                diagnostics.Add("Legacy AEHD detected (WHPX disabled); migrate to WHPX before AEHD EOL (2026-12-31).");
                return CapabilityState.Available;
            }

            diagnostics.Add(report.Summary);
            return CapabilityState.Unavailable;
        }

        private static IReadOnlyList<InstalledSystemImage> DiscoverSystemImages(
            string sdkRoot,
            IReadOnlyList<string> supportedAbis)
        {
            string sysImgRoot = Path.Combine(sdkRoot, "system-images");
            if (!Directory.Exists(sysImgRoot))
                return Array.Empty<InstalledSystemImage>();

            var list = new List<InstalledSystemImage>();
            try
            {
                foreach (var apiDir in Directory.EnumerateDirectories(sysImgRoot))
                {
                    string apiLevel = Path.GetFileName(apiDir);
                    foreach (var tagDir in Directory.EnumerateDirectories(apiDir))
                    {
                        string tag = Path.GetFileName(tagDir);
                        foreach (var abiDir in Directory.EnumerateDirectories(tagDir))
                        {
                            string abi = Path.GetFileName(abiDir);
                            bool hasImageArtifact =
                                File.Exists(Path.Combine(abiDir, "system.img")) ||
                                File.Exists(Path.Combine(abiDir, "source.properties")) ||
                                File.Exists(Path.Combine(abiDir, "package.xml"));
                            if (!hasImageArtifact) continue;

                            bool compatible = supportedAbis.Any(a => string.Equals(a, abi, StringComparison.OrdinalIgnoreCase));
                            list.Add(new InstalledSystemImage(apiLevel, tag, abi, abiDir, compatible));
                        }
                    }
                }
            }
            catch { /* partial enumeration safe */ }

            return list.AsReadOnly();
        }

        private IReadOnlyList<AvailableAvdInfo> DiscoverAvailableAvds()
        {
            string? avdHome = ResolveAvdHomeDirectory();
            if (string.IsNullOrWhiteSpace(avdHome) || !Directory.Exists(avdHome))
                return Array.Empty<AvailableAvdInfo>();

            var list = new List<AvailableAvdInfo>();
            try
            {
                foreach (var iniFile in Directory.EnumerateFiles(avdHome, "*.ini", SearchOption.TopDirectoryOnly))
                {
                    string name = Path.GetFileNameWithoutExtension(iniFile);
                    var props = ReadKeyValueIni(iniFile);
                    props.TryGetValue("path", out string? dataDir);
                    props.TryGetValue("target", out string? target);

                    string? abi = null;
                    bool hasConfigIni = false;
                    if (!string.IsNullOrWhiteSpace(dataDir) && Directory.Exists(dataDir))
                    {
                        string cfgIni = Path.Combine(dataDir, "config.ini");
                        if (File.Exists(cfgIni))
                        {
                            hasConfigIni = true;
                            var cfgProps = ReadKeyValueIni(cfgIni);
                            cfgProps.TryGetValue("abi.type", out abi);
                        }
                    }

                    list.Add(new AvailableAvdInfo(name, iniFile, dataDir, target, abi, hasConfigIni));
                }
            }
            catch { /* safe enumeration */ }

            return list.AsReadOnly();
        }

        private string? ResolveAvdHomeDirectory()
        {
            if (!string.IsNullOrWhiteSpace(_policy.ConfiguredAvdHome))
                return _policy.ConfiguredAvdHome;

            string? envAvd = _envReader("ANDROID_AVD_HOME");
            if (!string.IsNullOrWhiteSpace(envAvd))
                return envAvd;

            string? envSdkHome = _envReader("ANDROID_SDK_HOME");
            if (!string.IsNullOrWhiteSpace(envSdkHome))
                return Path.Combine(envSdkHome, ".android", "avd");

            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return string.IsNullOrWhiteSpace(userProfile)
                ? null
                : Path.Combine(userProfile, ".android", "avd");
        }

        private static Dictionary<string, string> ReadKeyValueIni(string path)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var line in File.ReadLines(path))
                {
                    int idx = line.IndexOf('=');
                    if (idx <= 0) continue;
                    string key = line[..idx].Trim();
                    string val = line[(idx + 1)..].Trim();
                    if (!string.IsNullOrEmpty(key))
                        dict[key] = val;
                }
            }
            catch { }
            return dict;
        }

        private static string? ExtractMatch(Regex regex, string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            var m = regex.Match(text);
            return m.Success && m.Groups.Count > 1 ? m.Groups[1].Value.Trim() : null;
        }

        private static string? ReadFirstNonEmptyLine(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            using var reader = new StringReader(text);
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                if (!string.IsNullOrWhiteSpace(line))
                    return line.Trim();
            }
            return null;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _gate.Dispose();
        }
    }
}

