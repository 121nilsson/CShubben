namespace Cshubben.Core.Features.ChangeMap;

/// <summary>How far the flow reaches.</summary>
public sealed record FlowLimits(int MaxCallerDepth = 8, int MaxCallersPerNode = 6)
{
    public static FlowLimits Default { get; } = new();
}

/// <summary>
/// Builds the flow of a change. Each side is walked on its own graph (callers up to the entry points, callees one step), then the two walks
/// are laid over each other. An edge's state comes from asking both full graphs, not the walks: an edge is Added only when the base has no such
/// call at all, Removed only when the head has none. So the map never draws a path that existed in neither version.
/// </summary>
public static class FlowSlicer
{
    private sealed class Walk
    {
        public HashSet<string> Nodes { get; } = new(StringComparer.Ordinal);
        public List<Reference> Edges { get; } = new();
        public Dictionary<string, int> Hidden { get; } = new(StringComparer.Ordinal);
    }

    public static ChangeMap Build(
        ChangeRange range, ISnapshotGraph baseGraph, ISnapshotGraph headGraph, IReadOnlyList<FileLines> files,
        AnalysisCoverage coverage, FlowLimits? limits = null)
    {
        limits ??= FlowLimits.Default;
        var graphs = new Dictionary<Side, ISnapshotGraph> { [Side.Base] = baseGraph, [Side.Head] = headGraph };
        var matcher = new DeclarationMatcher(baseGraph.Declarations, headGraph.Declarations);

        var seeds = new Dictionary<Side, Declaration[]>
        {
            [Side.Base] = files.SelectMany(f => baseGraph.MembersTouching(f.BasePath, f.BaseLines)).DistinctBy(d => d.Id).ToArray(),
            [Side.Head] = files.SelectMany(f => headGraph.MembersTouching(f.Path, f.HeadLines)).DistinctBy(d => d.Id).ToArray(),
        };
        var walks = new Dictionary<Side, Walk>
        {
            [Side.Base] = WalkSide(baseGraph, seeds[Side.Base], limits),
            [Side.Head] = WalkSide(headGraph, seeds[Side.Head], limits),
        };

        string KeyOf(Side side, string id)
        {
            if (side == Side.Head) return id;
            var declaration = graphs[Side.Base].Find(id);
            return declaration is not null && matcher.Counterpart(declaration, Side.Base) is { } head ? head.Id : id;
        }

        var changedKeys = seeds.SelectMany(s => s.Value.Select(d => KeyOf(s.Key, d.Id))).ToHashSet(StringComparer.Ordinal);

        var nodes = new Dictionary<string, FlowNode>(StringComparer.Ordinal);
        void AddNode(Side side, string id)
        {
            var key = KeyOf(side, id);
            if (nodes.ContainsKey(key)) return;
            var here = graphs[side].Find(id);
            if (here is null) return;
            var there = matcher.Counterpart(here, side);
            var (baseDecl, headDecl) = side == Side.Base ? (here, there) : (there, here);
            var change = baseDecl is null ? ChangeKind.Added
                : headDecl is null ? ChangeKind.Removed
                : changedKeys.Contains(key) ? ChangeKind.Modified
                : ChangeKind.Unchanged;
            var removedLines = baseDecl is null ? 0 : files.Where(f => f.BasePath == baseDecl.File).Sum(f => f.Count(Side.Base, baseDecl.Span));
            var addedLines = headDecl is null ? 0 : files.Where(f => f.Path == headDecl.File).Sum(f => f.Count(Side.Head, headDecl.Span));
            nodes[key] = new FlowNode(key, baseDecl, headDecl, change, baseDecl is not null && headDecl is not null && baseDecl.Signature != headDecl.Signature,
                addedLines, removedLines);
        }

        foreach (var (side, walk) in walks)
            foreach (var id in walk.Nodes)
                AddNode(side, id);

        var edges = new Dictionary<(string, string, ReferenceKind), (Reference? Base, Reference? Head)>();
        foreach (var (side, walk) in walks)
        {
            foreach (var reference in walk.Edges)
            {
                var key = (KeyOf(side, reference.FromId), KeyOf(side, reference.ToId), reference.Kind);
                var current = edges.GetValueOrDefault(key);
                edges[key] = side == Side.Base ? (current.Base ?? reference, current.Head) : (current.Base, current.Head ?? reference);
            }
        }

        var flowEdges = new List<FlowEdge>();
        foreach (var ((fromKey, toKey, kind), sites) in edges)
        {
            if (!nodes.TryGetValue(fromKey, out var from) || !nodes.TryGetValue(toKey, out var to)) continue;
            var baseRef = sites.Base ?? (from.Base is not null && to.Base is not null ? baseGraph.FindEdge(from.Base.Id, to.Base.Id, kind) : null);
            var headRef = sites.Head ?? (from.Head is not null && to.Head is not null ? headGraph.FindEdge(from.Head.Id, to.Head.Id, kind) : null);
            var any = headRef ?? baseRef!;
            var change = baseRef is not null && headRef is not null ? ChangeKind.Unchanged : headRef is not null ? ChangeKind.Added : ChangeKind.Removed;
            flowEdges.Add(new FlowEdge(
                fromKey, toKey, kind, any.Dispatch, change,
                baseRef is null ? null : new CodeLocation(Side.Base, baseRef.File, baseRef.Line),
                headRef is null ? null : new CodeLocation(Side.Head, headRef.File, headRef.Line)));
        }

        var hidden = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (side, walk) in walks)
            foreach (var (id, count) in walk.Hidden)
            {
                var key = KeyOf(side, id);
                hidden[key] = Math.Max(hidden.GetValueOrDefault(key), count);
            }

        var finalCoverage = coverage with { UnresolvedCallSites = coverage.UnresolvedCallSites + baseGraph.UnresolvedCallSites + headGraph.UnresolvedCallSites };
        return new ChangeMap(
            range,
            nodes.Values.OrderBy(n => n.Current.File, StringComparer.Ordinal).ThenBy(n => n.Current.Span.Start).ToArray(),
            flowEdges.OrderBy(e => e.FromKey, StringComparer.Ordinal).ThenBy(e => e.ToKey, StringComparer.Ordinal).ToArray(),
            hidden,
            finalCoverage);
    }

    private static Walk WalkSide(ISnapshotGraph graph, IReadOnlyList<Declaration> seeds, FlowLimits limits)
    {
        var walk = new Walk();
        var queue = new Queue<(string Id, int Depth)>();
        foreach (var seed in seeds)
        {
            walk.Nodes.Add(seed.Id);
            queue.Enqueue((seed.Id, 0));
            foreach (var callee in graph.CalleesOf(seed.Id))
            {
                walk.Edges.Add(callee);
                walk.Nodes.Add(callee.ToId);
            }
        }

        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (queue.Count > 0)
        {
            var (id, depth) = queue.Dequeue();
            if (!visited.Add(id) || depth >= limits.MaxCallerDepth) continue;

            // Calls through an interface reach this member via the interface member it implements.
            foreach (var member in graph.InterfaceMembersOf(id))
            {
                walk.Nodes.Add(member);
                walk.Edges.Add(graph.FindEdge(member, id, ReferenceKind.ImplementedBy) ?? new Reference(member, id, ReferenceKind.ImplementedBy, Dispatch.Interface, "", 0));
                queue.Enqueue((member, depth + 1));
            }

            var callers = graph.CallersOf(id)
                .GroupBy(r => r.FromId, StringComparer.Ordinal)
                .Select(g => g.First())
                .OrderBy(r => r.File, StringComparer.Ordinal).ThenBy(r => r.Line)
                .ToArray();
            if (callers.Length > limits.MaxCallersPerNode) walk.Hidden[id] = callers.Length - limits.MaxCallersPerNode;
            foreach (var caller in callers.Take(limits.MaxCallersPerNode))
            {
                walk.Edges.Add(caller);
                walk.Nodes.Add(caller.FromId);
                queue.Enqueue((caller.FromId, depth + 1));
            }
        }

        return walk;
    }
}
