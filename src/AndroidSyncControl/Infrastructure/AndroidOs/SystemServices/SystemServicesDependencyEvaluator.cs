using System;
using System.Collections.Generic;
using System.Linq;
using AndroidSyncControl.Infrastructure.AndroidOs.Boot;
using AndroidSyncControl.Infrastructure.AndroidOs.Packages;
using AndroidSyncControl.Infrastructure.Host.Resources;
using AndroidSyncControl.Infrastructure.Kernel;

namespace AndroidSyncControl.Infrastructure.AndroidOs.SystemServices
{
    /// <summary>
    /// Evaluates the 6-node Android System Services dependency graph in O(V + E):
    /// BinderIpcFoundation -> PackageManagerService -> ActivityManagerLifecycle ->
    /// FrameworkMemoryManagement -> PermissionIsolationBoundary -> SystemServicesReadiness.
    /// Reuses BootDependencyEvaluator.TopologicalSort (SSOT) and BFS reverse dirty invalidation.
    /// </summary>
    public static class SystemServicesDependencyEvaluator
    {
        public static readonly IReadOnlyDictionary<SystemServiceNodeId, IReadOnlyList<SystemServiceNodeId>> Graph =
            new Dictionary<SystemServiceNodeId, IReadOnlyList<SystemServiceNodeId>>
            {
                [SystemServiceNodeId.BinderIpcFoundation] = Array.Empty<SystemServiceNodeId>(),
                [SystemServiceNodeId.PackageManagerService] = new[] { SystemServiceNodeId.BinderIpcFoundation },
                [SystemServiceNodeId.ActivityManagerLifecycle] = new[] { SystemServiceNodeId.BinderIpcFoundation, SystemServiceNodeId.PackageManagerService },
                [SystemServiceNodeId.FrameworkMemoryManagement] = new[] { SystemServiceNodeId.BinderIpcFoundation, SystemServiceNodeId.ActivityManagerLifecycle },
                [SystemServiceNodeId.PermissionIsolationBoundary] = new[] { SystemServiceNodeId.BinderIpcFoundation, SystemServiceNodeId.PackageManagerService },
                [SystemServiceNodeId.SystemServicesReadiness] = new[]
                {
                    SystemServiceNodeId.BinderIpcFoundation,
                    SystemServiceNodeId.PackageManagerService,
                    SystemServiceNodeId.ActivityManagerLifecycle,
                    SystemServiceNodeId.FrameworkMemoryManagement,
                    SystemServiceNodeId.PermissionIsolationBoundary,
                },
            };

        public static readonly IReadOnlyList<SystemServiceNodeId> TopologicalOrder = BuildTopoOrder();
        public static readonly IReadOnlyDictionary<SystemServiceNodeId, IReadOnlyList<SystemServiceNodeId>> ReverseDependents = BuildReverseGraph();

        public static HashSet<SystemServiceNodeId> ComputeDirtyNodes(
            IReadOnlyDictionary<SystemServiceNodeId, string> previousFps,
            IReadOnlyDictionary<SystemServiceNodeId, string> currentFps,
            bool forceRefresh)
        {
            var dirty = new HashSet<SystemServiceNodeId>();
            if (forceRefresh || previousFps.Count < TopologicalOrder.Count)
            {
                for (int i = 0; i < TopologicalOrder.Count; i++) dirty.Add(TopologicalOrder[i]);
                return dirty;
            }

            var queue = new Queue<SystemServiceNodeId>();
            for (int i = 0; i < TopologicalOrder.Count; i++)
            {
                var n = TopologicalOrder[i];
                if (!previousFps.TryGetValue(n, out string? oldFp) || !string.Equals(oldFp, currentFps[n], StringComparison.Ordinal))
                {
                    if (dirty.Add(n)) queue.Enqueue(n);
                }
            }

            while (queue.Count > 0)
            {
                var cur = queue.Dequeue();
                foreach (var dep in ReverseDependents[cur])
                {
                    if (dirty.Add(dep)) queue.Enqueue(dep);
                }
            }
            return dirty;
        }

        public static (SystemServiceNodeEvaluation Node, ServiceFailureCategory Failure, IReadOnlyList<string> Warnings, IReadOnlyList<string> Errors)
            EvaluateNode(
                SystemServiceNodeId nodeId,
                BinderIpcCompatibilityReport? binderRep,
                PackageManagerCompatibilitySummary pmSummary,
                AppLifecycleVerificationSummary lifecycleSummary,
                FrameworkMemoryDiagnostics memDiag,
                IReadOnlyDictionary<SystemServiceNodeId, SystemServiceNodeEvaluation> upstream,
                string? targetServiceName)
        {
            var deps = Graph[nodeId];
            var warnings = new List<string>();
            var errors = new List<string>();

            switch (nodeId)
            {
                case SystemServiceNodeId.BinderIpcFoundation:
                {
                    if (binderRep is null)
                        return (new SystemServiceNodeEvaluation(nodeId, SystemServiceStatus.Unknown, deps, false, "Binder IPC compatibility report unavailable."), ServiceFailureCategory.None, warnings, errors);

                    if (!binderRep.PermissionIsolationEnforced)
                    {
                        string msg = binderRep.Errors.FirstOrDefault() ?? "Binder permission isolation boundary violated.";
                        errors.Add(msg);
                        return (new SystemServiceNodeEvaluation(nodeId, SystemServiceStatus.Blocked, deps, false, msg), ServiceFailureCategory.PermissionDenied, warnings, errors);
                    }
                    if (binderRep.OverallStaticStatus is KernelVerificationStatus.Invalid or KernelVerificationStatus.Unsupported)
                    {
                        string msg = binderRep.Errors.FirstOrDefault() ?? $"Binder foundation invalid ({binderRep.OverallStaticStatus}).";
                        errors.Add(msg);
                        return (new SystemServiceNodeEvaluation(nodeId, SystemServiceStatus.Failed, deps, false, msg), ServiceFailureCategory.InvalidContract, warnings, errors);
                    }
                    if (binderRep.ImageProvenance == ImageProvenanceStatus.ModifiedOrUnknownProvenance)
                    {
                        warnings.Add("Binder foundation evaluated on non-stock image provenance.");
                        return (new SystemServiceNodeEvaluation(nodeId, SystemServiceStatus.Degraded, deps, false, "Binder static checks passed with non-stock image provenance."), ServiceFailureCategory.None, warnings, errors);
                    }
                    return (new SystemServiceNodeEvaluation(nodeId, SystemServiceStatus.ReadyStatic, deps, false, "L3 Binder IPC foundation & AIDL contract statically verified."), ServiceFailureCategory.None, warnings, errors);
                }

                case SystemServiceNodeId.PackageManagerService:
                {
                    if (pmSummary.TotalPackagesEvaluated == 0)
                        return (new SystemServiceNodeEvaluation(nodeId, SystemServiceStatus.ReadyStatic, deps, false, pmSummary.Summary), ServiceFailureCategory.None, warnings, errors);

                    if (pmSummary.ProjectOwnedQaFixtures == 0 && pmSummary.IncompatiblePackages > 0)
                    {
                        warnings.Add(pmSummary.Summary);
                        return (new SystemServiceNodeEvaluation(nodeId, SystemServiceStatus.Degraded, deps, false, pmSummary.Summary), ServiceFailureCategory.None, warnings, errors);
                    }
                    return (new SystemServiceNodeEvaluation(nodeId, SystemServiceStatus.ReadyStatic, deps, false, pmSummary.Summary), ServiceFailureCategory.None, warnings, errors);
                }

                case SystemServiceNodeId.ActivityManagerLifecycle:
                {
                    if (lifecycleSummary.Status == SystemServiceStatus.Blocked)
                    {
                        errors.Add(lifecycleSummary.Summary);
                        return (new SystemServiceNodeEvaluation(nodeId, SystemServiceStatus.Blocked, deps, false, lifecycleSummary.Summary), ServiceFailureCategory.PermissionDenied, warnings, errors);
                    }
                    if (lifecycleSummary.Status == SystemServiceStatus.Failed)
                    {
                        errors.Add(lifecycleSummary.Summary);
                        return (new SystemServiceNodeEvaluation(nodeId, SystemServiceStatus.Failed, deps, false, lifecycleSummary.Summary), ServiceFailureCategory.InvalidContract, warnings, errors);
                    }
                    if (lifecycleSummary.Status == SystemServiceStatus.Degraded)
                        warnings.Add(lifecycleSummary.Summary);
                    return (new SystemServiceNodeEvaluation(nodeId, lifecycleSummary.Status, deps, false, lifecycleSummary.Summary), ServiceFailureCategory.None, warnings, errors);
                }

                case SystemServiceNodeId.FrameworkMemoryManagement:
                {
                    if (memDiag.Status == SystemServiceStatus.Blocked)
                    {
                        warnings.Add(memDiag.Summary);
                        return (new SystemServiceNodeEvaluation(nodeId, SystemServiceStatus.Blocked, deps, false, memDiag.Summary), ServiceFailureCategory.HostAdmissionBlocked, warnings, errors);
                    }
                    return (new SystemServiceNodeEvaluation(nodeId, memDiag.Status, deps, false, memDiag.Summary), ServiceFailureCategory.None, warnings, errors);
                }

                case SystemServiceNodeId.PermissionIsolationBoundary:
                {
                    if (!string.IsNullOrWhiteSpace(targetServiceName) &&
                        !BinderIpcValidationService.IsAuthorizedTargetService(targetServiceName, out string reason))
                    {
                        errors.Add(reason);
                        return (new SystemServiceNodeEvaluation(nodeId, SystemServiceStatus.Blocked, deps, false, reason), ServiceFailureCategory.PermissionDenied, warnings, errors);
                    }

                    bool binderIso = binderRep?.PermissionIsolationEnforced ?? true;
                    if (!binderIso || lifecycleSummary.Status == SystemServiceStatus.Blocked)
                    {
                        string msg = "Permission isolation boundary failed for Binder or QA fixture manifest.";
                        errors.Add(msg);
                        return (new SystemServiceNodeEvaluation(nodeId, SystemServiceStatus.Blocked, deps, false, msg), ServiceFailureCategory.PermissionDenied, warnings, errors);
                    }
                    return (new SystemServiceNodeEvaluation(nodeId, SystemServiceStatus.ReadyStatic, deps, false, "Strict project-owned QA namespace (com.androidsynccontrol.qa.*) & component isolation enforced."), ServiceFailureCategory.None, warnings, errors);
                }

                default: // SystemServicesReadiness
                {
                    var statuses = deps.Select(d => upstream[d].Status).ToList();
                    if (statuses.Contains(SystemServiceStatus.Failed))
                        return (new SystemServiceNodeEvaluation(nodeId, SystemServiceStatus.Failed, deps, false, "One or more Android System Services checks failed."), ServiceFailureCategory.InvalidContract, warnings, errors);
                    if (statuses.Contains(SystemServiceStatus.Blocked))
                        return (new SystemServiceNodeEvaluation(nodeId, SystemServiceStatus.Blocked, deps, false, "System Services execution blocked by host admission or permission boundary."), ServiceFailureCategory.HostAdmissionBlocked, warnings, errors);
                    if (statuses.Contains(SystemServiceStatus.Degraded))
                        return (new SystemServiceNodeEvaluation(nodeId, SystemServiceStatus.Degraded, deps, false, "Static System Services verified with degraded warnings."), ServiceFailureCategory.None, warnings, errors);
                    if (statuses.Contains(SystemServiceStatus.Unknown))
                        return (new SystemServiceNodeEvaluation(nodeId, SystemServiceStatus.Unknown, deps, false, "System Services metadata incomplete (Unknown)."), ServiceFailureCategory.None, warnings, errors);
                    return (new SystemServiceNodeEvaluation(nodeId, SystemServiceStatus.ReadyStatic, deps, false, "All Android System Services contracts statically verified; live Guest runtime remains NotTested."), ServiceFailureCategory.None, warnings, errors);
                }
            }
        }

        private static IReadOnlyList<SystemServiceNodeId> BuildTopoOrder()
        {
            var (acyclic, order, _) = BootDependencyEvaluator.TopologicalSort(Graph);
            if (!acyclic) throw new InvalidOperationException("SystemServicesDependencyEvaluator graph contains a cycle.");
            return order;
        }

        private static IReadOnlyDictionary<SystemServiceNodeId, IReadOnlyList<SystemServiceNodeId>> BuildReverseGraph()
        {
            var rev = Graph.Keys.ToDictionary(n => n, _ => new List<SystemServiceNodeId>());
            foreach (var (node, deps) in Graph)
            {
                foreach (var dep in deps) rev[dep].Add(node);
            }
            return rev.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<SystemServiceNodeId>)kv.Value.AsReadOnly());
        }
    }
}

