using System;
using System.Collections.Generic;
using System.Linq;
using AndroidSyncControl.Infrastructure.AndroidOs.Boot;

namespace AndroidSyncControl.Infrastructure.NativeRuntime.Hal
{
    /// <summary>
    /// L5.4 — Pure static HAL dependency graph evaluator.
    /// Reuses L4 <see cref="BootDependencyEvaluator.TopologicalSort{TNode}"/> (no duplicate TopologicalSort)
    /// and computes incremental reverse-dependency invalidation in O(V + E).
    /// </summary>
    public static class HalDependencyEvaluator
    {
        public static HalDependencyGraphResult Evaluate(
            IReadOnlyList<HalInterfaceDeclaration> declarations,
            IReadOnlySet<string>? changedInterfaces = null)
        {
            var graph = new Dictionary<string, IReadOnlyList<string>>(declarations.Count, StringComparer.Ordinal);
            var reverse = new Dictionary<string, List<string>>(declarations.Count, StringComparer.Ordinal);
            var missing = new List<string>();
            int edgeCount = 0;

            foreach (var d in declarations)
            {
                if (string.IsNullOrWhiteSpace(d.InterfaceName)) continue;
                graph[d.InterfaceName] = d.Dependencies ?? Array.Empty<string>();
                if (!reverse.ContainsKey(d.InterfaceName))
                    reverse[d.InterfaceName] = new List<string>();
            }

            foreach (var (node, deps) in graph)
            {
                foreach (var dep in deps)
                {
                    edgeCount++;
                    if (!graph.ContainsKey(dep))
                    {
                        missing.Add($"{node} -> {dep}");
                    }
                    else
                    {
                        reverse[dep].Add(node);
                    }
                }
            }

            // Reuse L4 canonical Kahn topological sort & cycle detector
            var (isAcyclic, order, cycleNodes) = BootDependencyEvaluator.TopologicalSort(graph, StringComparer.Ordinal);

            int recomputed = graph.Count;
            int reused = 0;
            if (changedInterfaces is not null && changedInterfaces.Count > 0)
            {
                var dirty = new HashSet<string>(StringComparer.Ordinal);
                var q = new Queue<string>();
                foreach (var ch in changedInterfaces)
                {
                    if (graph.ContainsKey(ch) && dirty.Add(ch))
                        q.Enqueue(ch);
                }
                while (q.Count > 0)
                {
                    var cur = q.Dequeue();
                    if (!reverse.TryGetValue(cur, out var dependents)) continue;
                    foreach (var dep in dependents)
                    {
                        if (dirty.Add(dep)) q.Enqueue(dep);
                    }
                }
                recomputed = dirty.Count;
                reused = Math.Max(0, graph.Count - recomputed);
            }

            return new HalDependencyGraphResult(
                IsAcyclic: isAcyclic,
                HasMissingDependencies: missing.Count > 0,
                TopologicalOrder: order,
                CycleMembers: cycleNodes,
                MissingDependencies: missing.AsReadOnly(),
                NodeCount: graph.Count,
                EdgeCount: edgeCount,
                RecomputedNodeCount: recomputed,
                ReusedNodeCount: reused);
        }
    }
}

