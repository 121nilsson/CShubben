using Cshubben.Core.Shared;

namespace Cshubben.Core.Features.ChangeMap;

/// <summary>A node card with its place on the canvas.</summary>
public sealed record PlacedNode(FlowNode Node, int Layer, double X, double Y, double Width, double Height, int HiddenCallers);

/// <summary>An edge as drawable figures: the curve and its arrow head, plus a point in the middle for a hit target.</summary>
public sealed record PlacedEdge(FlowEdge Edge, SvgFigure Curve, SvgFigure Arrow, SvgPoint Middle);

public sealed record FlowLayout(double Width, double Height, IReadOnlyList<PlacedNode> Nodes, IReadOnlyList<PlacedEdge> Edges)
{
    public static FlowLayout Empty { get; } = new(0, 0, Array.Empty<PlacedNode>(), Array.Empty<PlacedEdge>());
}

/// <summary>Sizes of the drawing, in device-independent pixels.</summary>
public sealed record LayoutMetrics(double NodeWidth = 272, double NodeHeight = 76, double ColumnGap = 104, double RowGap = 24, double Margin = 24, double Arrow = 7);

/// <summary>
/// Lays the flow out left to right: callers before callees, one column per call depth (longest path from the entry points, cycles broken),
/// rows ordered by where their callers sit so edges cross less. Deterministic for the same map. Pure.
/// </summary>
public static class GraphLayout
{
    public static FlowLayout Layout(ChangeMap map, LayoutMetrics? metrics = null)
    {
        metrics ??= new LayoutMetrics();
        if (map.Nodes.Count == 0) return FlowLayout.Empty;

        var keys = map.Nodes.Select(n => n.Key).ToArray();
        var byKey = map.Nodes.ToDictionary(n => n.Key, StringComparer.Ordinal);
        var outgoing = keys.ToDictionary(k => k, _ => new List<string>(), StringComparer.Ordinal);
        var incoming = keys.ToDictionary(k => k, _ => new List<string>(), StringComparer.Ordinal);
        foreach (var edge in map.Edges.Where(e => byKey.ContainsKey(e.FromKey) && byKey.ContainsKey(e.ToKey) && e.FromKey != e.ToKey))
        {
            outgoing[edge.FromKey].Add(edge.ToKey);
            incoming[edge.ToKey].Add(edge.FromKey);
        }

        var backEdges = BackEdges(keys, outgoing, incoming);
        var layer = Layers(keys, incoming, backEdges);
        var columns = layer.GroupBy(p => p.Value).OrderBy(g => g.Key).Select(g => g.Select(p => p.Key).ToList()).ToList();
        Order(columns, incoming, backEdges);

        var nodes = new Dictionary<string, PlacedNode>(StringComparer.Ordinal);
        double height = 0;
        for (var c = 0; c < columns.Count; c++)
        {
            for (var r = 0; r < columns[c].Count; r++)
            {
                var key = columns[c][r];
                var x = metrics.Margin + c * (metrics.NodeWidth + metrics.ColumnGap);
                var y = metrics.Margin + r * (metrics.NodeHeight + metrics.RowGap);
                nodes[key] = new PlacedNode(byKey[key], c, x, y, metrics.NodeWidth, metrics.NodeHeight, map.HiddenCallers.GetValueOrDefault(key));
                height = Math.Max(height, y + metrics.NodeHeight);
            }
        }

        var edges = map.Edges
            .Where(e => nodes.ContainsKey(e.FromKey) && nodes.ContainsKey(e.ToKey) && e.FromKey != e.ToKey)
            .Select(e => Route(e, nodes[e.FromKey], nodes[e.ToKey], metrics))
            .ToArray();
        var width = metrics.Margin * 2 + columns.Count * metrics.NodeWidth + (columns.Count - 1) * metrics.ColumnGap;
        var backRoom = edges.Any(e => nodes[e.Edge.ToKey].Layer <= nodes[e.Edge.FromKey].Layer) ? 48 : 0;
        return new FlowLayout(width, height + metrics.Margin + backRoom, nodes.Values.OrderBy(n => n.Layer).ThenBy(n => n.Y).ToArray(), edges);
    }

    private static HashSet<(string, string)> BackEdges(string[] keys, Dictionary<string, List<string>> outgoing, Dictionary<string, List<string>> incoming)
    {
        var back = new HashSet<(string, string)>();
        var state = new Dictionary<string, int>(StringComparer.Ordinal);
        void Visit(string key)
        {
            state[key] = 1;
            foreach (var next in outgoing[key])
            {
                var s = state.GetValueOrDefault(next);
                if (s == 1) back.Add((key, next));
                else if (s == 0) Visit(next);
            }

            state[key] = 2;
        }

        foreach (var root in keys.Where(k => incoming[k].Count == 0).Concat(keys))
            if (state.GetValueOrDefault(root) == 0) Visit(root);
        return back;
    }

    private static Dictionary<string, int> Layers(string[] keys, Dictionary<string, List<string>> incoming, HashSet<(string, string)> back)
    {
        var layer = new Dictionary<string, int>(StringComparer.Ordinal);
        int Of(string key)
        {
            if (layer.TryGetValue(key, out var known)) return known;
            layer[key] = 0;
            var value = incoming[key].Where(from => !back.Contains((from, key))).Select(from => Of(from) + 1).DefaultIfEmpty(0).Max();
            return layer[key] = value;
        }

        foreach (var key in keys) Of(key);
        return layer;
    }

    private static void Order(List<List<string>> columns, Dictionary<string, List<string>> incoming, HashSet<(string, string)> back)
    {
        var row = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var column in columns)
        {
            var original = column.Select((k, i) => (k, i)).ToDictionary(p => p.k, p => p.i, StringComparer.Ordinal);
            column.Sort((a, b) =>
            {
                var byCenter = Center(a).CompareTo(Center(b));
                return byCenter != 0 ? byCenter : original[a].CompareTo(original[b]);
            });
            for (var i = 0; i < column.Count; i++) row[column[i]] = i;

            double Center(string key)
            {
                var parents = incoming[key].Where(p => !back.Contains((p, key)) && row.ContainsKey(p)).Select(p => row[p]).ToArray();
                return parents.Length == 0 ? original[key] : parents.Average();
            }
        }
    }

    private static PlacedEdge Route(FlowEdge edge, PlacedNode from, PlacedNode to, LayoutMetrics m)
    {
        SvgPoint start, end, c1, c2;
        SvgPoint[] arrow;
        if (to.Layer > from.Layer)
        {
            start = new SvgPoint(from.X + from.Width, from.Y + from.Height / 2);
            end = new SvgPoint(to.X - 2, to.Y + to.Height / 2);
            var bend = Math.Max(40, (end.X - start.X) / 2);
            c1 = new SvgPoint(start.X + bend, start.Y);
            c2 = new SvgPoint(end.X - bend, end.Y);
            arrow = new[] { new SvgPoint(end.X - m.Arrow * 1.4, end.Y - m.Arrow * 0.8), end, new SvgPoint(end.X - m.Arrow * 1.4, end.Y + m.Arrow * 0.8) };
        }
        else
        {
            // Back or same-column edge: leave from the bottom, loop under, come in from the bottom.
            start = new SvgPoint(from.X + from.Width / 2, from.Y + from.Height);
            end = new SvgPoint(to.X + to.Width / 2 + 12, to.Y + to.Height + 2);
            var drop = Math.Max(start.Y, end.Y) + 44;
            c1 = new SvgPoint(start.X, drop);
            c2 = new SvgPoint(end.X, drop);
            arrow = new[] { new SvgPoint(end.X - m.Arrow * 0.8, end.Y + m.Arrow * 1.4), end, new SvgPoint(end.X + m.Arrow * 0.8, end.Y + m.Arrow * 1.4) };
        }

        var curve = new SvgFigure(start, new[] { new SvgSegment(SvgSegmentKind.Cubic, end, c1, c2) }, Closed: false);
        var head = new SvgFigure(arrow[0], new[] { new SvgSegment(SvgSegmentKind.Line, arrow[1]), new SvgSegment(SvgSegmentKind.Line, arrow[2]) }, Closed: true);
        var middle = Bezier(start, c1, c2, end, 0.5);
        return new PlacedEdge(edge, curve, head, middle);
    }

    private static SvgPoint Bezier(SvgPoint p0, SvgPoint p1, SvgPoint p2, SvgPoint p3, double t)
    {
        var u = 1 - t;
        return new SvgPoint(
            u * u * u * p0.X + 3 * u * u * t * p1.X + 3 * u * t * t * p2.X + t * t * t * p3.X,
            u * u * u * p0.Y + 3 * u * u * t * p1.Y + 3 * u * t * t * p2.Y + t * t * t * p3.Y);
    }
}
