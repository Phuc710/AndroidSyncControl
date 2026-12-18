using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Host.Virtualization;

namespace AndroidSyncControl.Infrastructure.Virtualization
{
    public enum AccelerationState
    {
        Unknown = 0,
        Disabled = 1,
        Unsupported = 2,
        LegacyAvailable = 3,
        Available = 4,
    }

    public sealed record WhpxReadinessGuidance(
        bool IsWhpxReady,
        string StatusSummary,
        string? BlockerReason,
        IReadOnlyList<string> OfficialEnablementSteps,
        bool RequiresRebootAfterEnable,
        bool CanReverify);

    public sealed record HardwareAccelerationReport(
        AccelerationState CpuArchitectureState,
        string HostArchitecture,
        AccelerationState FirmwareVirtualizationState,
        AccelerationState WindowsWhpxFeatureState,
        AccelerationState HypervisorRuntimeState,
        AccelerationState EmulatorBackendState,
        HypervisorBackend PreferredBackend,
        HypervisorBackend DetectedBackend,
        HypervisorBackend? VerifiedEmulatorBackend,
        HypervisorBackend EffectiveBackend,
        bool IsAccelerationVerified,
        bool IsLegacyBackend,
        bool HasConflictingProbeResults,
        bool SoftwareFallbackAllowedByPolicy,
        string? EmulatorVersion,
        int? EmulatorAccelExitCode,
        ProcessExecutionStatus EmulatorProbeStatus,
        string? SanitizedEmulatorOutput,
        WhpxReadinessGuidance WhpxReadiness,
        IReadOnlyList<string> Warnings,
        IReadOnlyList<string> Errors,
        DateTimeOffset CapturedAtUtc,
        long VerificationDurationMs);

    public sealed record AvdPreFlightReport(
        string AvdName,
        bool AccelerationVerified,
        bool ArchitectureCompatible,
        bool ConfigurationValid,
        bool HostResourcesSufficient,
        bool RuntimeCurrentlyBlocked,
        bool CanLaunchNow,
        HardwareAccelerationReport Acceleration,
        AvdValidationReport AvdValidation,
        IReadOnlyList<string> Blockers,
        IReadOnlyList<string> Warnings);

    /// <summary>
    /// L2.3 — Hardware Acceleration Verification &amp; Pre-Flight Gate.
    /// Reuses L1 HypervisorCapabilityService (native WinHvPlatform.dll + IsProcessorFeaturePresent + RunProcessAsync)
    /// and L2 AndroidSdkDiscoveryService / AvdConfigurationService. Single-flight cached, cancellation-aware,
    /// distinguishes Unknown/Disabled/Unsupported/LegacyAvailable/Available, and evaluates acceleration
    /// completely independently of host RAM admission.
    /// </summary>
    public sealed class HardwareAccelerationVerifier : IDisposable
    {
        private readonly VirtualizationEnginePolicyConfig _policy;
        private readonly HypervisorCapabilityService _hypervisorService;
        private readonly AndroidSdkDiscoveryService _sdkDiscovery;
        private readonly AvdConfigurationService _avdConfiguration;
        private readonly Func<string, string, TimeSpan, CancellationToken, Task<ProcessExecutionResult>> _processRunner;
        private readonly Func<CancellationToken, Task<HypervisorCapabilityReport>>? _hypervisorProbeOverride;
        private readonly Architecture _hostArch;

        private readonly SemaphoreSlim _gate = new(1, 1);
        private volatile HardwareAccelerationReport? _cached;
        private int _verificationCount;
        private int _disposed;

        public int ExecutedVerificationCount => Volatile.Read(ref _verificationCount);

        public HardwareAccelerationVerifier(
            VirtualizationEnginePolicyConfig policy,
            HypervisorCapabilityService hypervisorService,
            AndroidSdkDiscoveryService sdkDiscovery,
            AvdConfigurationService avdConfiguration,
            Func<string, string, TimeSpan, CancellationToken, Task<ProcessExecutionResult>>? processRunnerOverride = null,
            Func<CancellationToken, Task<HypervisorCapabilityReport>>? hypervisorProbeOverride = null,
            Architecture? hostArchitectureOverride = null)
        {
            _policy = policy ?? throw new ArgumentNullException(nameof(policy));
            _policy.Validate();
            _hypervisorService = hypervisorService ?? throw new ArgumentNullException(nameof(hypervisorService));
            _sdkDiscovery = sdkDiscovery ?? throw new ArgumentNullException(nameof(sdkDiscovery));
            _avdConfiguration = avdConfiguration ?? throw new ArgumentNullException(nameof(avdConfiguration));
            _processRunner = processRunnerOverride ?? HypervisorCapabilityService.RunProcessAsync;
            _hypervisorProbeOverride = hypervisorProbeOverride;
            _hostArch = hostArchitectureOverride ?? RuntimeInformation.OSArchitecture;
        }

        public void InvalidateCache()
        {
            _cached = null;
        }

        public async Task<HardwareAccelerationReport> VerifyAsync(
            bool forceRefresh = false,
            CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ct.ThrowIfCancellationRequested();

            var now = DateTimeOffset.UtcNow;
            var snapshot = _cached;
            if (!forceRefresh && snapshot is not null && (now - snapshot.CapturedAtUtc) < _policy.AccelerationCacheTtl)
                return snapshot;

            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                ct.ThrowIfCancellationRequested();

                now = DateTimeOffset.UtcNow;
                snapshot = _cached;
                if (!forceRefresh && snapshot is not null && (now - snapshot.CapturedAtUtc) < _policy.AccelerationCacheTtl)
                    return snapshot;

                var report = await ExecuteVerificationCoreAsync(forceRefresh, ct).ConfigureAwait(false);
                _cached = report;
                return report;
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>
        /// Pre-flight validation combining independent hardware acceleration verification,
        /// AVD configuration compatibility, and L1 host resource admission.
        /// Never masks acceleration availability when host RAM is insufficient.
        /// </summary>
        public async Task<AvdPreFlightReport> EvaluatePreFlightAsync(
            string avdRootIniPath,
            bool forceRefresh = false,
            CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ct.ThrowIfCancellationRequested();

            var accelTask = VerifyAsync(forceRefresh, ct);
            var avdTask = _avdConfiguration.ValidateAvdIniPathAsync(avdRootIniPath, forceRefresh, ct);
            await Task.WhenAll(accelTask, avdTask).ConfigureAwait(false);

            var accel = await accelTask.ConfigureAwait(false);
            var avd = await avdTask.ConfigureAwait(false);

            var blockers = new List<string>();
            var warnings = new List<string>(accel.Warnings);
            warnings.AddRange(avd.Warnings);

            bool accelVerified = accel.IsAccelerationVerified || (!_policy.RequireHardwareAcceleration && _policy.AllowSoftwareCpuFallback);
            bool archCompat = avd.ArchitectureCompatibilityStatus == AvdValidationStatus.Valid;
            bool cfgValid = avd.ConfigurationStatus == AvdValidationStatus.Valid &&
                            avd.ImageCompatibilityStatus == AvdValidationStatus.Valid;
            bool hostResourcesOk = avd.HostAdmission is null || avd.HostAdmission.Allowed;
            bool runtimeBlocked = !hostResourcesOk || !accelVerified;

            if (!accelVerified)
                blockers.AddRange(accel.Errors.Count > 0 ? accel.Errors : new[] { "Hardware acceleration is not verified." });
            if (!archCompat)
                blockers.Add($"Guest ABI '{avd.Configuration.GuestAbi ?? "Unknown"}' is incompatible with host architecture '{accel.HostArchitecture}'.");
            if (!cfgValid)
                blockers.AddRange(avd.Errors);
            if (!hostResourcesOk && avd.HostAdmission is not null)
                blockers.Add($"Host admission blocked: {avd.HostAdmission.Reason}");

            // Explicitly guard against assuming x86 hardware acceleration provides native ARM64 execution
            if (accel.HostArchitecture.Equals("X64", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(avd.Configuration.GuestAbi) &&
                avd.Configuration.GuestAbi.Contains("arm", StringComparison.OrdinalIgnoreCase))
            {
                archCompat = false;
                blockers.Add("x86_64 hardware acceleration (WHPX/AEHD) does not provide native ARM64 guest CPU execution.");
            }

            bool canLaunch = accelVerified && archCompat && cfgValid && hostResourcesOk && !runtimeBlocked;

            return new AvdPreFlightReport(
                AvdName: avd.AvdName,
                AccelerationVerified: accelVerified,
                ArchitectureCompatible: archCompat,
                ConfigurationValid: cfgValid,
                HostResourcesSufficient: hostResourcesOk,
                RuntimeCurrentlyBlocked: runtimeBlocked,
                CanLaunchNow: canLaunch,
                Acceleration: accel,
                AvdValidation: avd,
                Blockers: blockers.Distinct(StringComparer.Ordinal).ToList().AsReadOnly(),
                Warnings: warnings.Distinct(StringComparer.Ordinal).ToList().AsReadOnly());
        }

        private async Task<HardwareAccelerationReport> ExecuteVerificationCoreAsync(bool forceRefresh, CancellationToken ct)
        {
            Interlocked.Increment(ref _verificationCount);
            var sw = Stopwatch.StartNew();
            var warnings = new List<string>();
            var errors = new List<string>();

            // 1. CPU Architecture capability
            AccelerationState archState = _hostArch switch
            {
                Architecture.X64 => AccelerationState.Available,
                Architecture.Arm64 => AccelerationState.Available,
                _ => AccelerationState.Unsupported,
            };
            if (archState == AccelerationState.Unsupported)
                errors.Add($"CPU architecture '{_hostArch}' does not support hardware-accelerated Android Emulator.");

            // 2. Native L1 Hypervisor probe (WinHvPlatform.dll + IsProcessorFeaturePresent + AEHD Registry)
            var hvReport = _hypervisorProbeOverride is not null
                ? await _hypervisorProbeOverride(ct).ConfigureAwait(false)
                : await _hypervisorService.ProbeAsync(ct, forceRefresh: forceRefresh).ConfigureAwait(false);

            AccelerationState fwState = hvReport.FirmwareProbeStatus != ProcessExecutionStatus.Success
                ? AccelerationState.Unknown
                : hvReport.HardwareVirtualizationFirmwareEnabled
                    ? AccelerationState.Available
                    : AccelerationState.Disabled;
            if (fwState == AccelerationState.Disabled)
                errors.Add("Hardware virtualization firmware (VT-x / AMD-V) is disabled in BIOS/UEFI.");

            // Distinguish WHPX feature state vs active runtime state
            AccelerationState whpxFeatureState = hvReport.WhpxProbeStatus switch
            {
                ProcessExecutionStatus.Success when hvReport.WhpxEnabled => AccelerationState.Available,
                ProcessExecutionStatus.Success when hvReport.WhpxApiDllPresent => AccelerationState.Disabled, // installed but inactive / needs reboot
                ProcessExecutionStatus.Success => AccelerationState.Disabled, // WinHvPlatform.dll absent
                ProcessExecutionStatus.UnsupportedCapability => AccelerationState.Unsupported,
                _ => AccelerationState.Unknown,
            };

            AccelerationState hvRuntimeState = hvReport.PreferredBackend switch
            {
                HypervisorBackend.Whpx => AccelerationState.Available,
                HypervisorBackend.AehdLegacy => AccelerationState.LegacyAvailable,
                _ => hvReport.WhpxProbeStatus == ProcessExecutionStatus.Success
                    ? AccelerationState.Disabled
                    : AccelerationState.Unknown,
            };

            // 3. Official Android Emulator acceleration check (reuses SDK discovery + L1 RunProcessAsync)
            var sdkCaps = await _sdkDiscovery.DiscoverAsync(forceRefresh: false, ct: ct).ConfigureAwait(false);
            string? emuVersion = sdkCaps.EmulatorVersion;
            ProcessExecutionStatus emuProbeStatus = ProcessExecutionStatus.UnsupportedCapability;
            int? emuExitCode = null;
            string? sanitizedOut = null;
            HypervisorBackend? verifiedEmuBackend = null;
            AccelerationState emuBackendState = AccelerationState.Unknown;

            if (sdkCaps.EmulatorState == CapabilityState.Available && !string.IsNullOrWhiteSpace(sdkCaps.EmulatorExecutablePath))
            {
                var emuRes = await _processRunner(
                    sdkCaps.EmulatorExecutablePath,
                    "-accel-check",
                    _policy.ProbeCommandTimeout,
                    ct).ConfigureAwait(false);

                emuProbeStatus = emuRes.Status;
                emuExitCode = emuRes.ExitCode;
                sanitizedOut = SanitizeOutput(string.IsNullOrWhiteSpace(emuRes.Stdout) ? emuRes.Stderr : emuRes.Stdout);

                if (emuRes.Status == ProcessExecutionStatus.Timeout)
                {
                    emuBackendState = AccelerationState.Unknown;
                    errors.Add($"Official emulator -accel-check timed out after {_policy.ProbeCommandTimeout.TotalMilliseconds:F0} ms.");
                }
                else if (emuRes.Status == ProcessExecutionStatus.Success || emuRes.Status == ProcessExecutionStatus.ProcessFailure)
                {
                    (emuBackendState, verifiedEmuBackend) = InterpretEmulatorAccelOutput(emuRes.ExitCode, sanitizedOut, warnings, errors);
                }
                else
                {
                    emuBackendState = AccelerationState.Unknown;
                    warnings.Add($"Emulator -accel-check could not be executed ({emuRes.Status}): {emuRes.ErrorMessage}");
                }
            }
            else
            {
                warnings.Add("Android Emulator executable unavailable; official -accel-check skipped.");
            }

            // 4. Reconcile native L1 probe vs official emulator -accel-check (detect conflicts explicitly!)
            bool hasConflict = false;
            HypervisorBackend effectiveBackend = hvReport.PreferredBackend;

            if (verifiedEmuBackend.HasValue)
            {
                if (hvReport.PreferredBackend != HypervisorBackend.None &&
                    verifiedEmuBackend.Value != HypervisorBackend.None &&
                    hvReport.PreferredBackend != verifiedEmuBackend.Value)
                {
                    hasConflict = true;
                    warnings.Add($"Conflicting acceleration probe: native L1 detected '{hvReport.PreferredBackend}', but emulator -accel-check reported '{verifiedEmuBackend.Value}'.");
                }
                else if (hvReport.PreferredBackend != HypervisorBackend.None &&
                         verifiedEmuBackend.Value == HypervisorBackend.None)
                {
                    hasConflict = true;
                    errors.Add($"Native probe detected '{hvReport.PreferredBackend}', but official emulator -accel-check rejected acceleration (exit={emuExitCode}).");
                }

                // Official emulator verification is authoritative for what QEMU can actually use
                effectiveBackend = verifiedEmuBackend.Value;
            }

            bool isLegacy = effectiveBackend == HypervisorBackend.AehdLegacy;
            if (isLegacy && _policy.WarnOnLegacyAehdBackend)
                warnings.Add("Active accelerator is legacy AEHD (EOL 2026-12-31). Migrate to Windows Hypervisor Platform (WHPX).");

            if (isLegacy && _policy.RequireWhpxOverLegacyAehd)
                errors.Add("Policy requires WHPX, but only legacy AEHD is available.");

            bool backendSatisfiesPolicy =
                archState == AccelerationState.Available &&
                fwState != AccelerationState.Disabled &&
                effectiveBackend != HypervisorBackend.None &&
                !(isLegacy && _policy.RequireWhpxOverLegacyAehd) &&
                emuBackendState is not (AccelerationState.Disabled or AccelerationState.Unsupported) &&
                !(emuProbeStatus == ProcessExecutionStatus.Timeout);

            if (!backendSatisfiesPolicy && effectiveBackend == HypervisorBackend.None && errors.Count == 0)
                errors.Add("No supported hardware acceleration backend is active (WHPX disabled, no usable accelerator).");

            // 5. Build WHPX readiness guidance (strictly informational — never mutates OS)
            var whpxGuidance = BuildWhpxGuidance(hvReport, fwState, whpxFeatureState, verifiedEmuBackend);

            sw.Stop();
            return new HardwareAccelerationReport(
                CpuArchitectureState: archState,
                HostArchitecture: _hostArch.ToString(),
                FirmwareVirtualizationState: fwState,
                WindowsWhpxFeatureState: whpxFeatureState,
                HypervisorRuntimeState: hvRuntimeState,
                EmulatorBackendState: emuBackendState,
                PreferredBackend: _policy.PreferredAcceleratorBackend,
                DetectedBackend: hvReport.PreferredBackend,
                VerifiedEmulatorBackend: verifiedEmuBackend,
                EffectiveBackend: effectiveBackend,
                IsAccelerationVerified: backendSatisfiesPolicy,
                IsLegacyBackend: isLegacy,
                HasConflictingProbeResults: hasConflict,
                SoftwareFallbackAllowedByPolicy: _policy.AllowSoftwareCpuFallback,
                EmulatorVersion: emuVersion,
                EmulatorAccelExitCode: emuExitCode,
                EmulatorProbeStatus: emuProbeStatus,
                SanitizedEmulatorOutput: sanitizedOut,
                WhpxReadiness: whpxGuidance,
                Warnings: warnings.AsReadOnly(),
                Errors: errors.AsReadOnly(),
                CapturedAtUtc: DateTimeOffset.UtcNow,
                VerificationDurationMs: sw.ElapsedMilliseconds);
        }

        private static (AccelerationState State, HypervisorBackend? Backend) InterpretEmulatorAccelOutput(
            int? exitCode,
            string? output,
            List<string> warnings,
            List<string> errors)
        {
            string text = output ?? string.Empty;
            bool mentionsWhpx = text.Contains("WHPX", StringComparison.OrdinalIgnoreCase);
            bool mentionsAehd = text.Contains("AEHD", StringComparison.OrdinalIgnoreCase) ||
                                text.Contains("GVM", StringComparison.OrdinalIgnoreCase);
            bool mentionsUsable = text.Contains("usable", StringComparison.OrdinalIgnoreCase) ||
                                  text.Contains("installed", StringComparison.OrdinalIgnoreCase);

            if (exitCode == 0)
            {
                if (mentionsWhpx) return (AccelerationState.Available, HypervisorBackend.Whpx);
                if (mentionsAehd) return (AccelerationState.LegacyAvailable, HypervisorBackend.AehdLegacy);
                if (mentionsUsable)
                {
                    warnings.Add("Emulator -accel-check succeeded (exit=0) with unrecognized backend format; classified as Unknown.");
                    return (AccelerationState.Unknown, null);
                }

                warnings.Add("Emulator -accel-check returned exit=0 with unrecognized output format.");
                return (AccelerationState.Unknown, null);
            }

            if (exitCode.HasValue && exitCode.Value != 0)
            {
                if (text.Contains("not supported", StringComparison.OrdinalIgnoreCase) ||
                    text.Contains("unsupported", StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add($"Emulator -accel-check reported unsupported acceleration (exit={exitCode.Value}).");
                    return (AccelerationState.Unsupported, HypervisorBackend.None);
                }

                errors.Add($"Emulator -accel-check reported acceleration unavailable/disabled (exit={exitCode.Value}).");
                return (AccelerationState.Disabled, HypervisorBackend.None);
            }

            warnings.Add("Emulator -accel-check produced no exit code; state is Unknown.");
            return (AccelerationState.Unknown, null);
        }

        private static WhpxReadinessGuidance BuildWhpxGuidance(
            HypervisorCapabilityReport hv,
            AccelerationState fwState,
            AccelerationState whpxFeatureState,
            HypervisorBackend? emuBackend)
        {
            if (hv.WhpxEnabled && (emuBackend is null || emuBackend == HypervisorBackend.Whpx))
            {
                return new WhpxReadinessGuidance(
                    IsWhpxReady: true,
                    StatusSummary: "Windows Hypervisor Platform (WHPX) is active and verified.",
                    BlockerReason: null,
                    OfficialEnablementSteps: Array.Empty<string>(),
                    RequiresRebootAfterEnable: false,
                    CanReverify: true);
            }

            var steps = new List<string>();
            string blocker;
            if (fwState == AccelerationState.Disabled)
            {
                blocker = "Hardware virtualization (VT-x / AMD-V) is disabled in BIOS/UEFI firmware.";
                steps.Add("Enter BIOS/UEFI setup and enable AMD-V (SVM Mode) or Intel VT-x.");
                steps.Add("Open 'Turn Windows features on or off' and enable 'Windows Hypervisor Platform'.");
                steps.Add("Restart Windows and re-run capability verification.");
            }
            else if (hv.WhpxApiDllPresent && !hv.WhpxEnabled)
            {
                blocker = "WinHvPlatform.dll is present, but WHPX hypervisor runtime is inactive (Windows reboot or hypervisorlaunchtype=auto required).";
                steps.Add("Verify 'Windows Hypervisor Platform' is checked in 'Turn Windows features on or off'.");
                steps.Add("Restart Windows to initialize the Windows Hypervisor runtime.");
                steps.Add("Re-run capability verification (or run 'emulator -accel-check').");
            }
            else
            {
                blocker = "Windows Hypervisor Platform (WHPX) feature is not enabled (WinHvPlatform.dll not present).";
                steps.Add("Open Windows Start -> 'Turn Windows features on or off'.");
                steps.Add("Check 'Windows Hypervisor Platform' and click OK.");
                steps.Add("Restart Windows when prompted, then re-run capability verification.");
            }

            return new WhpxReadinessGuidance(
                IsWhpxReady: false,
                StatusSummary: "WHPX is not currently active.",
                BlockerReason: blocker,
                OfficialEnablementSteps: steps.AsReadOnly(),
                RequiresRebootAfterEnable: true,
                CanReverify: true);
        }

        private static string SanitizeOutput(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            string singleLine = string.Join(" | ",
                raw.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            return singleLine.Length > 512 ? singleLine[..512] + "..." : singleLine;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _gate.Dispose();
        }
    }
}

