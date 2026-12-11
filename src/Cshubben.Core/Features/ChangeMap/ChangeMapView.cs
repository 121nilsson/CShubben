namespace Cshubben.Core.Features.ChangeMap;

/// <summary>What a card says about tests: how many reach the member, and whether a changed member has none.</summary>
public sealed record CardSignal(int Tests, bool NoTestFound)
{
    public static CardSignal None { get; } = new(0, false);
}

/// <summary>
/// Members of one type that no drawn call touches. <paramref name="Type"/> is the type's own node when the change map has one; it is the
/// group's heading instead of a card of its own.
/// </summary>
public sealed record LooseGroup(string Key, string Title, string Project, FlowNode? Type, IReadOnlyList<FlowNode> Members)
{
    public IEnumerable<FlowNode> Nodes => Type is null ? Members : Members.Prepend(Type);
}

/// <summary>
/// A change map as it is shown: the connected flow to draw, the members nothing connects to (listed, not drawn), and what each card says
/// about tests. <paramref name="HiddenTests"/> and <paramref name="HiddenContext"/> count what the focused view leaves out.
/// </summary>
public sealed record MapView(
    ChangeMap Graph,
    IReadOnlyList<LooseGroup> Loose,
    IReadOnlyDictionary<string, CardSignal> Signals,
    IReadOnlyList<FlowNode> Tests,
    int HiddenTests,
    int HiddenContext)
{
    public int Hidden => HiddenTests + HiddenContext;

    public int Shown => Graph.Nodes.Count + Loose.Sum(g => g.Nodes.Count());
}

/// <summary>Shapes a change map for the page: focus (or everything, tests folded), interface hops collapsed, unconnected members set aside. Pure.</summary>
public static class ChangeMapView
{
    public static MapView Build(ChangeMap full, bool showAll)
    {
        var focused = ChangeMapFocus.Focus(full);
        var grouped = ChangeMapFocus.GroupTests(full);
        var (graph, loose) = SplitLoose(CollapseInterfaces(showAll ? grouped.Map : focused.Map));
        return new MapView(graph, loose, Signals(full), grouped.Tests, focused.HiddenTests, focused.HiddenContext);
    }

    /// <summary>
    /// How many tests reach each member, through calls and interface implementations that exist on the head. A changed method or constructor
    /// that none reaches is flagged, unless some of its callers, or of the interface member it implements, were not walked (then a test may
    /// be among them).
    /// </summary>
    public static IReadOnlyDictionary<string, CardSignal> Signals(ChangeMap map)
    {
        var next = map.Edges.Where(e => e.Change != ChangeKind.Removed).ToLookup(e => e.FromKey, e => e.ToKey, StringComparer.Ordinal);
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var test in map.Nodes.Where(n => n.Change != ChangeKind.Removed && ChangeMapFocus.IsTest(n.Current)))
        {
            var seen = new HashSet<string>(StringComparer.Ordinal) { test.Key };
            var queue = new Queue<string>();
            queue.Enqueue(test.Key);
            while (queue.Count > 0)
            {
                foreach (var key in next[queue.Dequeue()])
                {
                    if (!seen.Add(key)) continue;
                    queue.Enqueue(key);
                    counts[key] = counts.GetValueOrDefault(key) + 1;
                }
            }
        }

        var interfaceMembers = map.Edges.Where(e => e.Kind == ReferenceKind.ImplementedBy).Select(e => e.FromKey).ToHashSet(StringComparer.Ordinal);
        var unwalked = map.HiddenCallers.Keys
            .Concat(map.Edges.Where(e => e.Kind == ReferenceKind.ImplementedBy && map.HiddenCallers.ContainsKey(e.FromKey)).Select(e => e.ToKey))
            .ToHashSet(StringComparer.Ordinal);
        var signals = new Dictionary<string, CardSignal>(StringComparer.Ordinal);
        foreach (var node in map.Nodes.Where(n => !ChangeMapFocus.IsTest(n.Current)))
        {
            var tests = counts.GetValueOrDefault(node.Key);
            var changed = node.Change is ChangeKind.Added or ChangeKind.Modified;
            var callable = node.Current.Kind is DeclarationKind.Method or DeclarationKind.Constructor;
            var none = tests == 0 && changed && callable && !interfaceMembers.Contains(node.Key) && !unwalked.Contains(node.Key);
            if (tests > 0 || none) signals[node.Key] = new CardSignal(tests, none);
        }

        return signals;
    }

    /// <summary>
    /// Folds an interface member into its implementation when the map has exactly one, so a call through an interface is one step, not two
    /// cards with the same name. Callers of the interface member call the implementation's card, which remembers the member in
    /// <see cref="FlowNode.Via"/>. A changed interface member over an unchanged implementation stays its own card: the change is the contract.
    /// </summary>
    public static ChangeMap CollapseInterfaces(ChangeMap map)
    {
        var byKey = map.Nodes.ToDictionary(n => n.Key, StringComparer.Ordinal);
        var implementations = map.Edges
            .Where(e => e.Kind == ReferenceKind.ImplementedBy && e.FromKey != e.ToKey && byKey.ContainsKey(e.FromKey) && byKey.ContainsKey(e.ToKey))
            .ToArray();
        var perMember = implementations.ToLookup(e => e.FromKey, StringComparer.Ordinal);
        var perImplementation = implementations.ToLookup(e => e.ToKey, StringComparer.Ordinal);

        // Interface member -> the implementation that stands for it.
        var folded = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var edge in implementations)
        {
            if (perMember[edge.FromKey].Count() != 1 || perImplementation[edge.ToKey].Count() != 1) continue;
            if (perImplementation[edge.FromKey].Any() || perMember[edge.ToKey].Any()) continue;
            if (byKey[edge.FromKey].Change != ChangeKind.Unchanged && byKey[edge.ToKey].Change == ChangeKind.Unchanged) continue;
            folded[edge.FromKey] = edge.ToKey;
        }

        if (folded.Count == 0) return map;

        var members = folded.ToDictionary(p => p.Value, p => byKey[p.Key], StringComparer.Ordinal);
        var nodes = map.Nodes.Where(n => !folded.ContainsKey(n.Key)).Select(n => members.TryGetValue(n.Key, out var member)
            ? n with
            {
                Via = member.Current,
                AddedLines = n.AddedLines + member.AddedLines,
                RemovedLines = n.RemovedLines + member.RemovedLines,
                SignatureChanged = n.SignatureChanged || member.SignatureChanged,
            }
            : n).ToArray();

        string Target(string key) => folded.GetValueOrDefault(key, key);
        var edges = new Dictionary<(string, string, ReferenceKind), FlowEdge>();
        foreach (var edge in map.Edges)
        {
            var moved = edge with { FromKey = Target(edge.FromKey), ToKey = Target(edge.ToKey) };
            if (moved.FromKey == moved.ToKey) continue;
            var key = (moved.FromKey, moved.ToKey, moved.Kind);

            // A caller that reaches the card both directly and through the interface keeps one line; a changed call wins.
            if (!edges.TryGetValue(key, out var known) || (known.Change == ChangeKind.Unchanged && moved.Change != ChangeKind.Unchanged)) edges[key] = moved;
        }

        var hidden = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (key, count) in map.HiddenCallers) hidden[Target(key)] = hidden.GetValueOrDefault(Target(key)) + count;

        return map with
        {
            Nodes = nodes,
            Edges = edges.Values.OrderBy(e => e.FromKey, StringComparer.Ordinal).ThenBy(e => e.ToKey, StringComparer.Ordinal).ToArray(),
            HiddenCallers = hidden,
        };
    }

    /// <summary>
    /// Takes the members no call connects to out of the drawing and groups them by their type, in the map's order. Entry points stay in the
    /// drawing. A type's own node is never a card: it heads its group here, and is dropped when its members are all in the drawing.
    /// </summary>
    public static (ChangeMap Graph, IReadOnlyList<LooseGroup> Loose) SplitLoose(ChangeMap map)
    {
        var keys = map.Nodes.Select(n => n.Key).ToHashSet(StringComparer.Ordinal);
        var connected = map.Edges.Where(e => e.FromKey != e.ToKey && keys.Contains(e.FromKey) && keys.Contains(e.ToKey))
            .SelectMany(e => new[] { e.FromKey, e.ToKey }).ToHashSet(StringComparer.Ordinal);
        var loose = map.Nodes.Where(n => !connected.Contains(n.Key) && !n.IsEntry).ToArray();
        if (loose.Length == 0) return (map, Array.Empty<LooseGroup>());

        var looseKeys = loose.Select(n => n.Key).ToHashSet(StringComparer.Ordinal);
        var drawnTypes = map.Nodes.Where(n => !looseKeys.Contains(n.Key) && IsMember(n)).Select(n => n.Current.Container).ToHashSet(StringComparer.Ordinal);

        var order = new List<string>();
        var types = new Dictionary<string, FlowNode>(StringComparer.Ordinal);
        var members = new Dictionary<string, List<FlowNode>>(StringComparer.Ordinal);
        foreach (var node in loose)
        {
            var type = IsMember(node) ? node.Current.Container : TypeName(node.Current);
            if (!members.ContainsKey(type))
            {
                members[type] = new List<FlowNode>();
                order.Add(type);
            }

            if (IsMember(node)) members[type].Add(node);
            else types.TryAdd(type, node);
        }

        var groups = new List<LooseGroup>();
        foreach (var type in order)
        {
            var heading = types.GetValueOrDefault(type);
            if (members[type].Count == 0 && drawnTypes.Contains(type)) continue;
            var first = heading ?? members[type][0];
            var dot = type.LastIndexOf('.');
            groups.Add(new LooseGroup(type, dot < 0 ? type : type[(dot + 1)..], first.Current.Project, heading, members[type]));
        }

        var graph = map with
        {
            Nodes = map.Nodes.Where(n => !looseKeys.Contains(n.Key)).ToArray(),
            HiddenCallers = map.HiddenCallers.Where(h => !looseKeys.Contains(h.Key)).ToDictionary(h => h.Key, h => h.Value, StringComparer.Ordinal),
        };
        return (graph, groups);
    }

    private static bool IsMember(FlowNode node) => node.Current.Kind is DeclarationKind.Method or DeclarationKind.Constructor or DeclarationKind.Property;

    private static string TypeName(Declaration type) => type.Container.Length == 0 ? type.Name : type.Container + "." + type.Name;
}
