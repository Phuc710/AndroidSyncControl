using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Host.Discovery;
using AndroidSyncControl.Infrastructure.Host.Storage;
using AndroidSyncControl.Infrastructure.Host.Virtualization;
using AndroidSyncControl.Infrastructure.Virtualization;

namespace AndroidSyncControl.Infrastructure.AndroidOs
{
    /// <summary>
    /// L4.1 / L4.1B — Thin Canonical Orchestrator for Reproducible Android Development Builds.
    /// Delegates cleanly to SRP internal modules: <see cref="ToolchainDiscovery"/>, <see cref="BuildCache"/>,
    /// and <see cref="BuildPipeline"/> while owning adaptive resource admission and concurrency gates.
    /// </summary>
    public sealed class AndroidBuildToolchainService : IDisposable
    {
        public const string AuthorizedFixturePackagePrefix = "com.androidsynccontrol.qa.";
        private const long MinBuildHostReserveMb = 384;
        private const long NativeToolOverheadMb = 96;

        public static readonly IReadOnlyDictionary<BuildStageId, IReadOnlyList<BuildStageId>> BuildDependencyGraph =
            new Dictionary<BuildStageId, IReadOnlyList<BuildStageId>>
            {
                [BuildStageId.ManifestValidation] = Array.Empty<BuildStageId>(),
                [BuildStageId.AidlGeneration] = new[] { BuildStageId.ManifestValidation },
                [BuildStageId.JavaCompilation] = new[] { BuildStageId.ManifestValidation, BuildStageId.AidlGeneration },
                [BuildStageId.DexCompilation] = new[] { BuildStageId.JavaCompilation },
                [BuildStageId.ApkPackaging] = new[] { BuildStageId.ManifestValidation, BuildStageId.DexCompilation },
                [BuildStageId.DevelopmentSigning] = new[] { BuildStageId.ApkPackaging },
            };

        private readonly HostInfrastructureController? _hostController;
        private readonly ToolchainDiscovery _discovery;
        private readonly BuildPipeline _pipeline;

        private readonly SemaphoreSlim _discoveryGate = new(1, 1);
        private readonly SemaphoreSlim _serialBuildGate = new(1, 1);
        private readonly SemaphoreSlim _parallelBuildGate = new(2, 2);
        private volatile AndroidBuildToolchainInventory? _cachedInventory;
        private int _disposed;

        public AndroidBuildToolchainService(
            AndroidSdkDiscoveryService sdkDiscovery,
            SnapshotIntegrityManager storageManager,
            HostInfrastructureController? hostController = null,
            Func<string, string, TimeSpan, CancellationToken, Task<ProcessExecutionResult>>? processRunnerOverride = null,
            Func<string, string?>? envReaderOverride = null)
        {
            ArgumentNullException.ThrowIfNull(sdkDiscovery);
            ArgumentNullException.ThrowIfNull(storageManager);

            _hostController = hostController;
            var processRunner = processRunnerOverride ?? HypervisorCapabilityService.RunProcessAsync;
            var envReader = envReaderOverride ?? Environment.GetEnvironmentVariable;

            _discovery = new ToolchainDiscovery(sdkDiscovery, processRunner, envReader);
            _pipeline = new BuildPipeline(processRunner);
        }

        public void InvalidateToolchainCache() => _cachedInventory = null;

        /// <summary>
        /// Adaptive Build Resource Admission — decoupled from heavy AVD Guest RAM admission.
        /// Evaluates actual host available RAM &amp; CPU cores to pick Rejected, ApprovedSerialLowMemory (-Xmx256m, 1 worker),
        /// or ApprovedParallel (-Xmx512m, up to 2 workers). Zero machine-specific hardcoding.
        /// </summary>
        public static BuildResourceAdmissionPlan EvaluateBuildResourceAdmission(HostHardwareSnapshot? hw)
        {
            if (hw is null || !hw.MemoryInfo.IsAvailable || hw.MemoryInfo.TotalPhysicalBytes <= 0)
            {
                return new BuildResourceAdmissionPlan(
                    BuildAdmissionDecision.ApprovedSerialLowMemory,
                    HostAvailableMemoryMb: 0,
                    HostBuildReserveMb: MinBuildHostReserveMb,
                    EstimatedCompilerNeedMb: 256 + NativeToolOverheadMb,
                    RecommendedJvmHeapMb: 256,
                    MaxConcurrentBuilds: 1,
                    Reason: "Host hardware snapshot unavailable; defaulting to conservative low-memory serial build (-Xmx256m, 1 worker).");
            }

            long availMb = hw.MemoryInfo.AvailablePhysicalBytes / (1024L * 1024L);
            long minLowMemNeedMb = 256 + NativeToolOverheadMb;
            long parallelNeedMb = (512 + NativeToolOverheadMb) * 2;

            if (availMb < MinBuildHostReserveMb + minLowMemNeedMb)
            {
                return new BuildResourceAdmissionPlan(
                    BuildAdmissionDecision.Rejected,
                    HostAvailableMemoryMb: availMb,
                    HostBuildReserveMb: MinBuildHostReserveMb,
                    EstimatedCompilerNeedMb: minLowMemNeedMb,
                    RecommendedJvmHeapMb: 0,
                    MaxConcurrentBuilds: 0,
                    Reason: $"Build admission rejected: available RAM ({availMb} MB) < safe minimum ({MinBuildHostReserveMb} MB reserve + {minLowMemNeedMb} MB compiler budget).");
            }

            int logicalCores = Math.Max(1, hw.CpuInfo.LogicalCores);
            if (availMb >= MinBuildHostReserveMb + parallelNeedMb + 512 && logicalCores >= 4)
            {
                int workers = Math.Min(2, Math.Max(1, logicalCores / 4));
                return new BuildResourceAdmissionPlan(
                    BuildAdmissionDecision.ApprovedParallel,
                    HostAvailableMemoryMb: availMb,
                    HostBuildReserveMb: MinBuildHostReserveMb,
                    EstimatedCompilerNeedMb: 512 + NativeToolOverheadMb,
                    RecommendedJvmHeapMb: 512,
                    MaxConcurrentBuilds: workers,
                    Reason: $"Build admitted in parallel mode ({availMb} MB free, {logicalCores} cores -> -Xmx512m, {workers} workers).");
            }

            return new BuildResourceAdmissionPlan(
                BuildAdmissionDecision.ApprovedSerialLowMemory,
                HostAvailableMemoryMb: availMb,
                HostBuildReserveMb: MinBuildHostReserveMb,
                EstimatedCompilerNeedMb: minLowMemNeedMb,
                RecommendedJvmHeapMb: 256,
                MaxConcurrentBuilds: 1,
                Reason: $"Build admitted in low-resource serial mode ({availMb} MB free -> -Xmx256m, 1 worker; decoupled from AVD Guest RAM admission).");
        }

        public async Task<AndroidBuildToolchainInventory> DiscoverToolchainAsync(
            bool forceRefresh = false,
            CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ct.ThrowIfCancellationRequested();

            var cached = _cachedInventory;
            if (!forceRefresh && cached is not null && (DateTimeOffset.UtcNow - cached.CapturedAtUtc) < TimeSpan.FromMinutes(2))
                return cached;

            await _discoveryGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                ct.ThrowIfCancellationRequested();

                cached = _cachedInventory;
                if (!forceRefresh && cached is not null && (DateTimeOffset.UtcNow - cached.CapturedAtUtc) < TimeSpan.FromMinutes(2))
                    return cached;

                var inv = await _discovery.DiscoverAsync(forceRefresh, ct).ConfigureAwait(false);
                _cachedInventory = inv;
                return inv;
            }
            finally
            {
                _discoveryGate.Release();
            }
        }

        public async Task<FixtureBuildReport> BuildProjectFixtureAsync(
            string fixtureRootDir,
            string outputWorkDir,
            bool forceRebuild = false,
            TimeSpan? commandTimeout = null,
            HostHardwareSnapshot? hostSnapshotOverride = null,
            CancellationToken ct = default,
            string? extraJniLibsDir = null)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ct.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(fixtureRootDir) || fixtureRootDir.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
                throw new ArgumentException("Invalid fixture root directory.", nameof(fixtureRootDir));
            if (string.IsNullOrWhiteSpace(outputWorkDir) || outputWorkDir.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
                throw new ArgumentException("Invalid output work directory.", nameof(outputWorkDir));

            var sw = Stopwatch.StartNew();
            string fullFixtureDir = Path.GetFullPath(fixtureRootDir);
            string fullOutDir = Path.GetFullPath(outputWorkDir);
            string fixtureName = Path.GetFileName(fullFixtureDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

            var hwSnap = hostSnapshotOverride ?? _hostController?.GetStatusSnapshot().Hardware;
            var buildAdmission = EvaluateBuildResourceAdmission(hwSnap);
            if (buildAdmission.Decision == BuildAdmissionDecision.Rejected)
            {
                sw.Stop();
                return BuildPipeline.BuildAbortReport(
                    fixtureName, fullFixtureDir, null, false,
                    BuildStageStatus.Blocked, BuildStageStatus.Blocked, true, 0,
                    new List<BuildStageExecutionResult>(), new List<string>(), new List<string> { buildAdmission.Reason },
                    sw.ElapsedMilliseconds, buildAdmission);
            }

            bool serialLowMem = buildAdmission.Decision == BuildAdmissionDecision.ApprovedSerialLowMemory;
            var timeout = commandTimeout ?? TimeSpan.FromSeconds(60);
            SemaphoreSlim buildGate = serialLowMem ? _serialBuildGate : _parallelBuildGate;

            await buildGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ct.ThrowIfCancellationRequested();
                var toolchain = await DiscoverToolchainAsync(forceRefresh: false, ct).ConfigureAwait(false);
                return await _pipeline.ExecuteAsync(
                    fixtureName, fullFixtureDir, fullOutDir, toolchain, buildAdmission, forceRebuild, timeout, sw, ct, extraJniLibsDir).ConfigureAwait(false);
            }
            finally
            {
                buildGate.Release();
            }
        }

        public static string ComputeContentAddressedHash(string rootDir, IReadOnlyList<string> sortedInputPaths)
            => BuildCache.ComputeContentAddressedHash(rootDir, sortedInputPaths);

        public static long CleanupBuildDirectory(string outputWorkDir)
            => BuildCache.CleanupDirectory(outputWorkDir);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _discoveryGate.Dispose();
            _serialBuildGate.Dispose();
            _parallelBuildGate.Dispose();
        }
    }
}

