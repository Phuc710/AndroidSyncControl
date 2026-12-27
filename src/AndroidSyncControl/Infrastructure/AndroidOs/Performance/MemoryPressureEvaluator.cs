using System;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Host.Monitoring;
using AndroidSyncControl.Infrastructure.Host.Resources;
using AndroidSyncControl.Infrastructure.Kernel;

namespace AndroidSyncControl.Infrastructure.AndroidOs.Performance
{
    /// <summary>
    /// Thin L4 adapter over L1 canonical <see cref="AdaptiveResourceScheduler"/> (Single Source of Truth
    /// for memory pressure hysteresis) and L3 <see cref="GuestMemoryValidationService"/>.
    /// Zero duplicate hysteresis state machine; strictly separates Host, Guest, Framework, and App memory.
    /// </summary>
    public sealed class MemoryPressureEvaluator
    {
        private readonly AdaptiveResourceScheduler _scheduler;

        public MemoryPressureLevel CurrentPressure => _scheduler.CurrentPressure;

        public MemoryPressureEvaluator(
            AdaptiveResourceScheduler canonicalScheduler)
        {
            _scheduler = canonicalScheduler ?? throw new ArgumentNullException(nameof(canonicalScheduler));
        }

        public MemoryPressureEvaluator(ResourcePolicyConfig? resourcePolicy = null, double hysteresisMarginPercent = 4.0)
        {
            var basePolicy = resourcePolicy ?? new ResourcePolicyConfig();
            double clamped = Math.Clamp(hysteresisMarginPercent, 0.0, 20.0);
            var effectivePolicy = Math.Abs(basePolicy.PressureHysteresisPercent - clamped) < 0.001
                ? basePolicy
                : basePolicy with { PressureHysteresisPercent = clamped };
            _scheduler = new AdaptiveResourceScheduler(effectivePolicy);
        }

        /// <summary>
        /// Delegates directly to L1 canonical AdaptiveResourceScheduler.ClassifyPressureWithHysteresis (SSOT).
        /// </summary>
        public MemoryPressureLevel UpdateWithHysteresis(double usedPercent)
            => _scheduler.ClassifyPressureWithHysteresis(usedPercent);

        public FrameworkMemoryOptimizationSnapshot BuildMemorySnapshot(
            HostInfrastructureStatusSnapshot? hostSnap,
            GuestMemoryCompatibilityReport? guestMemReport)
        {
            long? hostAvailMb = hostSnap?.Hardware?.MemoryInfo is { IsAvailable: true } m
                ? m.AvailablePhysicalBytes / (1024L * 1024L)
                : null;

            if (hostSnap?.Hardware?.MemoryInfo is { IsAvailable: true, TotalPhysicalBytes: > 0 } mi)
            {
                double usedPct = 100.0 * (mi.TotalPhysicalBytes - mi.AvailablePhysicalBytes) / mi.TotalPhysicalBytes;
                UpdateWithHysteresis(usedPct);
            }

            var effectivePressure = hostSnap?.LastResourceAdmission?.MemoryPressure is { } admP && admP > CurrentPressure
                ? admP
                : CurrentPressure;

            var admission = guestMemReport?.Pressure.HostAdmissionDecision
                            ?? hostSnap?.LastResourceAdmission?.Admission
                            ?? AdmissionDecision.Rejected;

            long? configuredGuestMb = null;
            if (guestMemReport?.Accounting.ConfiguredGuestRam is { Availability: MetricAvailability.Available } gMem &&
                gMem.TryGetBytes(out long gBytes))
            {
                configuredGuestMb = gBytes / (1024L * 1024L);
            }
            else if (hostSnap?.LastResourceAdmission is { GuestRamMb: > 0 } plan)
            {
                configuredGuestMb = plan.GuestRamMb;
            }

            bool deferred = effectivePressure is MemoryPressureLevel.High or MemoryPressureLevel.Critical;

            return new FrameworkMemoryOptimizationSnapshot(
                EffectivePressure: effectivePressure,
                HostAdmission: admission,
                HostAvailableMb: hostAvailMb,
                ConfiguredGuestRamMb: configuredGuestMb,
                FrameworkRuntimeMemoryAvailability: MetricAvailability.Unavailable,
                FrameworkMemoryBytes: null,
                AppRuntimeMemoryAvailability: MetricAvailability.Unavailable,
                ApplicationMemoryBytes: null,
                BackgroundWorkDeferred: deferred,
                Summary: $"HostAvail={hostAvailMb?.ToString() ?? "?"}MB, GuestCfg={configuredGuestMb?.ToString() ?? "?"}MB, Pressure={effectivePressure}, Admission={admission}, RuntimeFramework/App=Unavailable.");
        }
    }
}
