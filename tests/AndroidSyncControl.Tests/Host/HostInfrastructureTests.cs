using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Host.Configuration;
using AndroidSyncControl.Infrastructure.Host.Discovery;
using AndroidSyncControl.Infrastructure.Host.Monitoring;
using AndroidSyncControl.Infrastructure.Host.Networking;
using AndroidSyncControl.Infrastructure.Host.Processes;
using AndroidSyncControl.Infrastructure.Host.Resources;
using AndroidSyncControl.Infrastructure.Host.Storage;
using AndroidSyncControl.Infrastructure.Host.Virtualization;
using Xunit;
using Xunit.Abstractions;

namespace AndroidSyncControl.Tests.Host
{
    public sealed class HostInfrastructureTests
    {
        private readonly ITestOutputHelper _output;

        public HostInfrastructureTests(ITestOutputHelper output)
        {
            _output = output;
        }
        private static HostHardwareSnapshot MakeHost(
            int logicalCores = 12,
            int physicalCores = 6,
            long totalGb = 16,
            long availMb = 10240,
            IReadOnlyList<HostGpuAdapter>? gpus = null,
            bool memAvailable = true)
        {
            long totalBytes = totalGb * 1024L * 1024L * 1024L;
            long availBytes = availMb * 1024L * 1024L;
            return new HostHardwareSnapshot(
                OsVersion: "Microsoft Windows NT 10.0.22631.0",
                CpuArchitecture: "X64",
                LogicalCores: logicalCores,
                TotalMemoryBytes: memAvailable ? totalBytes : 0,
                AvailableMemoryBytes: memAvailable ? availBytes : 0,
                GpuAdapters: gpus ?? new List<HostGpuAdapter>
                {
                    new("Discrete Test Adapter", "31.0.15.0", 4L * 1024 * 1024 * 1024, true, GpuClass.Discrete, true),
                },
                SystemDrive: new HostDiskInfo("C:\\", 512L * 1024 * 1024 * 1024, 120L * 1024 * 1024 * 1024),
                CapturedAt: DateTimeOffset.UtcNow,
                Memory: new HostMemoryInfo(memAvailable, memAvailable ? totalBytes : 0, memAvailable ? availBytes : 0, 35, memAvailable ? null : "Simulated Win32 failure"),
                Cpu: new HostCpuInfo("X64", physicalCores, logicalCores, physicalCores > 0));
        }

        [Fact]
        public void AdaptiveScheduler_ComputesSafeBudgetFor16GbDiscreteGpuHost()
        {
            var host = MakeHost(logicalCores: 12, physicalCores: 6, totalGb: 16, availMb: 10240);
            var plan = new AdaptiveResourceScheduler().ComputeBudget(host, activeInstances: 1);

            Assert.Equal(AdmissionDecision.Approved, plan.Admission);
            Assert.Equal(6, plan.GuestVcpuCores);
            Assert.InRange(plan.GuestRamMb, 4096, 8192);
            Assert.Equal(0, plan.GuestRamMb % 512);
            Assert.True(plan.EstimatedOverheadMb > 0);
            Assert.Equal("host", plan.RecommendedGpuBackend);
            Assert.False(plan.MemoryPressureWarning);
        }

        [Fact]
        public void AdaptiveScheduler_RejectsWhenAvailableRamIs053Gb()
        {
            // Mirrors real measured host state: 7.36 GB total, only 0.53 GB (542 MB) available
            var host = MakeHost(logicalCores: 12, physicalCores: 6, totalGb: 7, availMb: 542);
            var plan = new AdaptiveResourceScheduler().ComputeBudget(host, activeInstances: 1);

            Assert.Equal(AdmissionDecision.Rejected, plan.Admission);
            Assert.Equal(0, plan.GuestRamMb);
            Assert.Equal(0, plan.GuestVcpuCores);
            Assert.True(plan.MemoryPressureWarning);
            Assert.Contains("insufficient available RAM", plan.DecisionReason, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void AdaptiveScheduler_RejectsWhenHostReserveInsufficient()
        {
            var host = MakeHost(logicalCores: 4, physicalCores: 4, totalGb: 3, availMb: 2800);
            var plan = new AdaptiveResourceScheduler().ComputeBudget(host, activeInstances: 1);

            Assert.Equal(AdmissionDecision.Rejected, plan.Admission);
            Assert.Equal(0, plan.GuestRamMb);
            Assert.Contains("insufficient host reserve", plan.DecisionReason, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void AdaptiveScheduler_RejectsOnMemoryDiscoveryFailure()
        {
            var host = MakeHost(memAvailable: false);
            var plan = new AdaptiveResourceScheduler().ComputeBudget(host, activeInstances: 1);

            Assert.Equal(AdmissionDecision.Rejected, plan.Admission);
            Assert.Equal(MemoryPressureLevel.Unknown, plan.MemoryPressure);
            Assert.Equal(0, plan.GuestRamMb);
            Assert.Equal(0, plan.GuestVcpuCores);
            Assert.NotEmpty(plan.Warnings);
        }

        [Fact]
        public void AdaptiveScheduler_ValidatesPolicyAndRejectsInvalidRequests()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                new AdaptiveResourceScheduler(new ResourcePolicyConfig { MinHostReserveMb = 100 }));
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                new AdaptiveResourceScheduler(new ResourcePolicyConfig { MinGuestRamMb = 4096, MaxGuestRamMb = 2048 }));
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                new AdaptiveResourceScheduler(new ResourcePolicyConfig { PressureModeratePercent = 90, PressureHighPercent = 85 }));

            var sched = new AdaptiveResourceScheduler();
            var host = MakeHost();
            Assert.Equal(AdmissionDecision.Rejected, sched.ComputeBudget(host, new GuestResourceRequest(RequestedRamMb: -1)).Admission);
            Assert.Equal(AdmissionDecision.Rejected, sched.ComputeBudget(host, new GuestResourceRequest(RequestedVcpuCores: 0)).Admission);
            Assert.Equal(AdmissionDecision.Rejected, sched.ComputeBudget(host, new GuestResourceRequest(ActiveInstances: 0)).Admission);
        }

        [Fact]
        public void AdaptiveScheduler_HandlesLowCoreHostAndCpuContention()
        {
            var lowCoreHost = MakeHost(logicalCores: 2, physicalCores: 2, totalGb: 16, availMb: 10240);
            var sched = new AdaptiveResourceScheduler();

            var plan = sched.ComputeBudget(lowCoreHost, new GuestResourceRequest(RequestedVcpuCores: 4));
            Assert.Equal(AdmissionDecision.ApprovedDegraded, plan.Admission);
            Assert.Equal(1, plan.GuestVcpuCores);
            Assert.NotEmpty(plan.Warnings);

            var busyHost = MakeHost(logicalCores: 12, physicalCores: 6, totalGb: 16, availMb: 10240);
            var normalPlan = sched.ComputeBudget(busyHost, new GuestResourceRequest(CurrentHostCpuUtilizationPercent: 25.0));
            var busyPlan = sched.ComputeBudget(busyHost, new GuestResourceRequest(CurrentHostCpuUtilizationPercent: 88.0));
            Assert.True(busyPlan.GuestVcpuCores < normalPlan.GuestVcpuCores);
            Assert.Equal(AdmissionDecision.ApprovedDegraded, busyPlan.Admission);
        }

        [Fact]
        public void AdaptiveScheduler_HandlesUnknownGpuAndIntegratedFallback()
        {
            var sched = new AdaptiveResourceScheduler();

            var noGpuHost = MakeHost(gpus: Array.Empty<HostGpuAdapter>());
            var noGpuPlan = sched.ComputeBudget(noGpuHost);
            Assert.Equal("swiftshader_indirect", noGpuPlan.RecommendedGpuBackend);
            Assert.Equal(AdmissionDecision.ApprovedDegraded, noGpuPlan.Admission);

            var integratedHost = MakeHost(gpus: new List<HostGpuAdapter>
            {
                new("Integrated Graphics", "30.0.1", 512L * 1024 * 1024, false, GpuClass.Integrated, false),
            });
            var integratedPlan = sched.ComputeBudget(integratedHost);
            Assert.Equal("angle_indirect", integratedPlan.RecommendedGpuBackend);
            Assert.Equal(AdmissionDecision.Approved, integratedPlan.Admission);
        }

        [Fact]
        public void AdaptiveScheduler_MemoryPressureHysteresisPreventsFlapping()
        {
            var sched = new AdaptiveResourceScheduler(new ResourcePolicyConfig
            {
                PressureModeratePercent = 75.0,
                PressureHighPercent = 85.0,
                PressureCriticalPercent = 92.0,
                PressureHysteresisPercent = 4.0,
            });

            // 94% used -> Critical
            var p1 = sched.ComputeBudget(MakeHost(totalGb: 16, availMb: 980));
            Assert.Equal(MemoryPressureLevel.Critical, p1.MemoryPressure);

            // 90% used (within 4% hysteresis band below 92%) -> stays Critical
            var p2 = sched.ComputeBudget(MakeHost(totalGb: 16, availMb: 1638));
            Assert.Equal(MemoryPressureLevel.Critical, p2.MemoryPressure);

            // 86% used (below 92% - 4% = 88%) -> drops cleanly to High
            var p3 = sched.ComputeBudget(MakeHost(totalGb: 16, availMb: 2290));
            Assert.Equal(MemoryPressureLevel.High, p3.MemoryPressure);
        }

        [Fact]
        public void AdaptiveScheduler_ConcurrentEvaluationIsThreadSafe()
        {
            var sched = new AdaptiveResourceScheduler();
            var host = MakeHost(logicalCores: 12, physicalCores: 6, totalGb: 16, availMb: 10240);
            var results = new ConcurrentBag<ResourceAllocationPlan>();

            Parallel.For(0, 64, _ =>
            {
                results.Add(sched.ComputeBudget(host, activeInstances: 1));
            });

            Assert.Equal(64, results.Count);
            Assert.All(results, r =>
            {
                Assert.Equal(AdmissionDecision.Approved, r.Admission);
                Assert.Equal(6, r.GuestVcpuCores);
            });
        }

        [Fact]
        public async Task HostHardwareDiscovery_LiveProbeReturnsAccurateTopologyAndUsesCache()
        {
            using var discovery = new HostHardwareDiscovery(
                staticCacheTtl: TimeSpan.FromMinutes(5),
                dynamicCacheTtl: TimeSpan.FromSeconds(5));

            var sw = Stopwatch.StartNew();
            var snap1 = await discovery.DiscoverAsync(forceRefresh: true);
            sw.Stop();
            var snap2 = await discovery.DiscoverAsync(forceRefresh: false);

            Assert.True(snap1.MemoryInfo.IsAvailable);
            Assert.True(snap1.MemoryInfo.TotalPhysicalBytes > 0);
            Assert.True(snap1.CpuInfo.LogicalCores >= 1);
            Assert.True(snap1.CpuInfo.PhysicalCoreCountAvailable);
            Assert.True(snap1.CpuInfo.PhysicalCores >= 1);
            Assert.Same(snap1, snap2); // dynamic cache hit
            Assert.True(sw.ElapsedMilliseconds < 2000, $"Expected fast Win32/Registry probe, got {sw.ElapsedMilliseconds}ms");
        }

        [Fact]
        public void LifecycleFsm_EnforcesValidTransitionsAndCircuitBreaker()
        {
            var fsm = new InstanceLifecycleStateMachine(maxConsecutiveFailures: 2);

            Assert.Equal(InstanceState.Stopped, fsm.State);
            Assert.False(fsm.TryTransition(InstanceState.Running, "illegal jump"));

            Assert.True(fsm.TryTransition(InstanceState.Initializing, "start"));
            Assert.True(fsm.TryTransition(InstanceState.Booting, "qemu launched"));
            Assert.True(fsm.TryTransition(InstanceState.Failed, "boot timeout #1"));
            Assert.False(fsm.IsCircuitOpen);
            Assert.Equal(TimeSpan.FromSeconds(2), fsm.ComputeRecoveryBackoff());

            Assert.True(fsm.TryTransition(InstanceState.Recovering, "auto-retry"));
            Assert.True(fsm.TryTransition(InstanceState.Failed, "boot timeout #2"));
            Assert.True(fsm.IsCircuitOpen);
            Assert.Equal(TimeSpan.FromSeconds(4), fsm.ComputeRecoveryBackoff());
            Assert.False(fsm.TryTransition(InstanceState.Recovering, "blocked by circuit breaker"));

            fsm.ResetCircuit();
            Assert.False(fsm.IsCircuitOpen);
        }

        [Fact]
        public void SnapshotIntegrityManager_DetectsConfigChangesAndVersionMismatch()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l1_snap_{Guid.NewGuid():N}");
            try
            {
                string snapDir = Path.Combine(tempDir, "snap_clean");
                string cfgPath = Path.Combine(tempDir, "config.ini");
                SnapshotIntegrityManager.WriteAllTextAtomic(cfgPath, "hw.ramSize=4096\n");

                var mgr = new SnapshotIntegrityManager();
                mgr.WriteManifest(snapDir, "snap_clean", "35.2.10", "android-34", cfgPath);

                Assert.True(mgr.ValidateManifest(snapDir, "35.2.10", "android-34", cfgPath).IsValid);
                Assert.False(mgr.ValidateManifest(snapDir, "35.3.0", "android-34", cfgPath).IsValid);

                SnapshotIntegrityManager.WriteAllTextAtomic(cfgPath, "hw.ramSize=2048\n");
                Assert.False(mgr.ValidateManifest(snapDir, "35.2.10", "android-34", cfgPath).IsValid);
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public void PortAllocationService_AllocatesUniqueEvenOddPairsAndReleasesCleanly()
        {
            var svc = new PortAllocationService(minEvenPort: 5600, maxEvenPort: 5610);
            var p1 = svc.Allocate("avd_01");
            var p2 = svc.Allocate("avd_02");

            Assert.Equal(0, p1.ConsolePort % 2);
            Assert.Equal(p1.ConsolePort + 1, p1.AdbPort);
            Assert.NotEqual(p1.ConsolePort, p2.ConsolePort);
            Assert.Equal($"emulator-{p1.ConsolePort}", p1.AdbSerial);

            Assert.True(svc.Release("avd_01"));
            Assert.Single(svc.GetActiveLeases());
        }

        [Fact]
        public void HostMetricsRingBuffer_EnforcesBoundedCapacityAndComputesP95()
        {
            var buf = new HostMetricsRingBuffer(capacity: 4);
            for (int i = 1; i <= 6; i++)
            {
                buf.Record(new HostMetricSample(DateTimeOffset.UtcNow, i * 10.0, 2048, 4096 - i * 100, i * 4.0, 0));
            }

            var snap = buf.Snapshot();
            Assert.Equal(4, snap.Count);
            Assert.Equal(30.0, snap[0].CpuPercent); // oldest 2 evicted

            var summary = buf.Summarize();
            Assert.Equal(4, summary.SampleCount);
            Assert.Equal(45.0, summary.AvgCpuPercent);
            Assert.Equal(24.0, summary.P95FrameTimeMs);
        }

        private sealed record DummyConfig(int SchemaVersion, string MasterAvd);

        [Fact]
        public void AtomicConfigStore_DetectsTamperingAndRollsBackToBackup()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l1_cfg_{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(tempDir);
                var store = new AtomicConfigStore<DummyConfig>(Path.Combine(tempDir, "host.json"));

                store.Save(new DummyConfig(1, "AVD_01"));
                store.Save(new DummyConfig(2, "AVD_02"));
                Assert.True(store.VerifyIntegrity());
                Assert.Equal("AVD_02", store.Load()!.MasterAvd);

                // Tamper with config file
                File.WriteAllText(store.ConfigPath, "{ \"SchemaVersion\": 99, \"MasterAvd\": \"CORRUPT\" }");
                Assert.False(store.VerifyIntegrity());
                Assert.Throws<InvalidDataException>(() => store.Load(requireValidChecksum: true));

                // Rollback restores previous clean backup and refreshes checksum
                Assert.True(store.TryRollback());
                Assert.True(store.VerifyIntegrity());
                Assert.Equal("AVD_01", store.Load()!.MasterAvd);
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public void LifecycleFsm_ConcurrentTransitionsAndSnapshotsMaintainAtomicityAndBoundedHistory()
        {
            var fsm = new InstanceLifecycleStateMachine(maxConsecutiveFailures: 3, maxHistoryCapacity: 10);
            Assert.True(fsm.TryTransition(InstanceState.Initializing, "boot-1"));
            Assert.True(fsm.TryTransition(InstanceState.Booting, "qemu-1"));

            // 32 concurrent threads race to fail; only the first should record Booting->Failed,
            // subsequent ones see Failed==Failed (idempotent, no double-count!)
            int failedWins = 0;
            Parallel.For(0, 32, _ =>
            {
                if (fsm.TryTransition(InstanceState.Failed, "race-fail"))
                    Interlocked.Increment(ref failedWins);
                var snap = fsm.GetSnapshot();
                Assert.True(snap.ConsecutiveFailures <= 1);
            });

            Assert.Equal(32, failedWins); // idempotent returns true, but counter incremented ONCE
            Assert.Equal(1, fsm.ConsecutiveFailures);

            // Atomic TryBeginRecovery: only 1 of 16 racing threads may win Failed->Recovering
            int recoveryWins = 0;
            Parallel.For(0, 16, _ =>
            {
                if (fsm.TryBeginRecovery(out var backoff, "race-recover"))
                {
                    Assert.Equal(TimeSpan.FromSeconds(2), backoff);
                    Interlocked.Increment(ref recoveryWins);
                }
            });
            Assert.Equal(1, recoveryWins);
            Assert.Equal(1, fsm.RecoveryAttempts);
            Assert.Equal(InstanceState.Recovering, fsm.State);

            // Verify history isolation & bounded capacity
            var histBefore = fsm.History;
            Assert.IsType<LifecycleTransition[]>(histBefore);
            for (int i = 0; i < 15; i++)
            {
                fsm.TryTransition(InstanceState.Initializing, $"iter-{i}");
                fsm.TryTransition(InstanceState.Booting, $"iter-{i}");
                fsm.TryTransition(InstanceState.Running, $"iter-{i}");
                fsm.TryTransition(InstanceState.Stopping, $"iter-{i}");
                fsm.TryTransition(InstanceState.Stopped, $"iter-{i}");
            }
            Assert.Equal(10, fsm.History.Count);
            Assert.True(histBefore.Count < fsm.History.Count); // earlier snapshot unaffected
        }

        [Fact]
        public async Task HypervisorRunner_PropagatesCancellationAndKillsChildProcess()
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
            var sw = Stopwatch.StartNew();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await HypervisorCapabilityService.RunProcessAsync(
                    "cmd.exe", "/c ping -n 20 127.0.0.1 >nul", TimeSpan.FromSeconds(10), cts.Token));
            sw.Stop();
            Assert.True(sw.ElapsedMilliseconds < 4000, $"Cancellation took too long: {sw.ElapsedMilliseconds}ms");
        }

        [Fact]
        public async Task HypervisorRunner_EnforcesTimeoutAndReturnsTimeoutStatus()
        {
            var res = await HypervisorCapabilityService.RunProcessAsync(
                "cmd.exe", "/c ping -n 20 127.0.0.1 >nul", TimeSpan.FromMilliseconds(250));
            Assert.Equal(ProcessExecutionStatus.Timeout, res.Status);
            Assert.Null(res.ExitCode);
        }

        [Fact]
        public async Task HypervisorRunner_HandlesConcurrentStdoutAndStderrWithoutDeadlock()
        {
            var res = await HypervisorCapabilityService.RunProcessAsync(
                "powershell",
                "-NoProfile -Command \"$s='A'*20000; [Console]::Out.WriteLine($s); [Console]::Error.WriteLine($s)\"",
                TimeSpan.FromSeconds(10));
            Assert.Equal(ProcessExecutionStatus.Success, res.Status);
            Assert.Equal(0, res.ExitCode);
            Assert.True(res.Stdout.Length >= 20000);
            Assert.True(res.Stderr.Length >= 20000);
        }

        [Fact]
        public async Task HypervisorRunner_ReturnsUnsupportedCapabilityOnMissingExecutable()
        {
            var res = await HypervisorCapabilityService.RunProcessAsync(
                "nonexistent_binary_l1_test_xyz.exe", "", TimeSpan.FromSeconds(2));
            Assert.Equal(ProcessExecutionStatus.UnsupportedCapability, res.Status);
            Assert.False(string.IsNullOrWhiteSpace(res.ErrorMessage));
        }

        [Fact]
        public async Task HostHardwareDiscovery_ConcurrentCacheRefreshAndIdempotentDispose()
        {
            var discovery = new HostHardwareDiscovery(
                staticCacheTtl: TimeSpan.FromMinutes(5),
                dynamicCacheTtl: TimeSpan.FromSeconds(5));

            var tasks = Enumerable.Range(0, 32)
                .Select(_ => discovery.DiscoverAsync(forceRefresh: false))
                .ToArray();
            var snapshots = await Task.WhenAll(tasks);

            Assert.All(snapshots, s => Assert.Same(snapshots[0], s));
            Assert.True(snapshots[0].MemoryInfo.IsAvailable);

            // Idempotent Dispose
            discovery.Dispose();
            discovery.Dispose();
            await Assert.ThrowsAsync<ObjectDisposedException>(() => discovery.DiscoverAsync());
        }

        [Fact]
        public void HostMetricsRingBuffer_ConcurrentRecordingDeltaSumAndReset()
        {
            var buf = new HostMetricsRingBuffer(capacity: 256);

            Parallel.For(0, 16, _ =>
            {
                for (int i = 0; i < 100; i++)
                {
                    buf.Record(new HostMetricSample(DateTimeOffset.UtcNow, 40.0, 2048, 3072, 12.5, CrashCount: 1));
                }
            });

            Assert.Equal(256, buf.Count);
            var snap = buf.Snapshot();
            Assert.Equal(256, snap.Count);
            var summary = buf.Summarize();
            Assert.Equal(256, summary.SampleCount);
            Assert.Equal(256, summary.TotalCrashes); // delta sum across bounded window

            buf.Reset();
            Assert.Equal(0, buf.Count);
            Assert.Empty(buf.Snapshot());
            Assert.Equal(0, buf.Summarize().SampleCount);
            Assert.Equal(0, buf.Summarize().TotalCrashes);
        }

        [Fact]
        public void AtomicConfigStore_InterruptedSidecarCommitAndLegacyMigrationAndInvalidBackup()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l1_004_cfg_{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(tempDir);

                // 1. Legacy raw JSON migration
                string legacyPath = Path.Combine(tempDir, "legacy.json");
                File.WriteAllText(legacyPath, "{ \"SchemaVersion\": 1, \"MasterAvd\": \"LEGACY_AVD\" }");
                var legacyStore = new AtomicConfigStore<DummyConfig>(legacyPath, expectedSchemaVersion: 1);
                var migRes = legacyStore.LoadWithRecovery();
                Assert.Equal(ConfigRecoveryStatus.MigratedFromLegacy, migRes.Status);
                Assert.Equal("LEGACY_AVD", migRes.Value!.MasterAvd);
                Assert.True(legacyStore.VerifyIntegrity());

                // 2. Interrupted 2-file commit (primary is valid Envelope v2 gen 2, sidecar .sha256 is stale)
                legacyStore.Save(new DummyConfig(1, "GEN2_AVD"));
                File.WriteAllText(legacyStore.ChecksumPath, "0000stale_sidecar_hash_from_crash");
                var healed = legacyStore.LoadWithRecovery();
                Assert.Equal(ConfigRecoveryStatus.LoadedPrimary, healed.Status);
                Assert.Equal("GEN2_AVD", healed.Value!.MasterAvd);
                Assert.True(legacyStore.VerifyIntegrity());

                // 3. Corrupted primary with valid .bak -> automatic recovery
                File.WriteAllText(legacyPath, "{ BROKEN JSON !!!");
                var recovered = legacyStore.LoadWithRecovery();
                Assert.Equal(ConfigRecoveryStatus.RecoveredFromBackup, recovered.Status);
                Assert.Equal("LEGACY_AVD", recovered.Value!.MasterAvd);

                // 4. Both primary and backup corrupted -> reject invalid backup & preserve original file
                File.WriteAllText(legacyPath, "CORRUPT_PRIMARY_KEEP_ME");
                File.WriteAllText(legacyStore.BackupPath, "CORRUPT_BACKUP");
                var failed = legacyStore.LoadWithRecovery();
                Assert.Equal(ConfigRecoveryStatus.FailedCorruptedNoValidBackup, failed.Status);
                Assert.False(legacyStore.TryRollback());
                Assert.Equal("CORRUPT_PRIMARY_KEEP_ME", File.ReadAllText(legacyPath));
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public void AtomicConfigStore_ConcurrentSaveAndLoadIsThreadSafe()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l1_004_conc_{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(tempDir);
                var store = new AtomicConfigStore<DummyConfig>(Path.Combine(tempDir, "conc.json"));
                store.Save(new DummyConfig(1, "INIT"));

                Parallel.For(0, 24, i =>
                {
                    if (i % 2 == 0)
                        store.Save(new DummyConfig(1, $"AVD_{i}"));
                    else
                    {
                        var r = store.LoadWithRecovery();
                        Assert.Equal(ConfigRecoveryStatus.LoadedPrimary, r.Status);
                        Assert.NotNull(r.Value);
                    }
                });

                Assert.True(store.VerifyIntegrity());
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task SnapshotIntegrityManager_DetectsMissingCorruptedArtifactsAndSupportsCancellation()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l1_004_snap_{Guid.NewGuid():N}");
            try
            {
                string snapDir = Path.Combine(tempDir, "snap_01");
                Directory.CreateDirectory(snapDir);
                string cfgPath = Path.Combine(tempDir, "config.ini");
                string ramArt = Path.Combine(snapDir, "ram.bin");
                string pbArt = Path.Combine(snapDir, "snapshot.pb");

                SnapshotIntegrityManager.WriteAllTextAtomic(cfgPath, "hw.ramSize=4096\n");
                File.WriteAllBytes(ramArt, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 });
                File.WriteAllBytes(pbArt, new byte[] { 9, 10, 11, 12 });

                var mgr = new SnapshotIntegrityManager();
                var manifest = await mgr.WriteManifestAsync(snapDir, "snap_01", "35.2.10", "android-34", cfgPath);
                Assert.Equal(2, manifest.Artifacts!.Count);

                Assert.True((await mgr.ValidateManifestAsync(snapDir, "35.2.10", "android-34", cfgPath, SnapshotVerificationMode.FullChecksum)).IsValid);

                // Bit-flip corruption (same file size!) -> FullChecksum catches it
                File.WriteAllBytes(ramArt, new byte[] { 1, 2, 3, 99, 5, 6, 7, 8 });
                var corruptRes = await mgr.ValidateManifestAsync(snapDir, "35.2.10", "android-34", cfgPath, SnapshotVerificationMode.FullChecksum);
                Assert.False(corruptRes.IsValid);
                Assert.True(corruptRes.RecommendCleanBoot);
                Assert.Contains("Corrupted snapshot artifact", corruptRes.Reason);

                // Missing artifact -> FastMetadata catches it
                File.Delete(pbArt);
                var missingRes = await mgr.ValidateManifestAsync(snapDir, "35.2.10", "android-34", cfgPath, SnapshotVerificationMode.FastMetadata);
                Assert.False(missingRes.IsValid);
                Assert.Contains("Missing snapshot artifact", missingRes.Reason);

                // Cancelled integrity verification
                using var cts = new CancellationTokenSource();
                cts.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    mgr.ValidateManifestAsync(snapDir, "35.2.10", "android-34", cfgPath, SnapshotVerificationMode.FullChecksum, cts.Token));
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public void SnapshotIntegrityManager_StorageAdmissionCleanupAndRetention()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l1_004_stor_{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(tempDir);
                var policy = new StoragePolicyConfig
                {
                    MinDiskReserveBytes = 2L * 1024 * 1024 * 1024,
                    InstanceDiskQuotaBytes = 100L * 1024 * 1024,
                    MaxSnapshotRetentionCount = 2,
                };
                var mgr = new SnapshotIntegrityManager(policy);

                // Insufficient disk space
                var lowSpace = mgr.EvaluateStorageAdmission(
                    tempDir, additionalRequiredBytes: 10L * 1024 * 1024,
                    overrideFreeBytesForTesting: 1L * 1024 * 1024 * 1024,
                    overrideTotalBytesForTesting: 100L * 1024 * 1024 * 1024);
                Assert.Equal(StorageAdmissionDecision.RejectedInsufficientSpace, lowSpace.Decision);
                Assert.Equal(DiskPressureLevel.Critical, lowSpace.Pressure);

                // Quota exceeded
                var overQuota = mgr.EvaluateStorageAdmission(
                    tempDir, additionalRequiredBytes: 150L * 1024 * 1024,
                    overrideFreeBytesForTesting: 50L * 1024 * 1024 * 1024,
                    overrideTotalBytesForTesting: 100L * 1024 * 1024 * 1024);
                Assert.Equal(StorageAdmissionDecision.RejectedQuotaExceeded, overQuota.Decision);

                // Safe temp cleanup: deletes stale owned .tmp, preserves unowned & locked files
                string staleOwned = Path.Combine(tempDir, ".cfg.old.tmp");
                string unownedTmp = Path.Combine(tempDir, "user_note.tmp");
                string lockedOwned = Path.Combine(tempDir, ".cfg.locked.tmp");
                File.WriteAllText(staleOwned, "old");
                File.WriteAllText(unownedTmp, "user");
                File.WriteAllText(lockedOwned, "locked");
                File.SetLastWriteTimeUtc(staleOwned, DateTime.UtcNow.AddHours(-2));
                File.SetLastWriteTimeUtc(lockedOwned, DateTime.UtcNow.AddHours(-2));

                using (var lockStream = new FileStream(lockedOwned, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    var report = mgr.CleanupStaleTempFiles(tempDir, TimeSpan.FromMinutes(10));
                    Assert.Equal(1, report.DeletedCount);
                    Assert.Equal(2, report.SkippedLockedOrProtectedCount);
                }
                Assert.False(File.Exists(staleOwned));
                Assert.True(File.Exists(unownedTmp));
                Assert.True(File.Exists(lockedOwned));

                // Snapshot retention protects active snapshot & unowned dirs
                string snapsRoot = Path.Combine(tempDir, "snapshots");
                string cfgPath = Path.Combine(tempDir, "config.ini");
                File.WriteAllText(cfgPath, "hw.ramSize=4096\n");
                foreach (var name in new[] { "snap_active", "snap_old", "snap_mid", "snap_new" })
                {
                    string d = Path.Combine(snapsRoot, name);
                    Directory.CreateDirectory(d);
                    File.WriteAllText(Path.Combine(d, "data.bin"), name);
                    mgr.WriteManifest(d, name, "35.2.10", "android-34", cfgPath);
                    Thread.Sleep(15);
                }
                string unownedDir = Path.Combine(snapsRoot, "custom_user_folder");
                Directory.CreateDirectory(unownedDir);

                var ret = mgr.EnforceSnapshotRetention(snapsRoot, activeProtectedSnapshotName: "snap_active");
                Assert.Equal(1, ret.DeletedCount); // only snap_old deleted
                Assert.True(Directory.Exists(Path.Combine(snapsRoot, "snap_active")));
                Assert.True(Directory.Exists(unownedDir));
                Assert.False(Directory.Exists(Path.Combine(snapsRoot, "snap_old")));
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task SnapshotIntegrityManager_LargeFileStreamingSha256BoundedMemory()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l1_004_bench_{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(tempDir);
                string largeFile = Path.Combine(tempDir, "test_32mb.bin");
                byte[] chunk = new byte[1024 * 1024];
                new Random(42).NextBytes(chunk);
                await using (var fs = File.Create(largeFile))
                {
                    for (int i = 0; i < 32; i++)
                        await fs.WriteAsync(chunk);
                }

                var mgr = new SnapshotIntegrityManager(new StoragePolicyConfig { StreamingBufferBytes = 64 * 1024 });
                // Measure exact same-thread allocation (avoiding cross-thread await drift on GC.GetAllocatedBytesForCurrentThread)
                long allocBefore = GC.GetAllocatedBytesForCurrentThread();
                string shaSync = SnapshotIntegrityManager.ComputeFileSha256(largeFile, 64 * 1024);
                long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;

                var sw = Stopwatch.StartNew();
                string shaAsync = await mgr.ComputeFileSha256Async(largeFile);
                sw.Stop();

                Assert.Equal(64, shaAsync.Length);
                Assert.Equal(shaSync, shaAsync);
                Assert.True(allocDelta < 1024 * 1024, $"Expected bounded streaming allocation (<1 MB), got {allocDelta} bytes");
                Assert.True(sw.ElapsedMilliseconds < 5000, $"32 MB SHA-256 took too long: {sw.ElapsedMilliseconds}ms");
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task WindowsJobObjectSupervisor_CleansOwnedProcessTreeAndPreservesUnrelatedProcess()
        {
            Process? ownedParent = null;
            Process? unrelated = null;
            var supervisor = new WindowsJobObjectSupervisor(new ProcessLifecyclePolicy { ShutdownTimeout = TimeSpan.FromSeconds(2) });
            try
            {
                Assert.True(supervisor.IsActive);

                // Spawn owned parent (cmd -> child ping) and an unrelated process NOT attached to supervisor
                ownedParent = Process.Start(new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = "/c ping -n 30 127.0.0.1 >nul",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                })!;

                unrelated = Process.Start(new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = "/c ping -n 30 127.0.0.1 >nul",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                })!;

                Assert.True(supervisor.AttachProcess(ownedParent, "avd_test_01"));
                Assert.True(supervisor.VerifyOwnership(ownedParent));
                Assert.False(supervisor.VerifyOwnership(unrelated));

                // Refuses to terminate unrelated process
                Assert.False(await supervisor.TerminateOwnedProcessAsync(unrelated, TimeSpan.FromMilliseconds(200)));
                Assert.False(unrelated.HasExited);

                // Give child ping time to spawn inside ownedParent's process tree
                await Task.Delay(250);

                // Idempotent Dispose closes SafeJobObjectHandle -> OS kernel kills ownedParent + child ping
                supervisor.Dispose();
                supervisor.Dispose();
                Assert.False(supervisor.IsActive);

                // After dispose, attaching is rejected
                Assert.False(supervisor.AttachProcess(unrelated, "avd_test_01"));

                Assert.True(ownedParent.WaitForExit(3000), "Owned process tree was not terminated on Job Object close.");
                Assert.False(unrelated.HasExited, "Unrelated process must NOT be terminated.");
            }
            finally
            {
                supervisor.Dispose();
                try { if (ownedParent is not null && !ownedParent.HasExited) ownedParent.Kill(entireProcessTree: true); } catch { }
                try { if (unrelated is not null && !unrelated.HasExited) unrelated.Kill(entireProcessTree: true); } catch { }
                ownedParent?.Dispose();
                unrelated?.Dispose();
            }
        }

        [Fact]
        public async Task WindowsJobObjectSupervisor_SupervisedLifecycleStartupDuplicatePreventionAndUnexpectedExit()
        {
            using var supervisor = new WindowsJobObjectSupervisor(new ProcessLifecyclePolicy
            {
                StartupTimeout = TimeSpan.FromSeconds(5),
                ShutdownTimeout = TimeSpan.FromSeconds(2),
            });
            var fsm = new InstanceLifecycleStateMachine(maxConsecutiveFailures: 2);
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/c ping -n 30 127.0.0.1 >nul",
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            Process? proc = null;
            try
            {
                // Race two concurrent startups — only 1 must succeed (single-owner)
                var t1 = supervisor.StartSupervisedAsync("avd_01", psi, fsm, async (p, ct) => { await Task.Delay(80, ct); return !p.HasExited; });
                var t2 = supervisor.StartSupervisedAsync("avd_01", psi, fsm, async (p, ct) => { await Task.Delay(80, ct); return !p.HasExited; });
                var results = await Task.WhenAll(t1, t2);

                var started = results.Where(p => p is not null).ToList();
                Assert.Single(started);
                proc = started[0]!;
                Assert.Equal(InstanceState.Running, fsm.State);

                // Simulate unexpected process crash -> event-driven Exited handler moves FSM to Failed
                proc.Kill(entireProcessTree: true);
                Assert.True(proc.WaitForExit(3000));
                var sw = Stopwatch.StartNew();
                while (fsm.State != InstanceState.Failed && sw.ElapsedMilliseconds < 2000)
                    await Task.Delay(25);
                Assert.Equal(InstanceState.Failed, fsm.State);
                Assert.Equal(1, fsm.ConsecutiveFailures);
            }
            finally
            {
                try { if (proc is not null && !proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                proc?.Dispose();
            }
        }

        [Fact]
        public void PortAllocationService_ConcurrentAllocationOccupiedPortOwnershipAndToctouRetry()
        {
            // 1. Occupy port 5700 on loopback so allocator MUST skip 5700/5701
            using var blocker = new TcpListener(IPAddress.Loopback, 5700);
            blocker.Start();

            var svc = new PortAllocationService(new PortAllocationPolicy
            {
                MinEvenPort = 5700,
                MaxEvenPort = 5760,
                MaxAllocationRetries = 4,
                LeaseTtl = TimeSpan.FromMinutes(30),
            });

            // 2. Concurrent allocation across 16 distinct instances -> zero duplicate ports & never picks 5700
            var leases = new ConcurrentBag<EmulatorPortLease>();
            Parallel.For(0, 16, i =>
            {
                leases.Add(svc.Allocate($"inst_{i}", ownerToken: $"owner_{i}"));
            });

            Assert.Equal(16, leases.Count);
            Assert.Equal(16, leases.Select(l => l.ConsolePort).Distinct().Count());
            Assert.DoesNotContain(leases, l => l.ConsolePort == 5700);

            // 3. Ownership validation: duplicate allocation by wrong owner rejected; wrong owner cannot release
            Assert.Throws<InvalidOperationException>(() => svc.Allocate("inst_0", ownerToken: "intruder"));
            Assert.False(svc.Release("inst_0", ownerToken: "intruder"));
            Assert.True(svc.Release("inst_0", ownerToken: "owner_0"));

            // 4. TOCTOU bounded retry: first 2 bind callbacks fail, 3rd succeeds -> confirmed bound
            int attempts = 0;
            var retried = svc.AllocateWithRetry("inst_retry", lease =>
            {
                attempts++;
                return attempts == 3;
            }, ownerToken: "owner_retry");
            Assert.Equal(3, attempts);
            Assert.True(retried.IsConfirmedBound);

            // 5. Stale lease cleanup expires leases past TTL
            int cleaned = svc.CleanupStaleLeases(DateTimeOffset.UtcNow.AddHours(2));
            Assert.Equal(16, cleaned);
            Assert.Empty(svc.GetActiveLeases());
        }

        [Fact]
        public async Task HostController_InitializeRejectsInsufficientResourcesAndHypervisor()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l1_006_ctrl_{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(tempDir);
                string cfgPath = Path.Combine(tempDir, "host-infrastructure.json");
                var statusEvents = new List<HostInfrastructureStatusSnapshot>();

                var lowRamHost = MakeHost(logicalCores: 12, physicalCores: 6, totalGb: 7, availMb: 542);
                var noHv = new HypervisorCapabilityReport(HypervisorBackend.None, false, false, true, "WHPX disabled");

                using var ctrl = new HostInfrastructureController(
                    cfgPath,
                    tempDir,
                    hardwareProbeOverride: _ => Task.FromResult(lowRamHost),
                    hypervisorProbeOverride: _ => Task.FromResult(noHv));

                ctrl.StatusChanged += snap => statusEvents.Add(snap);

                var initSnap = await ctrl.InitializeAsync();
                Assert.Equal(HostInitializationState.Degraded, initSnap.InitState);
                Assert.Equal(ConfigRecoveryStatus.LoadedPrimary, initSnap.ConfigStatus);
                Assert.True(File.Exists(cfgPath));
                Assert.NotEmpty(statusEvents);
                Assert.Contains("HV=None", initSnap.SummaryText);
                Assert.Equal(1, ctrl.Metrics.Count);

                // Hypervisor unavailable rejection
                var hvAdm = await ctrl.EvaluateAdmissionAsync(tempDir, requireHypervisor: true);
                Assert.False(hvAdm.Allowed);
                Assert.Contains("Hypervisor unavailable", hvAdm.Reason);

                // Insufficient RAM rejection (even if requireHypervisor=false)
                var ramAdm = await ctrl.EvaluateAdmissionAsync(tempDir, requireHypervisor: false);
                Assert.False(ramAdm.Allowed);
                Assert.Contains("insufficient available RAM", ramAdm.Reason, StringComparison.OrdinalIgnoreCase);

                // StartInstanceAsync must reject without leaking port leases
                var (handle, startAdm) = await ctrl.StartInstanceAsync(
                    "avd_01",
                    tempDir,
                    new ProcessStartInfo("cmd.exe", "/c echo should_not_run"),
                    (_, _) => Task.FromResult(true),
                    requireHypervisor: false);
                Assert.Null(handle);
                Assert.False(startAdm.Allowed);
                Assert.Empty(ctrl.PortAllocator.GetActiveLeases());

                // Storage admission rejection
                var goodRamHost = MakeHost(logicalCores: 12, physicalCores: 6, totalGb: 16, availMb: 10240);
                var whpxHv = new HypervisorCapabilityReport(HypervisorBackend.Whpx, true, false, true, "WHPX active");
                using var ctrl2 = new HostInfrastructureController(
                    Path.Combine(tempDir, "host2.json"),
                    tempDir,
                    hardwareProbeOverride: _ => Task.FromResult(goodRamHost),
                    hypervisorProbeOverride: _ => Task.FromResult(whpxHv));
                await ctrl2.InitializeAsync();
                var lowDisk = await ctrl2.EvaluateAdmissionAsync(
                    tempDir,
                    additionalStorageBytes: 100L * 1024 * 1024,
                    requireHypervisor: true,
                    overrideFreeDiskBytesForTesting: 512L * 1024 * 1024,
                    overrideTotalDiskBytesForTesting: 100L * 1024 * 1024 * 1024);
                Assert.False(lowDisk.Allowed);
                Assert.Equal(StorageAdmissionDecision.RejectedInsufficientSpace, lowDisk.StorageReport!.Decision);
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task HostController_SupervisedInstanceLifecycleDuplicatePreventionStopAndCancellation()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l1_006_life_{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(tempDir);
                var goodHost = MakeHost(logicalCores: 12, physicalCores: 6, totalGb: 16, availMb: 10240);
                var whpxHv = new HypervisorCapabilityReport(HypervisorBackend.Whpx, true, false, true, "WHPX active");

                using var ctrl = new HostInfrastructureController(
                    Path.Combine(tempDir, "host-life.json"),
                    tempDir,
                    hardwareProbeOverride: _ => Task.FromResult(goodHost),
                    hypervisorProbeOverride: _ => Task.FromResult(whpxHv));

                // Cancellation propagates cleanly
                using var cts = new CancellationTokenSource();
                cts.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ctrl.InitializeAsync(cts.Token));

                var initSnap = await ctrl.InitializeAsync();
                Assert.Equal(HostInitializationState.Ready, initSnap.InitState);

                var psi = new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = "/c ping -n 30 127.0.0.1 >nul",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };

                var (handle, adm) = await ctrl.StartInstanceAsync(
                    "avd_01", tempDir, psi,
                    async (p, ct) => { await Task.Delay(50, ct); return !p.HasExited; },
                    requireHypervisor: true);

                Assert.True(adm.Allowed);
                Assert.NotNull(handle);
                Assert.Equal(InstanceState.Running, ctrl.LifecycleFsm.State);
                Assert.Single(ctrl.PortAllocator.GetActiveLeases());

                // Duplicate start command prevented
                var (dupHandle, dupAdm) = await ctrl.StartInstanceAsync(
                    "avd_01", tempDir, psi, (_, _) => Task.FromResult(true), requireHypervisor: true);
                Assert.Null(dupHandle);
                Assert.False(dupAdm.Allowed);
                Assert.Contains("already running", dupAdm.Reason, StringComparison.OrdinalIgnoreCase);

                // Graceful stop terminates owned process & releases port lease
                bool stopped = await ctrl.StopInstanceAsync("avd_01");
                Assert.True(stopped);
                Assert.Equal(InstanceState.Stopped, ctrl.LifecycleFsm.State);
                Assert.Empty(ctrl.PortAllocator.GetActiveLeases());

                // Idempotent Dispose
                ctrl.Dispose();
                ctrl.Dispose();
                Assert.Equal(HostInitializationState.Disposed, ctrl.InitializationState);
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public void ObservabilityPolicy_ValidatesBoundsAndResolvesAdaptiveSamplingIntervals()
        {
            var policy = new ObservabilityPolicyConfig();
            policy.Validate();

            Assert.Equal(TimeSpan.FromSeconds(5), policy.ResolveInterval(SamplingMode.Idle));
            Assert.Equal(TimeSpan.FromSeconds(2), policy.ResolveInterval(SamplingMode.Active));
            Assert.Equal(TimeSpan.FromSeconds(1), policy.ResolveInterval(SamplingMode.Pressure));
            Assert.Equal(TimeSpan.FromMilliseconds(500), policy.ResolveInterval(SamplingMode.Transition));

            Assert.Throws<ArgumentOutOfRangeException>(() =>
                new ObservabilityPolicyConfig { MinSamplingInterval = TimeSpan.FromMilliseconds(10) }.Validate());
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                new ObservabilityPolicyConfig { IdleSamplingInterval = TimeSpan.FromMinutes(2) }.Validate());
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                new ObservabilityPolicyConfig { RingBufferCapacity = 2 }.Validate());
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                new ObservabilityPolicyConfig { RingBufferCapacity = 16, MinSamplesForPercentiles = 32 }.Validate());
        }

        [Fact]
        public void HostMetricsRingBuffer_MissingMetricsAreUnavailableAndPercentilesGateBySampleCount()
        {
            var buf = new HostMetricsRingBuffer(capacity: 5, minSamplesForPercentiles: 5);

            // 1. Samples with null CPU and FrameTime must remain Unavailable (never fake 0.0)
            for (int i = 0; i < 3; i++)
            {
                buf.Record(new HostMetricSample(DateTimeOffset.UtcNow, CpuPercent: null, RamUsedMb: 4000, RamAvailableMb: 2000, FrameTimeMs: null, CrashCount: 1));
            }
            var s1 = buf.Summarize();
            Assert.Equal(3, s1.SampleCount);
            Assert.Equal(MetricAvailability.Unavailable, s1.CpuAvailability);
            Assert.Equal(MetricAvailability.Unavailable, s1.FrameTimeAvailability);
            Assert.Null(s1.AvgCpuPercent);
            Assert.Null(s1.P50FrameTimeMs);
            Assert.Null(s1.P95FrameTimeMs);
            Assert.Null(s1.P99FrameTimeMs);
            Assert.Equal(3, s1.TotalCrashes);
            Assert.Equal(3, s1.CumulativeCrashCount);

            // 2. Fewer valid frame samples than MinSamplesForPercentiles -> min/max present, percentiles null
            buf.Reset();
            buf.Record(new HostMetricSample(DateTimeOffset.UtcNow, 20.0, 3000, 5000, 10.0, CrashCount: 1));
            buf.Record(new HostMetricSample(DateTimeOffset.UtcNow, 30.0, 3100, 4900, 14.0, CrashCount: 0));
            buf.Record(new HostMetricSample(DateTimeOffset.UtcNow, 40.0, 3200, 4800, 18.0, CrashCount: 0));
            var s2 = buf.Summarize();
            Assert.Equal(MetricAvailability.Available, s2.CpuAvailability);
            Assert.Equal(MetricAvailability.Available, s2.FrameTimeAvailability);
            Assert.Equal(3, s2.ValidFrameSampleCount);
            Assert.Equal(10.0, s2.MinFrameTimeMs);
            Assert.Equal(18.0, s2.MaxFrameTimeMs);
            Assert.Null(s2.P50FrameTimeMs);
            Assert.Null(s2.P95FrameTimeMs);
            Assert.Null(s2.P99FrameTimeMs);

            // 3. Reach >= 5 valid samples + evict oldest -> percentiles computed & cumulative counter > window delta
            buf.Record(new HostMetricSample(DateTimeOffset.UtcNow, 50.0, 3300, 4700, 22.0, CrashCount: 0));
            buf.Record(new HostMetricSample(DateTimeOffset.UtcNow, 60.0, 3400, 4600, 30.0, CrashCount: 0));
            buf.Record(new HostMetricSample(DateTimeOffset.UtcNow, 70.0, 3500, 4500, 40.0, CrashCount: 2)); // evicts first crash=1
            var s3 = buf.Summarize();
            Assert.Equal(5, s3.SampleCount);
            Assert.Equal(5, s3.ValidFrameSampleCount);
            Assert.Equal(22.0, s3.P50FrameTimeMs);
            Assert.Equal(40.0, s3.P95FrameTimeMs);
            Assert.Equal(40.0, s3.P99FrameTimeMs);
            Assert.Equal(2, s3.TotalCrashes); // window delta
            Assert.Equal(3, s3.CumulativeCrashCount); // cumulative counter preserved across eviction
        }

        [Fact]
        public void HostDiagnosticLogBuffer_FiltersSeveritySuppressesDuplicatesAndBoundsMemory()
        {
            var policy = new ObservabilityPolicyConfig
            {
                MaxDiagnosticLogEntries = 8,
                DuplicateLogSuppressionWindow = TimeSpan.FromSeconds(10),
                MinimumLogSeverity = DiagnosticSeverity.Info,
            };
            var log = new HostDiagnosticLogBuffer(policy);
            var t0 = DateTimeOffset.UtcNow;

            // Debug filtered out
            Assert.False(log.TryRecord(DiagnosticSeverity.Debug, "Comp", "Op", "debug msg", timestampUtc: t0));
            Assert.Equal(0, log.Count);

            // Duplicate error within suppression window suppressed
            Assert.True(log.TryRecord(DiagnosticSeverity.Error, "Host", "Probe", "RAM low", errorCode: "E01", timestampUtc: t0));
            Assert.False(log.TryRecord(DiagnosticSeverity.Error, "Host", "Probe", "RAM low", errorCode: "E01", timestampUtc: t0.AddSeconds(2)));
            Assert.False(log.TryRecord(DiagnosticSeverity.Error, "Host", "Probe", "RAM low", errorCode: "E01", timestampUtc: t0.AddSeconds(5)));
            Assert.Equal(1, log.Count);
            Assert.Equal(2, log.TotalSuppressed);

            // After window expires, event is recorded with prior SuppressedDuplicateCount == 2
            Assert.True(log.TryRecord(DiagnosticSeverity.Error, "Host", "Probe", "RAM low", errorCode: "E01", timestampUtc: t0.AddSeconds(12)));
            var snap = log.Snapshot();
            Assert.Equal(2, snap.Count);
            Assert.Equal(2, snap[1].SuppressedDuplicateCount);

            // Bounded capacity enforced
            for (int i = 0; i < 20; i++)
                log.TryRecord(DiagnosticSeverity.Info, "Host", "Tick", $"unique-{i}", timestampUtc: t0.AddSeconds(20 + i));
            Assert.Equal(8, log.Count);

            string json = log.ExportSafeJson(DiagnosticSeverity.Info);
            Assert.Contains("unique-19", json);
        }

        [Fact]
        public async Task HostController_AdaptiveMonitoringHealthStatesDuplicatePreventionAndUiCoalescing()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l1_007_obs_{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(tempDir);
                var healthyHost = MakeHost(logicalCores: 12, physicalCores: 6, totalGb: 16, availMb: 10240);
                var criticalRamHost = MakeHost(logicalCores: 12, physicalCores: 6, totalGb: 8, availMb: 400);
                HostHardwareSnapshot currentHost = healthyHost;
                var whpxHv = new HypervisorCapabilityReport(HypervisorBackend.Whpx, true, false, true, "WHPX active");

                string cfgPath = Path.Combine(tempDir, "host-obs.json");
                var store = new AtomicConfigStore<HostInfrastructureConfig>(cfgPath, expectedSchemaVersion: 1);
                store.Save(new HostInfrastructureConfig
                {
                    ObservabilityPolicy = new ObservabilityPolicyConfig
                    {
                        IdleSamplingInterval = TimeSpan.FromMilliseconds(250),
                        ActiveSamplingInterval = TimeSpan.FromMilliseconds(150),
                        PressureSamplingInterval = TimeSpan.FromMilliseconds(100),
                        TransitionSamplingInterval = TimeSpan.FromMilliseconds(80),
                        MinSamplingInterval = TimeSpan.FromMilliseconds(50),
                        MaxSamplingInterval = TimeSpan.FromSeconds(5),
                        MinUiNotificationInterval = TimeSpan.FromMilliseconds(500),
                    },
                });

                using var ctrl = new HostInfrastructureController(
                    cfgPath,
                    tempDir,
                    hardwareProbeOverride: _ => Task.FromResult(currentHost),
                    hypervisorProbeOverride: _ => Task.FromResult(whpxHv));

                int eventCount = 0;
                ctrl.StatusChanged += _ => Interlocked.Increment(ref eventCount);

                Assert.Equal(HostHealthState.Initializing, ctrl.HealthState);
                var initSnap = await ctrl.InitializeAsync();
                Assert.Equal(HostHealthState.Healthy, initSnap.HealthState);
                Assert.Equal(SamplingMode.Idle, ctrl.CurrentSamplingMode);

                // Duplicate monitoring worker prevention
                Assert.True(ctrl.StartMonitoring());
                Assert.False(ctrl.StartMonitoring());
                Assert.True(ctrl.IsMonitoringActive);

                // Repeated identical dynamic ticks must coalesce UI notifications
                for (int i = 0; i < 5; i++)
                    await ctrl.CollectDynamicTelemetrySampleAsync();
                Assert.True(ctrl.UiNotificationsCoalesced >= 4, $"Expected coalesced UI notifications, got {ctrl.UiNotificationsCoalesced}");

                // Transition to critical memory pressure -> HealthState=Critical, SamplingMode=Pressure, immediate UI delivery
                int beforeCritical = Volatile.Read(ref eventCount);
                currentHost = criticalRamHost;
                await ctrl.CollectDynamicTelemetrySampleAsync();
                Assert.Equal(HostHealthState.Critical, ctrl.HealthState);
                Assert.Equal(SamplingMode.Pressure, ctrl.CurrentSamplingMode);
                Assert.True(Volatile.Read(ref eventCount) > beforeCritical);

                // Graceful monitoring shutdown completes rapidly via cancellation
                var sw = Stopwatch.StartNew();
                await ctrl.StopMonitoringAsync();
                sw.Stop();
                Assert.False(ctrl.IsMonitoringActive);
                Assert.True(sw.ElapsedMilliseconds < 1000, $"Monitoring shutdown took {sw.ElapsedMilliseconds}ms");
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task HostInfrastructure_L1007_RealBenchmarkSuite()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l1_007_bench_{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(tempDir);
                string cfgPath = Path.Combine(tempDir, "bench-host.json");

                // 1. Cold initialization latency (real Win32/Registry hardware + hypervisor probe)
                var swCold = Stopwatch.StartNew();
                using var ctrl = new HostInfrastructureController(cfgPath, tempDir);
                var snap = await ctrl.InitializeAsync();
                swCold.Stop();

                // 2. Warm initialization latency (second controller loading persisted config + warm OS caches)
                var swWarm = Stopwatch.StartNew();
                using var ctrlWarm = new HostInfrastructureController(cfgPath, tempDir);
                await ctrlWarm.InitializeAsync();
                swWarm.Stop();

                // 3. Cache hit latency (warm-up 10, measure 1000)
                using var discovery = new HostHardwareDiscovery(TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(10));
                await discovery.DiscoverAsync(forceRefresh: true);
                for (int i = 0; i < 10; i++) await discovery.DiscoverAsync(forceRefresh: false);
                var swCache = Stopwatch.StartNew();
                for (int i = 0; i < 1000; i++) await discovery.DiscoverAsync(forceRefresh: false);
                swCache.Stop();
                double cacheHitUs = (swCache.Elapsed.TotalMilliseconds * 1000.0) / 1000.0;

                // 4. Admission evaluation latency (warm-up 5, measure 200)
                for (int i = 0; i < 5; i++) await ctrl.EvaluateAdmissionAsync(tempDir, requireHypervisor: false);
                var swAdm = Stopwatch.StartNew();
                for (int i = 0; i < 200; i++) await ctrl.EvaluateAdmissionAsync(tempDir, requireHypervisor: false);
                swAdm.Stop();
                double admMs = swAdm.Elapsed.TotalMilliseconds / 200.0;

                // 5. Managed allocation per dynamic telemetry collection cycle (warm-up 10, measure 100, NO GC.Collect)
                for (int i = 0; i < 10; i++) await ctrl.CollectDynamicTelemetrySampleAsync();
                long allocBefore = GC.GetAllocatedBytesForCurrentThread();
                var swTick = Stopwatch.StartNew();
                for (int i = 0; i < 100; i++) await ctrl.CollectDynamicTelemetrySampleAsync();
                swTick.Stop();
                long allocAfter = GC.GetAllocatedBytesForCurrentThread();
                long allocPerCycleBytes = Math.Max(0, (allocAfter - allocBefore) / 100);

                // 6. Monitoring shutdown latency
                ctrl.StartMonitoring();
                await Task.Delay(50);
                var swStop = Stopwatch.StartNew();
                await ctrl.StopMonitoringAsync();
                swStop.Stop();

                // 7. Concurrent evaluation throughput (16 parallel tasks x 50 evaluations = 800 evaluations)
                var swConc = Stopwatch.StartNew();
                var tasks = Enumerable.Range(0, 16).Select(_ => Task.Run(async () =>
                {
                    for (int j = 0; j < 50; j++)
                        await ctrl.EvaluateAdmissionAsync(tempDir, requireHypervisor: false);
                })).ToArray();
                await Task.WhenAll(tasks);
                swConc.Stop();
                double opsPerSec = 800.0 / Math.Max(0.001, swConc.Elapsed.TotalSeconds);

                long workingSetMb = Process.GetCurrentProcess().WorkingSet64 / (1024L * 1024L);

                _output.WriteLine($"[BENCH-L1-007] Host={snap.Hardware?.CpuInfo.Architecture} {snap.Hardware?.CpuInfo.PhysicalCores}P/{snap.Hardware?.CpuInfo.LogicalCores}L RAM={snap.Hardware?.MemoryInfo.AvailablePhysicalBytes / (1024 * 1024)}/{snap.Hardware?.MemoryInfo.TotalPhysicalBytes / (1024 * 1024)}MB HV={snap.Hypervisor?.PreferredBackend}");
                _output.WriteLine($"[BENCH-L1-007] ColdInitMs={swCold.Elapsed.TotalMilliseconds:F2} | WarmInitMs={swWarm.Elapsed.TotalMilliseconds:F2} | CacheHitUs={cacheHitUs:F2}");
                _output.WriteLine($"[BENCH-L1-007] AdmissionEvalMs={admMs:F3} | CollectionTickMs={swTick.Elapsed.TotalMilliseconds / 100.0:F3} | AllocPerCycleBytes={allocPerCycleBytes}");
                _output.WriteLine($"[BENCH-L1-007] MonitorShutdownMs={swStop.Elapsed.TotalMilliseconds:F2} | ConcurrentEvalOpsPerSec={opsPerSec:F0} | WorkingSetMb={workingSetMb}");
                _output.WriteLine($"[BENCH-L1-007] UiDelivered={ctrl.UiNotificationsDelivered} | UiCoalesced={ctrl.UiNotificationsCoalesced}");

                Assert.True(swStop.ElapsedMilliseconds < 1000);
                Assert.True(opsPerSec > 50);
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task HostController_L1008_FailureInjectionMatrix()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l1_008_fail_{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(tempDir);

                // 1. Corrupted config + corrupted backup -> InitState=Failed, Health=Unavailable, admission rejected, file preserved
                string badCfg = Path.Combine(tempDir, "bad-host.json");
                File.WriteAllText(badCfg, "{ CORRUPT_PRIMARY }");
                File.WriteAllText(badCfg + ".bak", "{ CORRUPT_BACKUP }");
                using (var badCtrl = new HostInfrastructureController(badCfg, tempDir))
                {
                    var snap = await badCtrl.InitializeAsync();
                    Assert.Equal(HostInitializationState.Failed, snap.InitState);
                    Assert.Equal(HostHealthState.Unavailable, snap.HealthState);
                    var adm = await badCtrl.EvaluateAdmissionAsync(tempDir, requireHypervisor: false);
                    Assert.False(adm.Allowed);
                    Assert.Equal("{ CORRUPT_PRIMARY }", File.ReadAllText(badCfg));
                }

                // 2. Hardware memory capability unavailable -> rejected & HealthState=Unavailable
                var noMemHost = MakeHost(memAvailable: false);
                var whpxHv = new HypervisorCapabilityReport(HypervisorBackend.Whpx, true, false, true, "WHPX active");
                using (var noMemCtrl = new HostInfrastructureController(
                    Path.Combine(tempDir, "nomem.json"),
                    tempDir,
                    hardwareProbeOverride: _ => Task.FromResult(noMemHost),
                    hypervisorProbeOverride: _ => Task.FromResult(whpxHv)))
                {
                    var snap = await noMemCtrl.InitializeAsync();
                    Assert.Equal(HostHealthState.Unavailable, snap.HealthState);
                    var adm = await noMemCtrl.EvaluateAdmissionAsync(tempDir, requireHypervisor: true);
                    Assert.False(adm.Allowed);
                }

                // 3. Process startup failure (readiness=false) -> zero leaked port leases, FSM=Failed
                var goodHost = MakeHost(logicalCores: 12, physicalCores: 6, totalGb: 16, availMb: 10240);
                using var ctrl = new HostInfrastructureController(
                    Path.Combine(tempDir, "good.json"),
                    tempDir,
                    hardwareProbeOverride: _ => Task.FromResult(goodHost),
                    hypervisorProbeOverride: _ => Task.FromResult(whpxHv));
                await ctrl.InitializeAsync();

                var psi = new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = "/c ping -n 20 127.0.0.1 >nul",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                var (failHandle, failAdm) = await ctrl.StartInstanceAsync(
                    "avd_fail", tempDir, psi, (_, _) => Task.FromResult(false), requireHypervisor: true);
                Assert.Null(failHandle);
                Assert.False(failAdm.Allowed);
                Assert.Empty(ctrl.PortAllocator.GetActiveLeases());
                Assert.Equal(InstanceState.Failed, ctrl.LifecycleFsm.State);
                ctrl.LifecycleFsm.TryTransition(InstanceState.Stopped, "reset after failure injection");

                // 4. Concurrent StartInstanceAsync race for same ID -> exactly 1 succeeds, 1 rejected, 1 lease
                var t1 = ctrl.StartInstanceAsync("avd_race", tempDir, psi, async (p, ct) => { await Task.Delay(30, ct); return !p.HasExited; }, requireHypervisor: true);
                var t2 = ctrl.StartInstanceAsync("avd_race", tempDir, psi, async (p, ct) => { await Task.Delay(30, ct); return !p.HasExited; }, requireHypervisor: true);
                var results = await Task.WhenAll(t1, t2);
                Assert.Equal(1, results.Count(r => r.Handle is not null && r.Admission.Allowed));
                Assert.Equal(1, results.Count(r => r.Handle is null && !r.Admission.Allowed));
                Assert.Single(ctrl.PortAllocator.GetActiveLeases());

                // 5. Cancellation during shutdown propagates cleanly, then real stop cleans up
                using (var cancelled = new CancellationTokenSource())
                {
                    cancelled.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ctrl.StopInstanceAsync("avd_race", cancelled.Token));
                }
                Assert.True(await ctrl.StopInstanceAsync("avd_race"));
                Assert.Empty(ctrl.PortAllocator.GetActiveLeases());
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task HostController_L1008_LongRunningIdleAndMultiCycleStability()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l1_008_soak_{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(tempDir);
                string cfgPath = Path.Combine(tempDir, "soak.json");
                var store = new AtomicConfigStore<HostInfrastructureConfig>(cfgPath, expectedSchemaVersion: 1);
                store.Save(new HostInfrastructureConfig
                {
                    ObservabilityPolicy = new ObservabilityPolicyConfig
                    {
                        IdleSamplingInterval = TimeSpan.FromMilliseconds(200),
                        ActiveSamplingInterval = TimeSpan.FromMilliseconds(150),
                        PressureSamplingInterval = TimeSpan.FromMilliseconds(150),
                        TransitionSamplingInterval = TimeSpan.FromMilliseconds(100),
                        MinSamplingInterval = TimeSpan.FromMilliseconds(50),
                        MaxSamplingInterval = TimeSpan.FromSeconds(5),
                        MinUiNotificationInterval = TimeSpan.FromMilliseconds(250),
                    },
                });

                using var ctrl = new HostInfrastructureController(cfgPath, tempDir);
                int uiEvents = 0;
                ctrl.StatusChanged += _ => Interlocked.Increment(ref uiEvents);
                await ctrl.InitializeAsync();

                var proc = Process.GetCurrentProcess();
                proc.Refresh();
                int handlesBefore = proc.HandleCount;
                int threadsBefore = proc.Threads.Count;
                long wsBeforeMb = proc.WorkingSet64 / (1024L * 1024L);
                long heapBeforeKb = GC.GetTotalMemory(forceFullCollection: false) / 1024L;
                TimeSpan cpuBefore = proc.TotalProcessorTime;
                var wallSw = Stopwatch.StartNew();

                // 1.5s idle soak with adaptive monitoring active
                Assert.True(ctrl.StartMonitoring());
                Assert.False(ctrl.StartMonitoring()); // duplicate prevention
                await Task.Delay(1500);

                // 5 consecutive stop/start cycles to verify zero leaks and fast cancellation shutdown
                double maxShutdownMs = 0;
                for (int cycle = 0; cycle < 5; cycle++)
                {
                    var swStop = Stopwatch.StartNew();
                    await ctrl.StopMonitoringAsync();
                    swStop.Stop();
                    if (swStop.Elapsed.TotalMilliseconds > maxShutdownMs)
                        maxShutdownMs = swStop.Elapsed.TotalMilliseconds;
                    Assert.False(ctrl.IsMonitoringActive);

                    if (cycle < 4)
                    {
                        Assert.True(ctrl.StartMonitoring());
                        await Task.Delay(50);
                    }
                }

                wallSw.Stop();
                proc.Refresh();
                TimeSpan cpuAfter = proc.TotalProcessorTime;
                int handlesAfter = proc.HandleCount;
                int threadsAfter = proc.Threads.Count;
                long wsAfterMb = proc.WorkingSet64 / (1024L * 1024L);
                long heapAfterKb = GC.GetTotalMemory(forceFullCollection: false) / 1024L;

                double idleCpuPct = ((cpuAfter - cpuBefore).TotalMilliseconds /
                    Math.Max(1.0, wallSw.Elapsed.TotalMilliseconds * Environment.ProcessorCount)) * 100.0;

                _output.WriteLine($"[SOAK-L1-008] WallMs={wallSw.Elapsed.TotalMilliseconds:F0} | IdleCpuPct={idleCpuPct:F3}% | MaxShutdownMs={maxShutdownMs:F2}");
                _output.WriteLine($"[SOAK-L1-008] Handles={handlesBefore}->{handlesAfter} | Threads={threadsBefore}->{threadsAfter} | WS={wsBeforeMb}->{wsAfterMb}MB | ManagedHeap={heapBeforeKb}->{heapAfterKb}KB");
                _output.WriteLine($"[SOAK-L1-008] Samples={ctrl.Metrics.Count} | UiDelivered={ctrl.UiNotificationsDelivered} | UiCoalesced={ctrl.UiNotificationsCoalesced} | SubEvents={uiEvents}");

                Assert.True(ctrl.Metrics.Count >= 5, $"Expected >= 5 telemetry samples during soak, got {ctrl.Metrics.Count}");
                Assert.True(maxShutdownMs < 500, $"Monitoring shutdown too slow: {maxShutdownMs:F2}ms");
                Assert.True(handlesAfter - handlesBefore < 50, $"Potential handle growth: {handlesBefore} -> {handlesAfter}");
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task HostInfrastructure_L1008_MultiSampleInitLatencyBenchmark()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l1_008_initbench_{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(tempDir);
                const int samples = 10;
                var coldMs = new double[samples];
                var warmMs = new double[samples];

                // 10 Cold Init samples (fresh controller + fresh config file each time)
                HostInfrastructureStatusSnapshot? lastSnap = null;
                for (int i = 0; i < samples; i++)
                {
                    string cfg = Path.Combine(tempDir, $"cold_{i}.json");
                    var sw = Stopwatch.StartNew();
                    using var c = new HostInfrastructureController(cfg, tempDir);
                    lastSnap = await c.InitializeAsync();
                    sw.Stop();
                    coldMs[i] = sw.Elapsed.TotalMilliseconds;
                }

                // 10 Warm Init samples (loading existing persisted config)
                string warmCfg = Path.Combine(tempDir, "cold_0.json");
                for (int i = 0; i < samples; i++)
                {
                    var sw = Stopwatch.StartNew();
                    using var c = new HostInfrastructureController(warmCfg, tempDir);
                    await c.InitializeAsync();
                    sw.Stop();
                    warmMs[i] = sw.Elapsed.TotalMilliseconds;
                }

                Array.Sort(coldMs);
                Array.Sort(warmMs);
                double coldMedian = (coldMs[4] + coldMs[5]) / 2.0;
                double coldP95 = coldMs[9];
                double warmMedian = (warmMs[4] + warmMs[5]) / 2.0;
                double warmP95 = warmMs[9];

                _output.WriteLine($"[INIT-L1-008] N={samples} | ColdMedianMs={coldMedian:F2} ColdP95Ms={coldP95:F2} (Min={coldMs[0]:F2}, Max={coldMs[9]:F2})");
                _output.WriteLine($"[INIT-L1-008] N={samples} | WarmMedianMs={warmMedian:F2} WarmP95Ms={warmP95:F2} (Min={warmMs[0]:F2}, Max={warmMs[9]:F2})");
                _output.WriteLine($"[INIT-L1-008] RealHost: HV={lastSnap?.Hypervisor?.PreferredBackend} (WHPX={lastSnap?.Hypervisor?.WhpxEnabled}, AEHD={lastSnap?.Hypervisor?.AehdDetected}, VirtFW={lastSnap?.Hypervisor?.HardwareVirtualizationFirmwareEnabled})");
                _output.WriteLine($"[INIT-L1-008] RealHost: CPU={lastSnap?.Hardware?.CpuInfo.PhysicalCores}P/{lastSnap?.Hardware?.CpuInfo.LogicalCores}L | RAM={lastSnap?.Hardware?.MemoryInfo.AvailablePhysicalBytes / (1024 * 1024)}/{lastSnap?.Hardware?.MemoryInfo.TotalPhysicalBytes / (1024 * 1024)}MB | DiskFree={lastSnap?.Hardware?.SystemDrive.FreeBytes / (1024L * 1024 * 1024)}GB | GPUs={lastSnap?.Hardware?.GpuAdapters.Count}");

                Assert.NotNull(lastSnap);
                Assert.True(coldMedian < 1000, $"Expected native Cold Init median < 1000ms, got {coldMedian:F2}ms");
                Assert.True(warmMedian < 1000, $"Expected native Warm Init median < 1000ms, got {warmMedian:F2}ms");
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}

