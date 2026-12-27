using System;
using System.Collections.Generic;
using System.Linq;
using AndroidSyncControl.Infrastructure.AndroidOs.SystemImage;
using AndroidSyncControl.Infrastructure.Kernel;

namespace AndroidSyncControl.Infrastructure.AndroidOs.Boot
{
    public sealed record ServiceDependencyValidationResult(
        bool HasInvalidDependency,
        bool HasCycle,
        IReadOnlyList<string> TopologicalServiceOrder,
        IReadOnlyList<string> InvalidDependencyMessages,
        IReadOnlyList<string> CycleMembers,
        IReadOnlyList<string> Warnings);

    /// <summary>
    /// Evaluates static Android boot architecture dependencies in O(V + E):
    /// - Kahn topological sort &amp; cycle detection for both the 5-node boot DAG and init.rc service graphs
    /// - BFS reverse-dependency dirty propagation for incremental cache invalidation
    /// - Reuses L4-002 SystemImageCompatibilityReport (zero duplicate disk or partition probing).
    /// </summary>
    public static class BootDependencyEvaluator
    {
        public static readonly IReadOnlyDictionary<BootDependencyNodeId, IReadOnlyList<BootDependencyNodeId>> StaticBootGraph =
            new Dictionary<BootDependencyNodeId, IReadOnlyList<BootDependencyNodeId>>
            {
                [BootDependencyNodeId.SystemImageBaseline] = Array.Empty<BootDependencyNodeId>(),
                [BootDependencyNodeId.KernelAndRamdisk] = new[] { BootDependencyNodeId.SystemImageBaseline },
                [BootDependencyNodeId.InitConfiguration] = new[] { BootDependencyNodeId.KernelAndRamdisk },
                [BootDependencyNodeId.FilesystemAndSelinuxPrep] = new[] { BootDependencyNodeId.SystemImageBaseline, BootDependencyNodeId.KernelAndRamdisk },
                [BootDependencyNodeId.BootReadinessContract] = new[]
                {
                    BootDependencyNodeId.SystemImageBaseline,
                    BootDependencyNodeId.KernelAndRamdisk,
                    BootDependencyNodeId.InitConfiguration,
                    BootDependencyNodeId.FilesystemAndSelinuxPrep,
                },
            };

        public static readonly IReadOnlyList<BootDependencyNodeId> TopologicalOrder = BuildStaticTopologicalOrder();
        public static readonly IReadOnlyDictionary<BootDependencyNodeId, IReadOnlyList<BootDependencyNodeId>> ReverseDependents = BuildReverseGraph();

        /// <summary>
        /// Generic Kahn topological sort + cycle detector: O(V + E).
        /// </summary>
        public static (bool IsAcyclic, IReadOnlyList<TNode> Order, IReadOnlyList<TNode> CycleNodes)
            TopologicalSort<TNode>(IReadOnlyDictionary<TNode, IReadOnlyList<TNode>> dependencies, IEqualityComparer<TNode>? comparer = null)
            where TNode : notnull
        {
            var cmp = comparer ?? EqualityComparer<TNode>.Default;
            var inDegree = new Dictionary<TNode, int>(dependencies.Count, cmp);
            var dependents = new Dictionary<TNode, List<TNode>>(dependencies.Count, cmp);

            foreach (var node in dependencies.Keys)
            {
                inDegree[node] = 0;
                dependents[node] = new List<TNode>();
            }

            foreach (var (node, deps) in dependencies)
            {
                foreach (var dep in deps)
                {
                    if (!dependents.TryGetValue(dep, out var list)) continue;
                    list.Add(node);
                    inDegree[node]++;
                }
            }

            var queue = new Queue<TNode>();
            foreach (var (node, deg) in inDegree)
            {
                if (deg == 0) queue.Enqueue(node);
            }

            var order = new List<TNode>(dependencies.Count);
            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                order.Add(current);
                foreach (var next in dependents[current])
                {
                    int updated = --inDegree[next];
                    if (updated == 0) queue.Enqueue(next);
                }
            }

            if (order.Count == dependencies.Count)
                return (true, order.AsReadOnly(), Array.Empty<TNode>());

            var visited = new HashSet<TNode>(order, cmp);
            var cycleNodes = dependencies.Keys.Where(k => !visited.Contains(k)).ToList().AsReadOnly();
            return (false, order.AsReadOnly(), cycleNodes);
        }

        /// <summary>
        /// BFS reverse-dependency invalidation: marks changed roots and ONLY their transitive downstream dependents dirty.
        /// Complexity: O(V + E).
        /// </summary>
        public static HashSet<BootDependencyNodeId> ComputeDirtyNodes(
            IReadOnlyDictionary<BootDependencyNodeId, string> previousFingerprints,
            IReadOnlyDictionary<BootDependencyNodeId, string> currentFingerprints,
            bool forceRefresh)
        {
            var dirty = new HashSet<BootDependencyNodeId>();
            if (forceRefresh || previousFingerprints.Count < TopologicalOrder.Count)
            {
                foreach (var n in TopologicalOrder) dirty.Add(n);
                return dirty;
            }

            var queue = new Queue<BootDependencyNodeId>();
            foreach (var node in TopologicalOrder)
            {
                if (!previousFingerprints.TryGetValue(node, out string? oldFp) ||
                    !string.Equals(oldFp, currentFingerprints[node], StringComparison.Ordinal))
                {
                    if (dirty.Add(node))
                        queue.Enqueue(node);
                }
            }

            while (queue.Count > 0)
            {
                var cur = queue.Dequeue();
                foreach (var dependent in ReverseDependents[cur])
                {
                    if (dirty.Add(dependent))
                        queue.Enqueue(dependent);
                }
            }

            return dirty;
        }

        /// <summary>
        /// Validates init.rc service dependency graph (missing dependencies, cycles, duplicate triggers) in O(V + E).
        /// Preserves valid repeated Android init triggers (e.g. multiple 'on boot' blocks) while flagging identical duplicate blocks.
        /// </summary>
        public static ServiceDependencyValidationResult ValidateInitServiceGraph(ParsedInitConfig initConfig)
        {
            var invalidMessages = new List<string>();
            var warnings = new List<string>(initConfig.Warnings);
            var serviceMap = new Dictionary<string, IReadOnlyList<string>>(initConfig.Services.Count, StringComparer.Ordinal);

            foreach (var svc in initConfig.Services)
            {
                if (!serviceMap.TryAdd(svc.Name, svc.DependsOnServices))
                    warnings.Add($"Duplicate service definition '{svc.Name}' observed in init configuration.");
            }

            foreach (var svc in initConfig.Services)
            {
                foreach (string dep in svc.DependsOnServices)
                {
                    if (!serviceMap.ContainsKey(dep))
                        invalidMessages.Add($"Service '{svc.Name}' declares missing dependency '{dep}'.");
                }
            }

            // Distinguish repeated valid triggers vs exact duplicate trigger+command blocks
            var seenTriggerBlocks = new HashSet<string>(StringComparer.Ordinal);
            foreach (var act in initConfig.Actions)
            {
                string sig = $"{act.TriggerExpression}|{string.Join(";", act.Commands)}";
                if (!seenTriggerBlocks.Add(sig))
                    warnings.Add($"Duplicate identical trigger block detected for 'on {act.TriggerExpression}'.");
            }

            var (isAcyclic, order, cycleMembers) = TopologicalSort(serviceMap, StringComparer.Ordinal);
            return new ServiceDependencyValidationResult(
                HasInvalidDependency: invalidMessages.Count > 0,
                HasCycle: !isAcyclic,
                TopologicalServiceOrder: order,
                InvalidDependencyMessages: invalidMessages.AsReadOnly(),
                CycleMembers: cycleMembers,
                Warnings: warnings.AsReadOnly());
        }

        public static (BootDependencyNodeResult Node, BootFailureClassification Failure, IReadOnlyList<string> Warnings, IReadOnlyList<string> Errors)
            EvaluateNode(
                BootDependencyNodeId nodeId,
                SystemImageCompatibilityReport? sysImg,
                ParsedInitConfig initConfig,
                IReadOnlyDictionary<BootDependencyNodeId, BootDependencyNodeResult> evaluatedUpstream)
        {
            var deps = StaticBootGraph[nodeId];
            var warnings = new List<string>();
            var errors = new List<string>();

            switch (nodeId)
            {
                case BootDependencyNodeId.SystemImageBaseline:
                {
                    if (sysImg is null)
                        return (new BootDependencyNodeResult(nodeId, BootVerificationStatus.Unknown, deps, false, "System image report unavailable."), BootFailureClassification.None, warnings, errors);
                    if (sysImg.OverallStaticStatus is SystemImageCompatibilityStatus.Incompatible or SystemImageCompatibilityStatus.Unsupported)
                    {
                        string msg = sysImg.Errors.FirstOrDefault() ?? $"System image static compatibility failed ({sysImg.OverallStaticStatus}).";
                        errors.Add(msg);
                        return (new BootDependencyNodeResult(nodeId, BootVerificationStatus.Failed, deps, false, msg), BootFailureClassification.MissingRequiredArtifact, warnings, errors);
                    }
                    if (sysImg.OverallStaticStatus == SystemImageCompatibilityStatus.DegradedProvenance)
                    {
                        string msg = sysImg.Warnings.FirstOrDefault() ?? "System image provenance is DegradedProvenance; excluded from clean QA baseline.";
                        warnings.Add(msg);
                        return (new BootDependencyNodeResult(nodeId, BootVerificationStatus.Degraded, deps, false, msg), BootFailureClassification.None, warnings, errors);
                    }
                    if (sysImg.OverallStaticStatus == SystemImageCompatibilityStatus.Unknown)
                    {
                        string msg = "System image static metadata or provenance is Unknown.";
                        warnings.Add(msg);
                        return (new BootDependencyNodeResult(nodeId, BootVerificationStatus.Unknown, deps, false, msg), BootFailureClassification.None, warnings, errors);
                    }
                    return (new BootDependencyNodeResult(nodeId, BootVerificationStatus.Passed, deps, false,
                        $"Reused L4-002 clean baseline (API {sysImg.OsMetadata.SdkApiLevel}, ABI={sysImg.OsMetadata.PrimaryAbi})."),
                        BootFailureClassification.None, warnings, errors);
                }

                case BootDependencyNodeId.KernelAndRamdisk:
                {
                    if (sysImg is null)
                        return (new BootDependencyNodeResult(nodeId, BootVerificationStatus.Unknown, deps, false, "Kernel/ramdisk report unavailable."), BootFailureClassification.None, warnings, errors);
                    var ramdisk = sysImg.PartitionChecks.FirstOrDefault(p => p.Role == PartitionRole.Ramdisk);
                    var archNode = sysImg.NodeEvaluations.FirstOrDefault(n => n.NodeId == SystemImageNodeId.ArchitectureAndKernelAlignment);
                    if (ramdisk is null || !ramdisk.Present || !ramdisk.Compatible)
                    {
                        string msg = ramdisk?.Evidence ?? "Required ramdisk.img for first-stage init is missing or incompatible.";
                        errors.Add(msg);
                        return (new BootDependencyNodeResult(nodeId, BootVerificationStatus.Failed, deps, false, msg), BootFailureClassification.MissingRequiredArtifact, warnings, errors);
                    }
                    if (archNode is null || archNode.Status is SystemImageCompatibilityStatus.Incompatible or SystemImageCompatibilityStatus.Unsupported)
                    {
                        string msg = archNode?.Explanation ?? "Kernel/architecture alignment failed.";
                        errors.Add(msg);
                        return (new BootDependencyNodeResult(nodeId, BootVerificationStatus.Failed, deps, false, msg), BootFailureClassification.DependencyInvalid, warnings, errors);
                    }
                    return (new BootDependencyNodeResult(nodeId, BootVerificationStatus.Passed, deps, false,
                        $"Kernel binary & first-stage ramdisk verified statically ({ramdisk.DetectedFormat})."),
                        BootFailureClassification.None, warnings, errors);
                }

                case BootDependencyNodeId.InitConfiguration:
                {
                    if (initConfig.AccessStatus == InitArtifactAccessStatus.Missing)
                    {
                        string msg = initConfig.Warnings.FirstOrDefault() ?? "Required init.rc artifact is missing.";
                        errors.Add(msg);
                        return (new BootDependencyNodeResult(nodeId, BootVerificationStatus.Failed, deps, false, msg), BootFailureClassification.MissingRequiredArtifact, warnings, errors);
                    }
                    if (initConfig.AccessStatus == InitArtifactAccessStatus.UnaccessibleInsidePartition)
                    {
                        string msg = initConfig.Warnings.FirstOrDefault() ?? "init.rc is packed inside ramdisk/system partition; static init graph is Unknown/NotTested.";
                        warnings.Add(msg);
                        return (new BootDependencyNodeResult(nodeId, BootVerificationStatus.Unknown, deps, false, msg), BootFailureClassification.None, warnings, errors);
                    }
                    if (initConfig.AccessStatus == InitArtifactAccessStatus.ParseError)
                    {
                        string msg = initConfig.Warnings.FirstOrDefault() ?? "Failed to read init.rc.";
                        errors.Add(msg);
                        return (new BootDependencyNodeResult(nodeId, BootVerificationStatus.Failed, deps, false, msg), BootFailureClassification.DependencyInvalid, warnings, errors);
                    }

                    var svcCheck = ValidateInitServiceGraph(initConfig);
                    warnings.AddRange(svcCheck.Warnings);
                    if (svcCheck.HasCycle)
                    {
                        string msg = $"Init service dependency cycle detected involving: {string.Join(", ", svcCheck.CycleMembers)}.";
                        errors.Add(msg);
                        return (new BootDependencyNodeResult(nodeId, BootVerificationStatus.Failed, deps, false, msg), BootFailureClassification.DependencyCycle, warnings, errors);
                    }
                    if (svcCheck.HasInvalidDependency)
                    {
                        errors.AddRange(svcCheck.InvalidDependencyMessages);
                        return (new BootDependencyNodeResult(nodeId, BootVerificationStatus.Failed, deps, false, svcCheck.InvalidDependencyMessages[0]), BootFailureClassification.DependencyInvalid, warnings, errors);
                    }

                    return (new BootDependencyNodeResult(nodeId, BootVerificationStatus.Passed, deps, false,
                        $"Parsed init.rc statically: {initConfig.Imports.Count} import(s), {initConfig.Actions.Count} action(s), {initConfig.Services.Count} service(s) (acyclic)."),
                        BootFailureClassification.None, warnings, errors);
                }

                case BootDependencyNodeId.FilesystemAndSelinuxPrep:
                {
                    if (sysImg is null)
                        return (new BootDependencyNodeResult(nodeId, BootVerificationStatus.Unknown, deps, false, "Filesystem report unavailable."), BootFailureClassification.None, warnings, errors);
                    var partNode = sysImg.NodeEvaluations.FirstOrDefault(n => n.NodeId == SystemImageNodeId.PartitionLayout);
                    if (partNode is null || partNode.Status == SystemImageCompatibilityStatus.Incompatible)
                    {
                        string msg = partNode?.Explanation ?? "Required Android boot partitions (system/vendor/ramdisk) failed static validation.";
                        errors.Add(msg);
                        return (new BootDependencyNodeResult(nodeId, BootVerificationStatus.Failed, deps, false, msg), BootFailureClassification.MissingRequiredArtifact, warnings, errors);
                    }
                    if (partNode.Status == SystemImageCompatibilityStatus.Unknown)
                    {
                        warnings.Add(partNode.Explanation);
                        return (new BootDependencyNodeResult(nodeId, BootVerificationStatus.Unknown, deps, false, partNode.Explanation), BootFailureClassification.None, warnings, errors);
                    }
                    return (new BootDependencyNodeResult(nodeId, BootVerificationStatus.Passed, deps, false,
                        $"Boot partition layout verified (system/vendor/ramdisk ready; live SELinux & mount enforcement remain NotTested)."),
                        BootFailureClassification.None, warnings, errors);
                }

                default: // BootReadinessContract
                {
                    var upstreamStatuses = deps.Select(d => evaluatedUpstream[d].Status).ToList();
                    if (upstreamStatuses.Contains(BootVerificationStatus.Failed))
                        return (new BootDependencyNodeResult(nodeId, BootVerificationStatus.Failed, deps, false, "Upstream static boot requirement failed."), BootFailureClassification.DependencyInvalid, warnings, errors);
                    if (upstreamStatuses.Contains(BootVerificationStatus.Blocked))
                        return (new BootDependencyNodeResult(nodeId, BootVerificationStatus.Blocked, deps, false, "Upstream static boot requirement blocked."), BootFailureClassification.AdmissionRejected, warnings, errors);
                    if (upstreamStatuses.Contains(BootVerificationStatus.Degraded))
                        return (new BootDependencyNodeResult(nodeId, BootVerificationStatus.Degraded, deps, false, "Static boot checks succeeded with degraded image provenance."), BootFailureClassification.None, warnings, errors);
                    if (upstreamStatuses.Contains(BootVerificationStatus.Unknown))
                        return (new BootDependencyNodeResult(nodeId, BootVerificationStatus.Unknown, deps, false, "Core partitions verified, but packed init.rc remains uninspected on host (Unknown until live Guest boot)."), BootFailureClassification.None, warnings, errors);
                    return (new BootDependencyNodeResult(nodeId, BootVerificationStatus.Passed, deps, false, "All static Android boot prerequisites verified."), BootFailureClassification.None, warnings, errors);
                }
            }
        }

        private static IReadOnlyList<BootDependencyNodeId> BuildStaticTopologicalOrder()
        {
            var (acyclic, order, _) = TopologicalSort(StaticBootGraph);
            if (!acyclic)
                throw new InvalidOperationException("StaticBootGraph contains a dependency cycle.");
            return order;
        }

        private static IReadOnlyDictionary<BootDependencyNodeId, IReadOnlyList<BootDependencyNodeId>> BuildReverseGraph()
        {
            var rev = StaticBootGraph.Keys.ToDictionary(n => n, _ => new List<BootDependencyNodeId>());
            foreach (var (node, deps) in StaticBootGraph)
            {
                foreach (var dep in deps)
                    rev[dep].Add(node);
            }
            return rev.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<BootDependencyNodeId>)kv.Value.AsReadOnly());
        }
    }
}
