namespace Cshubben.Core.Features.ChangeMap;

/// <summary>A change map cut down to what a reviewer needs, and how much was left out.</summary>
public sealed record FocusedMap(ChangeMap Map, int HiddenTests, int HiddenContext)
{
    public int Hidden => HiddenTests + HiddenContext;
}

/// <summary>A change map whose tests are folded into one card; <paramref name="Tests"/> are the members behind it.</summary>
public sealed record GroupedMap(ChangeMap Map, IReadOnlyList<FlowNode> Tests);

/// <summary>
/// The default view of a change map. Keeps the changed members, both ends of every added or removed call, and the unchanged members on a
/// path from an entry point down to a change (so "which endpoint reaches this" stays visible). Drops tests (as callers they are noise) and
/// unchanged context: callees a changed method still calls the same way, and callers that never lead to an entry point. A change no entry
/// point reaches keeps its direct callers. Pure.
/// </summary>
public static class ChangeMapFocus
{
    public static FocusedMap Focus(ChangeMap map, bool hideTests = true)
    {
        var tests = hideTests
            ? map.Nodes.Where(n => IsTest(n.Current)).Select(n => n.Key).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        var active = map.Nodes.Where(n => !tests.Contains(n.Key)).ToDictionary(n => n.Key, StringComparer.Ordinal);
        var edges = map.Edges.Where(e => active.ContainsKey(e.FromKey) && active.ContainsKey(e.ToKey)).ToArray();

        var callers = active.Keys.ToDictionary(k => k, _ => new List<string>(), StringComparer.Ordinal);
        var callees = active.Keys.ToDictionary(k => k, _ => new List<string>(), StringComparer.Ordinal);
        foreach (var edge in edges)
        {
            callers[edge.ToKey].Add(edge.FromKey);
            callees[edge.FromKey].Add(edge.ToKey);
        }

        var changed = active.Values.Where(n => n.Change != ChangeKind.Unchanged).Select(n => n.Key)
            .Concat(edges.Where(e => e.Change != ChangeKind.Unchanged).SelectMany(e => new[] { e.FromKey, e.ToKey }))
            .ToHashSet(StringComparer.Ordinal);

        var keep = new HashSet<string>(changed, StringComparer.Ordinal);
        foreach (var start in changed)
        {
            // Members above this change, and those of them that are reached from an entry point.
            var above = Reach(start, callers);
            var entries = above.Where(k => active[k].IsEntry).ToArray();
            if (entries.Length == 0 && !active[start].IsEntry)
            {
                keep.UnionWith(callers[start]);
                continue;
            }

            foreach (var entry in entries)
            {
                var below = Reach(entry, callees);
                keep.UnionWith(above.Where(below.Contains));
                keep.Add(entry);
            }
        }

        var nodes = map.Nodes.Where(n => keep.Contains(n.Key)).ToArray();
        var kept = map.Edges.Where(e => keep.Contains(e.FromKey) && keep.Contains(e.ToKey)).ToArray();
        var hidden = map.HiddenCallers.Where(h => keep.Contains(h.Key)).ToDictionary(h => h.Key, h => h.Value, StringComparer.Ordinal);
        return new FocusedMap(map with { Nodes = nodes, Edges = kept, HiddenCallers = hidden }, tests.Count, active.Count - nodes.Length);
    }

    /// <summary>The key of the card that stands for all tests in <see cref="GroupTests"/>.</summary>
    public const string TestsKey = "group:tests";

    /// <summary>
    /// The full map with every test folded into one card, so tests do not crowd the entry column with a line each. The card calls each member
    /// any test calls, once, as an unchanged call: tests show what is covered, the change itself is elsewhere. Pure.
    /// </summary>
    public static GroupedMap GroupTests(ChangeMap map)
    {
        var tests = map.Nodes.Where(n => IsTest(n.Current)).ToArray();
        if (tests.Length == 0) return new GroupedMap(map, tests);

        var keys = tests.Select(n => n.Key).ToHashSet(StringComparer.Ordinal);
        var group = new Declaration(TestsKey, DeclarationKind.Class, tests.Length == 1 ? "1 test" : tests.Length + " tests", "", ProjectScope.RootProject,
            "", "", "", new LineSpan(0, 0), null);
        var groupNode = new FlowNode(TestsKey, null, group, ChangeKind.Unchanged, false);
        var groupEdges = map.Edges.Where(e => keys.Contains(e.FromKey) && !keys.Contains(e.ToKey)).Select(e => e.ToKey).Distinct(StringComparer.Ordinal)
            .Select(to => new FlowEdge(TestsKey, to, ReferenceKind.Calls, Dispatch.Direct, ChangeKind.Unchanged, null, null));

        var nodes = new[] { groupNode }.Concat(map.Nodes.Where(n => !keys.Contains(n.Key))).ToArray();
        var edges = groupEdges.Concat(map.Edges.Where(e => !keys.Contains(e.FromKey) && !keys.Contains(e.ToKey))).ToArray();
        var hidden = map.HiddenCallers.Where(h => !keys.Contains(h.Key)).ToDictionary(h => h.Key, h => h.Value, StringComparer.Ordinal);
        return new GroupedMap(map with { Nodes = nodes, Edges = edges, HiddenCallers = hidden }, tests);
    }

    /// <summary>Test code: a test project, a file under a tests folder, or a class named "...Tests".</summary>
    public static bool IsTest(Declaration d) =>
        ProjectScope.IsTestProject(d.Project) || ProjectScope.IsTestPath(d.File)
        || d.Container.Split('.')[^1].EndsWith("Tests", StringComparison.Ordinal);

    private static HashSet<string> Reach(string start, Dictionary<string, List<string>> next)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal) { start };
        var queue = new Queue<string>();
        queue.Enqueue(start);
        while (queue.Count > 0)
            foreach (var n in next[queue.Dequeue()])
                if (seen.Add(n)) queue.Enqueue(n);
        return seen;
    }
}
