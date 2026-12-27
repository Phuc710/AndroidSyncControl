using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.AndroidOs.Configuration;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Host.Configuration;
using AndroidSyncControl.Infrastructure.Host.Discovery;
using AndroidSyncControl.Infrastructure.Host.Resources;
using AndroidSyncControl.Infrastructure.Host.Virtualization;
using AndroidSyncControl.Infrastructure.Virtualization;
using Xunit;

namespace AndroidSyncControl.Tests.AndroidOs
{
    /// <summary>
    /// Full 24-scenario deterministic verification matrix for L4-004 System Configuration Consistency Engineering.
    /// </summary>
    public sealed class SystemConfigurationConsistencyTests
    {
        private static AtomicConfigStore<HostInfrastructureConfig> CreateStore(string tempDir)
            => new(Path.Combine(tempDir, "host-infrastructure.json"), expectedSchemaVersion: 1);

        [Fact]
        public async Task Case01_02_03_04_05_24_Valid_Missing_InvalidType_InvalidRange_UnsupportedSchema_UnknownRuntime()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l4_004_s1_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                var store = CreateStore(temp);
                var baseCfg = new HostInfrastructureConfig();
                store.Save(baseCfg);
                using var svc = new SystemConfigurationService(store, envReaderOverride: _ => null);

                // Case 01 & 24: Valid static config with no live HostSnapshot -> Static=Valid, Runtime=Unknown (never falsely Valid!)
                var validRep = await svc.ValidateConfigurationAsync(configOverride: baseCfg);
                Assert.Equal(ConfigurationValidationStatus.Valid, validRep.OverallStaticStatus);
                Assert.Equal(ConfigurationValidationStatus.Unknown, validRep.RuntimeVerificationStatus);
                Assert.Equal(12, validRep.NodeEvaluations.Count);

                // Case 02: Missing required setting -> Invalid
                var missingRep = await svc.ValidateConfigurationAsync(
                    configOverride: baseCfg,
                    explicitOverrides: new[] { new ConfigurationSettingInput("guest.ram_mb", null, ConfigurationSourceKind.ExplicitOverride, ConfigurationDomain.HostResourcePolicy) });
                Assert.Equal(ConfigurationValidationStatus.Invalid, missingRep.OverallStaticStatus);
                Assert.Contains(missingRep.Findings, f => f.RuleCode == "L4_CFG_REQUIRED_MISSING");

                // Case 03: Invalid value type -> Invalid
                var badTypeRep = await svc.ValidateConfigurationAsync(
                    configOverride: baseCfg,
                    explicitOverrides: new[] { new ConfigurationSettingInput("guest.ram_mb", "not_an_int", ConfigurationSourceKind.ExplicitOverride, ConfigurationDomain.HostResourcePolicy) });
                Assert.Equal(ConfigurationValidationStatus.Invalid, badTypeRep.OverallStaticStatus);
                Assert.Contains(badTypeRep.Findings, f => f.RuleCode == "L4_CFG_TYPE_INVALID");

                // Case 04: Invalid range -> Invalid
                var badRangeRep = await svc.ValidateConfigurationAsync(
                    configOverride: baseCfg,
                    explicitOverrides: new[] { new ConfigurationSettingInput("guest.vcpu", 999, ConfigurationSourceKind.ExplicitOverride, ConfigurationDomain.HostResourcePolicy) });
                Assert.Equal(ConfigurationValidationStatus.Invalid, badRangeRep.OverallStaticStatus);
                Assert.Contains(badRangeRep.Findings, f => f.RuleCode == "L4_CFG_RANGE_INVALID");

                // Case 05: Unsupported schema version -> Unsupported
                var badSchemaRep = await svc.ValidateConfigurationAsync(
                    configOverride: baseCfg,
                    explicitOverrides: new[] { new ConfigurationSettingInput("schema.version", 99, ConfigurationSourceKind.ExplicitOverride, ConfigurationDomain.HostResourcePolicy) });
                Assert.Equal(ConfigurationValidationStatus.Unsupported, badSchemaRep.OverallStaticStatus);
                Assert.Contains(badSchemaRep.Findings, f => f.RuleCode == "L4_CFG_SCHEMA_UNSUPPORTED");
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }

        [Fact]
        public void Case06_07_ConflictingConfigurationSources_AndDeterministicPrecedence()
        {
            var inputs = new List<ConfigurationSettingInput>
            {
                new("sdk.path", "C:\\DefaultSdk", ConfigurationSourceKind.Default, ConfigurationDomain.AndroidSdk, "Default"),
                new("sdk.path", "C:\\EnvSdk", ConfigurationSourceKind.EnvironmentVariable, ConfigurationDomain.AndroidSdk, "Env:ANDROID_HOME"),
                new("sdk.path", "C:\\PersistedSdk", ConfigurationSourceKind.PersistedStore, ConfigurationDomain.AndroidSdk, "HostConfig"),
                new("guest.ram_mb", 2048, ConfigurationSourceKind.PersistedStore, ConfigurationDomain.HostResourcePolicy, "HostConfig"),
                new("guest.ram_mb", 4096, ConfigurationSourceKind.ExplicitOverride, ConfigurationDomain.HostResourcePolicy, "CliOverride"),
            };

            var snap = EffectiveConfigurationResolver.Resolve(generation: 3, inputs);

            // Case 07: Deterministic precedence (ExplicitOverride > PersistedStore > EnvironmentVariable > Default)
            Assert.Equal("C:\\PersistedSdk", snap.ResolvedSettings["sdk.path"].TypedValue);
            Assert.Equal(ConfigurationSourceKind.PersistedStore, snap.ResolvedSettings["sdk.path"].WinningSource);
            Assert.Equal(4096, snap.ResolvedSettings["guest.ram_mb"].TypedValue);
            Assert.Equal(ConfigurationSourceKind.ExplicitOverride, snap.ResolvedSettings["guest.ram_mb"].WinningSource);

            // Case 06: Conflicting non-default sources explicitly preserved & flagged (never silently dropped)
            Assert.True(snap.ResolvedSettings["sdk.path"].HasConflict);
            Assert.True(snap.ResolvedSettings["guest.ram_mb"].HasConflict);
            Assert.Equal(2, snap.ResolutionConflicts.Count);
            Assert.All(snap.ResolutionConflicts, f => Assert.Equal(ConfigurationValidationStatus.Conflicting, f.Status));
        }

        [Fact]
        public async Task Case08_09_10_11_12_StaleCache_MidEvalGenChange_SingleAndMultiNodeInvalidation_Cycle()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l4_004_dag_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                var store = CreateStore(temp);
                var cfg = new HostInfrastructureConfig();
                store.Save(cfg);
                using var svc = new SystemConfigurationService(store, envReaderOverride: _ => null);

                // Cold full pass: all 12 nodes computed
                var r1 = await svc.ValidateConfigurationAsync();
                Assert.Equal(12, r1.RecomputedNodes.Count);
                Assert.Empty(r1.ReusedNodes);
                Assert.Equal(1, svc.EvaluationsExecuted);

                // Warm cache hit: zero re-parsing / zero recomputed nodes
                var rWarm = await svc.ValidateConfigurationAsync();
                Assert.Empty(rWarm.RecomputedNodes);
                Assert.Equal(12, rWarm.ReusedNodes.Count);
                Assert.Equal(1, svc.EvaluationsExecuted);
                Assert.Equal(1, svc.CacheHits);

                // Case 08: Stale cache prevented when generation mutates
                long genAfterMut = svc.NotifyConfigurationMutated();
                var rAfterMut = await svc.ValidateConfigurationAsync();
                Assert.Equal(genAfterMut, rAfterMut.ConfigurationGeneration);
                Assert.Equal(2, svc.EvaluationsExecuted);

                // Case 09: Generation changed MID-VALIDATION -> detected and NOT published into cache!
                int evalsBeforeHook = svc.EvaluationsExecuted;
                svc.NotifyConfigurationMutated();
                var midGenRep = await svc.ValidateConfigurationAsync(onMidEvaluationHookForTesting: () => svc.NotifyConfigurationMutated());
                Assert.True(midGenRep.GenerationChangedDuringEvaluation);
                // Because stale mid-eval result was NOT cached, next call MUST re-evaluate cleanly at latest generation!
                var postMidRep = await svc.ValidateConfigurationAsync();
                Assert.False(postMidRep.GenerationChangedDuringEvaluation);
                Assert.Equal(evalsBeforeHook + 2, svc.EvaluationsExecuted);

                // Case 10: Single-node invalidation (change LifecycleTimeouts ONLY -> 1 recomputed, 11 reused!)
                var modifiedTimeoutCfg = cfg with
                {
                    ProcessPolicy = cfg.ProcessPolicy with { StartupTimeout = TimeSpan.FromSeconds(45) }
                };
                var singleNodeRep = await svc.ValidateConfigurationAsync(configOverride: modifiedTimeoutCfg);
                Assert.Single(singleNodeRep.RecomputedNodes);
                Assert.Equal(ConfigurationNodeId.LifecycleTimeouts, singleNodeRep.RecomputedNodes[0]);
                Assert.Equal(11, singleNodeRep.ReusedNodes.Count);

                // Case 11: Multi-node reverse-DAG propagation (change RamBudget -> invalidates RamBudget + downstream GraphicsBackend = 2 recomputed, 10 reused!)
                var modifiedRamCfg = modifiedTimeoutCfg with
                {
                    ResourcePolicy = modifiedTimeoutCfg.ResourcePolicy with { MinGuestRamMb = 3072 }
                };
                var multiNodeRep = await svc.ValidateConfigurationAsync(configOverride: modifiedRamCfg);
                Assert.Equal(2, multiNodeRep.RecomputedNodes.Count);
                Assert.Contains(ConfigurationNodeId.RamBudget, multiNodeRep.RecomputedNodes);
                Assert.Contains(ConfigurationNodeId.GraphicsBackend, multiNodeRep.RecomputedNodes);
                Assert.Equal(10, multiNodeRep.ReusedNodes.Count);

                // Case 12: Dependency cycle detection in custom graph
                var cyclicGraph = new Dictionary<ConfigurationNodeId, IReadOnlyList<ConfigurationNodeId>>
                {
                    [ConfigurationNodeId.SchemaVersion] = new[] { ConfigurationNodeId.RamBudget },
                    [ConfigurationNodeId.RamBudget] = new[] { ConfigurationNodeId.SchemaVersion },
                };
                var cyclicIdx = new ConfigurationDependencyIndex(cyclicGraph);
                Assert.False(cyclicIdx.IsAcyclic);
                Assert.Equal(2, cyclicIdx.CycleNodes.Count);

                using var cyclicSvc = new SystemConfigurationService(store, dependencyIndex: cyclicIdx, envReaderOverride: _ => null);
                var cycRep = await cyclicSvc.ValidateConfigurationAsync();
                Assert.Equal(ConfigurationValidationStatus.Invalid, cycRep.OverallStaticStatus);
                Assert.Contains(cycRep.Findings, f => f.RuleCode == "L4_CFG_DEPENDENCY_CYCLE");
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }

        [Fact]
        public async Task Case13_14_15_16_17_18_Concurrency_Cancellation_Corruption_AndVerifiedRollback()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l4_004_tx_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                var store = CreateStore(temp);
                var v1 = new HostInfrastructureConfig();
                using var svc = new SystemConfigurationService(store, envReaderOverride: _ => null);

                // Validate-before-commit rejects invalid config before touching disk
                var invalidCfg = v1 with { SchemaVersion = 99 };
                var rej = await svc.TryCommitConfigurationAsync(invalidCfg);
                Assert.False(rej.Committed);
                Assert.Equal(ConfigurationValidationStatus.Unsupported, rej.ValidationStatus);
                Assert.False(File.Exists(store.ConfigPath));

                // Commit v1 then v2 (creating verified .bak of v1)
                var c1 = await svc.TryCommitConfigurationAsync(v1);
                Assert.True(c1.Committed);
                var v2 = v1 with { ResourcePolicy = v1.ResourcePolicy with { MinGuestRamMb = 3072 } };
                var c2 = await svc.TryCommitConfigurationAsync(v2);
                Assert.True(c2.Committed);
                Assert.True(c2.NewGeneration > c1.NewGeneration);

                // Case 13: 24 concurrent validation requests coalesce cleanly
                var valTasks = Enumerable.Range(0, 24).Select(_ => svc.ValidateConfigurationAsync()).ToArray();
                var valResults = await Task.WhenAll(valTasks);
                Assert.All(valResults, r => Assert.Equal(ConfigurationValidationStatus.Valid, r.OverallStaticStatus));

                // Case 14: Concurrent configuration commits serialize safely without corrupting envelope
                var updTasks = Enumerable.Range(0, 6).Select(i =>
                    svc.TryCommitConfigurationAsync(v1 with { ResourcePolicy = v1.ResourcePolicy with { MinGuestRamMb = 2048 + i * 512 } })).ToArray();
                var updResults = await Task.WhenAll(updTasks);
                Assert.All(updResults, r => Assert.True(r.Committed));
                Assert.True(store.VerifyIntegrity());

                // Case 15: Cancellation propagates immediately
                using (var cts = new CancellationTokenSource())
                {
                    cts.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => svc.ValidateConfigurationAsync(ct: cts.Token));
                }

                // Case 18: Verified rollback restores previous valid generation cleanly
                await svc.TryCommitConfigurationAsync(v1);
                await svc.TryCommitConfigurationAsync(v2);
                Assert.True(svc.TryRollbackToVerifiedBackup());
                var afterRollback = store.Load();
                Assert.NotNull(afterRollback);
                Assert.Equal(2048, afterRollback!.ResourcePolicy.MinGuestRamMb);

                // Case 16: Corrupted primary recovers automatically from verified .bak
                await svc.TryCommitConfigurationAsync(v1);
                await svc.TryCommitConfigurationAsync(v2);
                File.WriteAllText(store.ConfigPath, "{ CORRUPTED_PRIMARY_JSON !!!");
                var recPrimary = svc.LoadAndRecoverFromStore();
                Assert.Equal(ConfigRecoveryStatus.RecoveredFromBackup, recPrimary.Status);
                Assert.NotNull(recPrimary.Value);
                Assert.Equal(2048, recPrimary.Value!.ResourcePolicy.MinGuestRamMb);

                // Case 17: Both primary and backup corrupted -> FailedCorruptedNoValidBackup AND preserves original primary!
                const string preservedCorrupt = "{ CORRUPTED_BOTH_PRESERVE_ME }";
                File.WriteAllText(store.ConfigPath, preservedCorrupt);
                File.WriteAllText(store.BackupPath, "{ CORRUPTED_BACKUP }");
                var recBothBad = svc.LoadAndRecoverFromStore();
                Assert.Equal(ConfigRecoveryStatus.FailedCorruptedNoValidBackup, recBothBad.Status);
                Assert.Equal(preservedCorrupt, File.ReadAllText(store.ConfigPath));
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }

        [Fact]
        public async Task Case19_20_21_22_23_Backpressure_CriticalRejection_RepeatedDispose_ControllerAndDiagnosticsIntegration()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l4_004_int_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                string cfgPath = Path.Combine(temp, "host-cfg.json");
                string storeDir = Path.Combine(temp, "storage");
                Directory.CreateDirectory(storeDir);

                var critSnap = new HostHardwareSnapshot(
                    "Windows 11", "X64", 8, 8L * 1024 * 1024 * 1024, 350L * 1024 * 1024,
                    Array.Empty<HostGpuAdapter>(), new HostDiskInfo("C:\\", 256L * 1024 * 1024 * 1024, 64L * 1024 * 1024 * 1024),
                    DateTimeOffset.UtcNow, new HostMemoryInfo(true, 8L * 1024 * 1024 * 1024, 350L * 1024 * 1024, 96));

                // Cases 19, 20, 22, 23: Controller + Diagnostics integration under Critical memory pressure
                using (var ctrl = new HostInfrastructureController(
                    cfgPath, storeDir,
                    hardwareProbeOverride: _ => Task.FromResult(critSnap),
                    hypervisorProbeOverride: _ => Task.FromResult(new HypervisorCapabilityReport(HypervisorBackend.None, false, false, false, "None"))))
                {
                    await ctrl.InitializeAsync();

                    // Case 20: Under Critical RAM rejection -> RuntimeVerificationStatus == RuntimeBlocked
                    // Static status is Valid unless host ambient ANDROID_HOME points to a missing directory (which L4_CFG_SDK_MISSING_DIR honestly flags).
                    var fg = await ctrl.SystemConfiguration.ValidateConfigurationAsync();
                    string? ambientSdk = Environment.GetEnvironmentVariable("ANDROID_HOME") ?? Environment.GetEnvironmentVariable("ANDROID_SDK_ROOT");
                    bool ambientSdkMissing = !string.IsNullOrWhiteSpace(ambientSdk) && !Directory.Exists(ambientSdk);
                    if (ambientSdkMissing)
                    {
                        Assert.Equal(ConfigurationValidationStatus.Invalid, fg.OverallStaticStatus);
                        Assert.Contains(fg.Findings, f => f.RuleCode == "L4_CFG_SDK_MISSING_DIR");
                    }
                    else
                    {
                        Assert.Equal(ConfigurationValidationStatus.Valid, fg.OverallStaticStatus);
                    }
                    Assert.Equal(ConfigurationValidationStatus.RuntimeBlocked, fg.RuntimeVerificationStatus);
                    Assert.Equal(MemoryPressureLevel.Critical, fg.HostPressureLevel);

                    // Case 19: Background validation deferred when valid cached snapshot exists under High/Critical pressure
                    var bg = await ctrl.SystemConfiguration.ValidateConfigurationAsync(isBackgroundOperation: true);
                    Assert.True(bg.BackgroundWorkDeferred);
                    Assert.Equal(MemoryPressureLevel.Critical, bg.HostPressureLevel);

                    // Case 23: RuntimeDiagnosticService exposes SystemConfigurationReadiness
                    var diag = await ctrl.DiagnosticsEngine.RunDiagnosticsAsync();
                    Assert.Equal(ReadinessState.Blocked, diag.SystemConfigurationReadiness);
                }

                // Case 21: Repeated init/dispose (10x) + ObjectDisposedException guard
                var store = CreateStore(temp);
                store.Save(new HostInfrastructureConfig());
                for (int i = 0; i < 10; i++)
                {
                    var s = new SystemConfigurationService(store, envReaderOverride: _ => null);
                    var r = await s.ValidateConfigurationAsync();
                    Assert.Equal(ConfigurationValidationStatus.Valid, r.OverallStaticStatus);
                    s.Dispose();
                    await Assert.ThrowsAsync<ObjectDisposedException>(() => s.ValidateConfigurationAsync());
                }
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }
    }
}

