namespace Cshubben.Core.Features.ChangeMap;

/// <summary>
/// What a selection lights up: <paramref name="Nodes"/> and <paramref name="Edges"/> (indexes into the edge list) on the way to it and from
/// it, and <paramref name="Direct"/>, the edges that touch the selection itself.
/// </summary>
public sealed record TracedPath(IReadOnlySet<string> Nodes, IReadOnlySet<int> Edges, IReadOnlySet<int> Direct);

/// <summary>
/// The route through a selected card or call: everything that leads to it, back to the entry points, and everything it reaches. That is the
/// question a reviewer has about a member ("how do we get here, and what happens next"), where one hop each way only names the neighbours. Pure.
/// </summary>
public static class FlowTrace
{
    public static TracedPath Node(IReadOnlyList<FlowEdge> edges, string key)
    {
        var nodes = new HashSet<string>(StringComparer.Ordinal) { key };
        var lit = new HashSet<int>();
        Walk(edges, key, up: true, nodes, lit);
        Walk(edges, key, up: false, nodes, lit);
        var direct = Enumerable.Range(0, edges.Count).Where(i => edges[i].FromKey == key || edges[i].ToKey == key).ToHashSet();
        return new TracedPath(nodes, lit, direct);
    }

    public static TracedPath Edge(IReadOnlyList<FlowEdge> edges, int index)
    {
        var edge = edges[index];
        var nodes = new HashSet<string>(StringComparer.Ordinal) { edge.FromKey, edge.ToKey };
        var lit = new HashSet<int> { index };
        Walk(edges, edge.FromKey, up: true, nodes, lit);
        Walk(edges, edge.ToKey, up: false, nodes, lit);
        return new TracedPath(nodes, lit, new HashSet<int> { index });
    }

    private static void Walk(IReadOnlyList<FlowEdge> edges, string start, bool up, HashSet<string> nodes, HashSet<int> lit)
    {
        // Its own visited set: in a cycle a member is both above and below the selection, and both directions must be walked in full.
        var seen = new HashSet<string>(StringComparer.Ordinal) { start };
        var queue = new Queue<string>();
        queue.Enqueue(start);
        while (queue.Count > 0)
        {
            var key = queue.Dequeue();
            for (var i = 0; i < edges.Count; i++)
            {
                var edge = edges[i];
                if (edge.FromKey == edge.ToKey || (up ? edge.ToKey : edge.FromKey) != key) continue;
                lit.Add(i);
                var other = up ? edge.FromKey : edge.ToKey;
                nodes.Add(other);
                if (seen.Add(other)) queue.Enqueue(other);
            }
        }
    }
}
