using System;
using System.Collections.Generic;
using System.Linq;
using AndroidSyncControl.Infrastructure.Host.Discovery;

namespace AndroidSyncControl.Infrastructure.Host.Resources
{
    public enum AdmissionDecision
    {
        Approved = 0,
        ApprovedDegraded = 1,
        Rejected = 2,
    }

    public enum MemoryPressureLevel
    {
        Unknown = 0,
        Normal = 1,
        Moderate = 2,
        High = 3,
        Critical = 4,
    }

    /// <summary>
    /// Centralized, validated resource scheduling policy (Single Source of Truth — zero scattered magic numbers).
    /// </summary>
    public sealed record ResourcePolicyConfig
    {
        // Memory policy
        public long MinHostReserveMb { get; init; } = 2048;
        public long MinHostAvailableBufferMb { get; init; } = 1024;
        public int MinGuestRamMb { get; init; } = 2048;
        public int MaxGuestRamMb { get; init; } = 8192;
        public int RamAlignmentStepMb { get; init; } = 512;
        public double VirtualizationOverheadRatio { get; init; } = 0.15;
        public long VirtualizationBaseOverheadMb { get; init; } = 256;
        public double PressureModeratePercent { get; init; } = 75.0;
        public double PressureHighPercent { get; init; } = 85.0;
        public double PressureCriticalPercent { get; init; } = 92.0;
        public double PressureHysteresisPercent { get; init; } = 4.0;

        // CPU policy
        public int MinHostReservedLogicalCores { get; init; } = 2;
        public int MinGuestVcpu { get; init; } = 2;
        public int MaxGuestVcpu { get; init; } = 6;
        public double MaxVcpuPerPhysicalCoreRatio { get; init; } = 1.5;
        public double HighContentionCpuPercent { get; init; } = 80.0;

        // GPU policy
        public string PreferredDiscreteGpuBackend { get; init; } = "host";
        public string IntegratedGpuBackend { get; init; } = "angle_indirect";
        public string SoftwareFallbackGpuBackend { get; init; } = "swiftshader_indirect";
        public long MinRecommendedVramMbForDiscreteHost { get; init; } = 1024;

        public void Validate()
        {
            if (MinHostReserveMb < 512)
                throw new ArgumentOutOfRangeException(nameof(MinHostReserveMb), "Must be >= 512 MB.");
            if (MinHostAvailableBufferMb < 256)
                throw new ArgumentOutOfRangeException(nameof(MinHostAvailableBufferMb), "Must be >= 256 MB.");
            if (MinGuestRamMb < 512 || MaxGuestRamMb < MinGuestRamMb)
                throw new ArgumentOutOfRangeException(nameof(MinGuestRamMb), "Invalid guest RAM bounds.");
            if (RamAlignmentStepMb < 64 || (RamAlignmentStepMb % 64) != 0)
                throw new ArgumentOutOfRangeException(nameof(RamAlignmentStepMb), "Must be a positive multiple of 64 MB.");
            if (VirtualizationOverheadRatio < 0.0 || VirtualizationOverheadRatio > 1.0)
                throw new ArgumentOutOfRangeException(nameof(VirtualizationOverheadRatio), "Must be in [0.0, 1.0].");
            if (VirtualizationBaseOverheadMb < 0)
                throw new ArgumentOutOfRangeException(nameof(VirtualizationBaseOverheadMb), "Must be >= 0.");
            if (!(PressureModeratePercent < PressureHighPercent && PressureHighPercent < PressureCriticalPercent && PressureCriticalPercent <= 100.0))
                throw new ArgumentOutOfRangeException(nameof(PressureModeratePercent), "Pressure thresholds must be strictly increasing <= 100.");
            if (PressureHysteresisPercent < 0.0 || PressureHysteresisPercent >= 15.0)
                throw new ArgumentOutOfRangeException(nameof(PressureHysteresisPercent), "Hysteresis must be in [0, 15).");
            if (MinHostReservedLogicalCores < 1)
                throw new ArgumentOutOfRangeException(nameof(MinHostReservedLogicalCores), "Must reserve at least 1 host logical core.");
            if (MinGuestVcpu < 1 || MaxGuestVcpu < MinGuestVcpu)
                throw new ArgumentOutOfRangeException(nameof(MinGuestVcpu), "Invalid guest vCPU bounds.");
            if (MaxVcpuPerPhysicalCoreRatio <= 0.0)
                throw new ArgumentOutOfRangeException(nameof(MaxVcpuPerPhysicalCoreRatio), "Must be > 0.");
        }
    }

    public sealed record GuestResourceRequest(
        int? RequestedVcpuCores = null,
        int? RequestedRamMb = null,
        int ActiveInstances = 1,
        double? CurrentHostCpuUtilizationPercent = null,
        bool HardwareVirtualizationSupported = true);

    public sealed record ResourceAllocationPlan(
        int GuestVcpuCores,
        int GuestRamMb,
        string RecommendedGpuBackend,
        bool MemoryPressureWarning,
        string Rationale,
        AdmissionDecision Admission = AdmissionDecision.Approved,
        MemoryPressureLevel MemoryPressure = MemoryPressureLevel.Normal,
        long TotalPhysicalMemoryMb = 0,
        long AvailablePhysicalMemoryMb = 0,
        int? RequestedGuestRamMb = null,
        long HostReserveMb = 0,
        long EstimatedOverheadMb = 0,
        string DecisionReason = "",
        IReadOnlyList<string>? DiagnosticWarnings = null,
        int RequiredGuestRamMb = 0,
        long TotalRequiredRamMb = 0)
    {
        public IReadOnlyList<string> Warnings => DiagnosticWarnings ?? Array.Empty<string>();
    }

    /// <summary>
    /// L1.3 / L1.4 / L1.5 — Adaptive CPU, Memory &amp; GPU Resource Scheduler.
    /// Enforces memory admission control, hysteresis-stabilized pressure classification,
    /// contention-aware vCPU budgeting, and capability-based graphics backend selection.
    /// Thread-safe for concurrent resource evaluation.
    /// </summary>
    public sealed class AdaptiveResourceScheduler
    {
        private readonly ResourcePolicyConfig _policy;
        private readonly object _pressureLock = new();
        private MemoryPressureLevel _lastPressure = MemoryPressureLevel.Normal;

        public ResourcePolicyConfig Policy => _policy;
        public MemoryPressureLevel CurrentPressure { get { lock (_pressureLock) return _lastPressure; } }

        public AdaptiveResourceScheduler(ResourcePolicyConfig? policy = null)
        {
            _policy = policy ?? new ResourcePolicyConfig();
            _policy.Validate();
        }

        /// <summary>Backward-compatible overload for single/multi-instance default requests.</summary>
        public ResourceAllocationPlan ComputeBudget(HostHardwareSnapshot host, int activeInstances = 1)
            => ComputeBudget(host, new GuestResourceRequest(ActiveInstances: activeInstances));

        public ResourceAllocationPlan ComputeBudget(HostHardwareSnapshot host, GuestResourceRequest request)
        {
            ArgumentNullException.ThrowIfNull(host);
            ArgumentNullException.ThrowIfNull(request);

            var warnings = new List<string>();

            // 1. Validate request inputs (including negative/overflow checks)
            if (request.ActiveInstances < 1 || request.ActiveInstances > 64)
                return Reject(host, request, MemoryPressureLevel.Unknown, "Invalid request: ActiveInstances must be within [1..64].", warnings);
            if (request.RequestedRamMb.HasValue && request.RequestedRamMb.Value <= 0)
                return Reject(host, request, MemoryPressureLevel.Unknown, "Invalid request: RequestedRamMb must be > 0.", warnings);
            if (request.RequestedVcpuCores.HasValue && request.RequestedVcpuCores.Value <= 0)
                return Reject(host, request, MemoryPressureLevel.Unknown, "Invalid request: RequestedVcpuCores must be > 0.", warnings);

            int baselineReqGuest = request.RequestedRamMb.HasValue
                ? Math.Clamp(request.RequestedRamMb.Value, _policy.MinGuestRamMb, _policy.MaxGuestRamMb)
                : _policy.MinGuestRamMb;
            long baselineOverhead = EstimateOverheadMb(baselineReqGuest);
            int totalReqGuestAll;
            long totalOverheadAll;
            try
            {
                totalReqGuestAll = checked(baselineReqGuest * request.ActiveInstances);
                totalOverheadAll = checked(baselineOverhead * request.ActiveInstances);
            }
            catch (OverflowException)
            {
                return Reject(host, request, MemoryPressureLevel.Unknown, "Invalid request: memory budget integer overflow.", warnings);
            }

            // 2. Validate host memory capability (never fabricate RAM on discovery failure)
            var memInfo = host.MemoryInfo;
            if (!memInfo.IsAvailable || memInfo.TotalPhysicalBytes <= 0 || memInfo.AvailablePhysicalBytes < 0)
            {
                warnings.Add(memInfo.DiagnosticError ?? "Host memory discovery unavailable.");
                return Reject(host, request, MemoryPressureLevel.Unknown, "Memory admission rejected: host memory capability is unavailable.", warnings,
                    reqGuestMb: totalReqGuestAll, overheadMb: totalOverheadAll);
            }

            long totalMb = memInfo.TotalPhysicalBytes / (1024L * 1024L);
            long availMb = memInfo.AvailablePhysicalBytes / (1024L * 1024L);

            // 3. Classify memory pressure with hysteresis
            double usedPercent = totalMb > 0 ? (1.0 - (double)availMb / totalMb) * 100.0 : 100.0;
            MemoryPressureLevel pressure = ClassifyPressureWithHysteresis(usedPercent);

            // 4. Memory budgeting & admission control (account for host reserve + virtualization overhead)
            long maxFromTotal = totalMb - _policy.MinHostReserveMb;
            long maxFromAvail = availMb - _policy.MinHostAvailableBufferMb;
            long allocatableTotalPoolMb = Math.Min(maxFromTotal, maxFromAvail);

            long minTotalNeeded = checked((long)totalReqGuestAll + totalOverheadAll);

            if (maxFromTotal < minTotalNeeded)
            {
                warnings.Add($"Host total RAM ({totalMb} MB) minus reserve ({_policy.MinHostReserveMb} MB) = {maxFromTotal} MB < required {minTotalNeeded} MB.");
                return Reject(host, request, pressure,
                    $"Memory admission rejected: insufficient host reserve (need {minTotalNeeded} MB including {totalOverheadAll} MB overhead, total budget {Math.Max(0, maxFromTotal)} MB).",
                    warnings, totalMb, availMb, totalOverheadAll, totalReqGuestAll, _policy.MinHostReserveMb);
            }

            if (maxFromAvail < minTotalNeeded)
            {
                warnings.Add($"Host available RAM ({availMb} MB) minus buffer ({_policy.MinHostAvailableBufferMb} MB) = {maxFromAvail} MB < required {minTotalNeeded} MB.");
                return Reject(host, request, pressure,
                    $"Memory admission rejected: insufficient available RAM ({availMb} MB free; need {minTotalNeeded} MB + {_policy.MinHostAvailableBufferMb} MB host buffer).",
                    warnings, totalMb, availMb, totalOverheadAll, totalReqGuestAll, _policy.MinHostAvailableBufferMb);
            }

            // Compute safe guest RAM budget per instance (accounting for virtualization overhead)
            long perInstanceTotalMb = allocatableTotalPoolMb / request.ActiveInstances;
            long rawGuestMb = (long)Math.Floor((perInstanceTotalMb - _policy.VirtualizationBaseOverheadMb) / (1.0 + _policy.VirtualizationOverheadRatio));
            int targetGuestMb = request.RequestedRamMb.HasValue
                ? Math.Min(request.RequestedRamMb.Value, (int)rawGuestMb)
                : (int)rawGuestMb;

            int alignedGuestRam = (targetGuestMb / _policy.RamAlignmentStepMb) * _policy.RamAlignmentStepMb;
            alignedGuestRam = Math.Clamp(alignedGuestRam, _policy.MinGuestRamMb, _policy.MaxGuestRamMb);
            long actualOverhead = EstimateOverheadMb(alignedGuestRam);

            if (request.RequestedRamMb.HasValue && alignedGuestRam < request.RequestedRamMb.Value)
                warnings.Add($"Requested RAM {request.RequestedRamMb.Value} MB capped to {alignedGuestRam} MB by host budget.");

            // 5. CPU adaptive budgeting (physical + logical awareness, contention awareness)
            var cpuInfo = host.CpuInfo;
            if (cpuInfo.LogicalCores < _policy.MinHostReservedLogicalCores + _policy.MinGuestVcpu)
            {
                warnings.Add($"Low-core-count host detected ({cpuInfo.LogicalCores} logical cores); host reserve reduced to 1 core.");
            }

            int effectiveHostReserveCores = Math.Min(_policy.MinHostReservedLogicalCores, Math.Max(1, cpuInfo.LogicalCores - _policy.MinGuestVcpu));
            int schedulableLogical = Math.Max(1, cpuInfo.LogicalCores - effectiveHostReserveCores);
            int maxByPhysical = cpuInfo.PhysicalCoreCountAvailable && cpuInfo.PhysicalCores > 0
                ? Math.Max(1, (int)Math.Floor(cpuInfo.PhysicalCores * _policy.MaxVcpuPerPhysicalCoreRatio))
                : schedulableLogical;

            int perInstanceMaxVcpu = Math.Min(schedulableLogical, maxByPhysical) / request.ActiveInstances;
            perInstanceMaxVcpu = Math.Clamp(perInstanceMaxVcpu, 1, _policy.MaxGuestVcpu);

            bool degraded = false;
            if (request.CurrentHostCpuUtilizationPercent.HasValue &&
                request.CurrentHostCpuUtilizationPercent.Value >= _policy.HighContentionCpuPercent)
            {
                perInstanceMaxVcpu = Math.Max(1, perInstanceMaxVcpu - 1);
                degraded = true;
                warnings.Add($"High host CPU contention ({request.CurrentHostCpuUtilizationPercent.Value:F1}%); vCPU budget scaled down to {perInstanceMaxVcpu}.");
            }

            int guestVcpu;
            if (request.RequestedVcpuCores.HasValue)
            {
                if (request.RequestedVcpuCores.Value > perInstanceMaxVcpu)
                {
                    warnings.Add($"Requested {request.RequestedVcpuCores.Value} vCPU exceeds safe host budget ({perInstanceMaxVcpu}); clamped.");
                    degraded = true;
                }
                guestVcpu = Math.Clamp(request.RequestedVcpuCores.Value, 1, perInstanceMaxVcpu);
            }
            else
            {
                guestVcpu = Math.Clamp(perInstanceMaxVcpu, Math.Min(_policy.MinGuestVcpu, perInstanceMaxVcpu), _policy.MaxGuestVcpu);
            }

            if (!request.HardwareVirtualizationSupported)
            {
                degraded = true;
                warnings.Add("Hardware virtualization (WHPX) unavailable; guest will run in degraded mode.");
            }

            // 6. GPU backend selection (capability-based, never relies solely on unreliable VRAM)
            string gpuBackend = SelectGraphicsBackend(host.GpuAdapters, warnings, ref degraded);

            if (pressure is MemoryPressureLevel.High or MemoryPressureLevel.Critical)
            {
                degraded = true;
                warnings.Add($"Host memory pressure is {pressure} ({usedPercent:F1}% used).");
            }

            AdmissionDecision decision = degraded ? AdmissionDecision.ApprovedDegraded : AdmissionDecision.Approved;
            string reason = decision == AdmissionDecision.Approved
                ? "Host resources satisfy safe admission policy."
                : "Admitted in degraded mode due to host resource constraints or capability warnings.";

            string rationale =
                $"[{decision}] Host {cpuInfo.LogicalCores}L/{(cpuInfo.PhysicalCoreCountAvailable ? cpuInfo.PhysicalCores : "?")}P CPU, " +
                $"{totalMb} MB RAM ({availMb} MB avail, {pressure}) -> " +
                $"{guestVcpu} vCPU, {alignedGuestRam} MB RAM (+{actualOverhead} MB overhead), gpu={gpuBackend}.";

            long approvedHostReserve = _policy.MinHostAvailableBufferMb;
            long approvedTotalRequired = checked((long)alignedGuestRam + actualOverhead + approvedHostReserve);
            return new ResourceAllocationPlan(
                GuestVcpuCores: guestVcpu,
                GuestRamMb: alignedGuestRam,
                RecommendedGpuBackend: gpuBackend,
                MemoryPressureWarning: pressure >= MemoryPressureLevel.High,
                Rationale: rationale,
                Admission: decision,
                MemoryPressure: pressure,
                TotalPhysicalMemoryMb: totalMb,
                AvailablePhysicalMemoryMb: availMb,
                RequestedGuestRamMb: request.RequestedRamMb,
                HostReserveMb: approvedHostReserve,
                EstimatedOverheadMb: actualOverhead,
                DecisionReason: reason,
                DiagnosticWarnings: warnings.Count == 0 ? Array.Empty<string>() : warnings.ToArray(),
                RequiredGuestRamMb: alignedGuestRam,
                TotalRequiredRamMb: approvedTotalRequired);
        }

        private long EstimateOverheadMb(int guestRamMb)
            => _policy.VirtualizationBaseOverheadMb + (long)Math.Ceiling(guestRamMb * _policy.VirtualizationOverheadRatio);

        public MemoryPressureLevel ClassifyPressureWithHysteresis(double usedPercent)
        {
            if (double.IsNaN(usedPercent) || double.IsInfinity(usedPercent) || usedPercent < 0.0)
                return CurrentPressure;

            lock (_pressureLock)
            {
                double h = _policy.PressureHysteresisPercent;
                MemoryPressureLevel next = _lastPressure;

                if (usedPercent >= _policy.PressureCriticalPercent)
                    next = MemoryPressureLevel.Critical;
                else if (usedPercent >= _policy.PressureHighPercent)
                    next = (_lastPressure == MemoryPressureLevel.Critical && usedPercent >= _policy.PressureCriticalPercent - h)
                        ? MemoryPressureLevel.Critical
                        : MemoryPressureLevel.High;
                else if (usedPercent >= _policy.PressureModeratePercent)
                    next = (_lastPressure == MemoryPressureLevel.High && usedPercent >= _policy.PressureHighPercent - h)
                        ? MemoryPressureLevel.High
                        : MemoryPressureLevel.Moderate;
                else
                    next = (_lastPressure == MemoryPressureLevel.Moderate && usedPercent >= _policy.PressureModeratePercent - h)
                        ? MemoryPressureLevel.Moderate
                        : MemoryPressureLevel.Normal;

                _lastPressure = next;
                return next;
            }
        }

        private string SelectGraphicsBackend(
            IReadOnlyList<HostGpuAdapter> adapters,
            List<string> warnings,
            ref bool degraded)
        {
            if (adapters is null || adapters.Count == 0)
            {
                degraded = true;
                warnings.Add("No GPU adapter discovered (unknown capability); falling back to software rendering.");
                return _policy.SoftwareFallbackGpuBackend;
            }

            HostGpuAdapter? discrete = null;
            HostGpuAdapter? integrated = null;
            for (int i = 0; i < adapters.Count; i++)
            {
                var a = adapters[i];
                if (discrete is null && (a.Classification == GpuClass.Discrete || a.IsDiscrete))
                    discrete = a;
                else if (integrated is null && a.Classification == GpuClass.Integrated)
                    integrated = a;
            }

            if (discrete is not null)
            {
                if (discrete.IsVramAccurate64Bit)
                {
                    long vramMb = discrete.AdapterRamBytes / (1024L * 1024L);
                    if (vramMb < _policy.MinRecommendedVramMbForDiscreteHost)
                        warnings.Add($"Discrete GPU '{discrete.Name}' reports low VRAM ({vramMb} MB); monitoring recommended.");
                }
                else
                {
                    warnings.Add($"Discrete GPU '{discrete.Name}' VRAM is unverified 32-bit value; not used as sole scheduling criterion.");
                }
                return _policy.PreferredDiscreteGpuBackend;
            }

            if (integrated is not null)
                return _policy.IntegratedGpuBackend;

            // Only virtual/software or unknown adapters present
            degraded = true;
            warnings.Add("Only unknown or virtual display adapters detected; selecting compatible fallback backend.");
            return _policy.SoftwareFallbackGpuBackend;
        }

        private ResourceAllocationPlan Reject(
            HostHardwareSnapshot host,
            GuestResourceRequest request,
            MemoryPressureLevel pressure,
            string reason,
            List<string> warnings,
            long totalMb = 0,
            long availMb = 0,
            long overheadMb = 0,
            int reqGuestMb = 0,
            long? hostReserveOverrideMb = null)
        {
            // Evaluate GPU backend independently of memory admission so hardware graphics capability is never masked by RAM rejection
            bool gpuDegraded = false;
            var gpuWarnings = new List<string>();
            string independentGpuBackend = SelectGraphicsBackend(host.GpuAdapters, gpuWarnings, ref gpuDegraded);

            long requiredReserve = hostReserveOverrideMb ?? _policy.MinHostAvailableBufferMb;
            long totalRequired = checked((long)reqGuestMb + overheadMb + requiredReserve);

            return new ResourceAllocationPlan(
                GuestVcpuCores: 0,
                GuestRamMb: 0,
                RecommendedGpuBackend: independentGpuBackend,
                MemoryPressureWarning: true,
                Rationale: $"[Rejected] {reason}",
                Admission: AdmissionDecision.Rejected,
                MemoryPressure: pressure,
                TotalPhysicalMemoryMb: totalMb,
                AvailablePhysicalMemoryMb: availMb,
                RequestedGuestRamMb: request.RequestedRamMb,
                HostReserveMb: requiredReserve,
                EstimatedOverheadMb: overheadMb,
                DecisionReason: reason,
                DiagnosticWarnings: warnings.Count == 0 ? Array.Empty<string>() : warnings.ToArray(),
                RequiredGuestRamMb: reqGuestMb,
                TotalRequiredRamMb: totalRequired);
        }
    }
}
