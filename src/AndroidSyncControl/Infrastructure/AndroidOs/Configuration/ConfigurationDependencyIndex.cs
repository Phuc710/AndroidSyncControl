using System;
using System.Collections.Generic;
using System.Linq;
using AndroidSyncControl.Infrastructure.AndroidOs.Boot;

namespace AndroidSyncControl.Infrastructure.AndroidOs.Configuration
{
    /// <summary>
    /// Forward and reverse dependency index for configuration validation rules.
    /// Reuses BootDependencyEvaluator.TopologicalSort (Kahn O(V+E)) for cycle detection and ordering;
    /// computes dirty-node invalidation via BFS over reverse edges in O(V_dirty + E_dirty).
    /// </summary>
    public sealed class ConfigurationDependencyIndex
    {
        public static readonly IReadOnlyDictionary<ConfigurationNodeId, IReadOnlyList<ConfigurationNodeId>> CanonicalGraph =
            new Dictionary<ConfigurationNodeId, IReadOnlyList<ConfigurationNodeId>>
            {
                [ConfigurationNodeId.SchemaVersion] = Array.Empty<ConfigurationNodeId>(),
                [ConfigurationNodeId.SdkPath] = new[] { ConfigurationNodeId.SchemaVersion },
                [ConfigurationNodeId.SystemImageReference] = new[] { ConfigurationNodeId.SdkPath },
                [ConfigurationNodeId.ApiCompatibility] = new[] { ConfigurationNodeId.SystemImageReference },
                [ConfigurationNodeId.CpuBudget] = new[] { ConfigurationNodeId.SchemaVersion },
                [ConfigurationNodeId.RamBudget] = new[] { ConfigurationNodeId.SchemaVersion },
                [ConfigurationNodeId.StorageQuota] = new[] { ConfigurationNodeId.SchemaVersion },
                [ConfigurationNodeId.GraphicsBackend] = new[] { ConfigurationNodeId.SchemaVersion, ConfigurationNodeId.RamBudget },
                [ConfigurationNodeId.SnapshotCompatibility] = new[] { ConfigurationNodeId.SystemImageReference, ConfigurationNodeId.StorageQuota },
                [ConfigurationNodeId.LifecycleTimeouts] = new[] { ConfigurationNodeId.SchemaVersion },
                [ConfigurationNodeId.DiagnosticsPolicy] = new[] { ConfigurationNodeId.SchemaVersion },
                [ConfigurationNodeId.QaAndDevToolPolicy] = new[] { ConfigurationNodeId.SdkPath, ConfigurationNodeId.ApiCompatibility },
            };

        private static readonly IReadOnlyDictionary<string, ConfigurationNodeId> KeyToNodeMap =
            new Dictionary<string, ConfigurationNodeId>(StringComparer.OrdinalIgnoreCase)
            {
                ["schema.version"] = ConfigurationNodeId.SchemaVersion,
                ["sdk.path"] = ConfigurationNodeId.SdkPath,
                ["sdk.avd_home"] = ConfigurationNodeId.SdkPath,
                ["sysimg.path"] = ConfigurationNodeId.SystemImageReference,
                ["sysimg.api_level"] = ConfigurationNodeId.ApiCompatibility,
                ["guest.min_api"] = ConfigurationNodeId.ApiCompatibility,
                ["guest.vcpu"] = ConfigurationNodeId.CpuBudget,
                ["host.reserved_cores"] = ConfigurationNodeId.CpuBudget,
                ["guest.ram_mb"] = ConfigurationNodeId.RamBudget,
                ["host.reserve_ram_mb"] = ConfigurationNodeId.RamBudget,
                ["storage.min_free_gb"] = ConfigurationNodeId.StorageQuota,
                ["graphics.backend"] = ConfigurationNodeId.GraphicsBackend,
                ["graphics.allow_software_fallback"] = ConfigurationNodeId.GraphicsBackend,
                ["snapshot.verify_checksum"] = ConfigurationNodeId.SnapshotCompatibility,
                ["lifecycle.startup_timeout_ms"] = ConfigurationNodeId.LifecycleTimeouts,
                ["lifecycle.shutdown_timeout_ms"] = ConfigurationNodeId.LifecycleTimeouts,
                ["diagnostics.ring_capacity"] = ConfigurationNodeId.DiagnosticsPolicy,
                ["diagnostics.idle_sampling_ms"] = ConfigurationNodeId.DiagnosticsPolicy,
                ["qa.authorized_prefix"] = ConfigurationNodeId.QaAndDevToolPolicy,
                ["tools.proxypin_scope"] = ConfigurationNodeId.QaAndDevToolPolicy,
            };

        public static ConfigurationDependencyIndex Canonical { get; } = new(CanonicalGraph);

        public IReadOnlyDictionary<ConfigurationNodeId, IReadOnlyList<ConfigurationNodeId>> ForwardDependencies { get; }
        public IReadOnlyDictionary<ConfigurationNodeId, IReadOnlyList<ConfigurationNodeId>> ReverseDependencies { get; }
        public IReadOnlyList<ConfigurationNodeId> TopologicalOrder { get; }
        public bool IsAcyclic { get; }
        public IReadOnlyList<ConfigurationNodeId> CycleNodes { get; }

        public ConfigurationDependencyIndex(IReadOnlyDictionary<ConfigurationNodeId, IReadOnlyList<ConfigurationNodeId>> graph)
        {
            ForwardDependencies = graph ?? throw new ArgumentNullException(nameof(graph));

            var rev = new Dictionary<ConfigurationNodeId, List<ConfigurationNodeId>>(graph.Count);
            foreach (var k in graph.Keys)
                rev[k] = new List<ConfigurationNodeId>();

            foreach (var (node, deps) in graph)
            {
                foreach (var dep in deps)
                {
                    if (rev.TryGetValue(dep, out var list))
                        list.Add(node);
                }
            }
            ReverseDependencies = rev.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<ConfigurationNodeId>)kv.Value.AsReadOnly());

            // Reuse L4-003 Kahn topological sort + cycle detection (O(V + E))
            var (acyclic, order, cycleNodes) = BootDependencyEvaluator.TopologicalSort(graph);
            IsAcyclic = acyclic;
            TopologicalOrder = order;
            CycleNodes = cycleNodes;
        }

        public static ConfigurationNodeId MapKeyToNode(string key)
            => KeyToNodeMap.TryGetValue(key, out var node) ? node : ConfigurationNodeId.DiagnosticsPolicy;

        /// <summary>
        /// Propagates invalidation strictly to changed nodes and their transitive downstream dependents.
        /// Complexity: O(V_dirty + E_dirty).
        /// </summary>
        public HashSet<ConfigurationNodeId> ComputeDirtyNodes(
            IReadOnlyDictionary<ConfigurationNodeId, string> previousNodeSignatures,
            IReadOnlyDictionary<ConfigurationNodeId, string> currentNodeSignatures,
            bool forceFull)
        {
            var dirty = new HashSet<ConfigurationNodeId>();
            if (forceFull || previousNodeSignatures.Count < TopologicalOrder.Count)
            {
                for (int i = 0; i < TopologicalOrder.Count; i++)
                    dirty.Add(TopologicalOrder[i]);
                return dirty;
            }

            var queue = new Queue<ConfigurationNodeId>();
            for (int i = 0; i < TopologicalOrder.Count; i++)
            {
                var node = TopologicalOrder[i];
                if (!previousNodeSignatures.TryGetValue(node, out string? oldSig) ||
                    !string.Equals(oldSig, currentNodeSignatures[node], StringComparison.Ordinal))
                {
                    if (dirty.Add(node))
                        queue.Enqueue(node);
                }
            }

            while (queue.Count > 0)
            {
                var cur = queue.Dequeue();
                if (!ReverseDependencies.TryGetValue(cur, out var dependents)) continue;
                for (int i = 0; i < dependents.Count; i++)
                {
                    var dep = dependents[i];
                    if (dirty.Add(dep))
                        queue.Enqueue(dep);
                }
            }

            return dirty;
        }
    }
}

