using Cshubben.Core.Features.ChangeMap;
using Xunit;

namespace Cshubben.Core.Tests.ChangeMaps;

public class GraphLayoutTests
{
    private static readonly ChangeMap Demo = ChangeMapDemo.Map();

    [Fact]
    public void Callers_sit_left_of_what_they_call()
    {
        var layout = GraphLayout.Layout(Demo);
        var x = layout.Nodes.ToDictionary(n => n.Node.Key, n => n.X);

        foreach (var edge in Demo.Edges) Assert.True(x[edge.FromKey] < x[edge.ToKey], edge.FromKey + " → " + edge.ToKey);
    }

    [Fact]
    public void Entry_points_are_in_the_first_column()
    {
        var layout = GraphLayout.Layout(Demo);

        Assert.All(layout.Nodes.Where(n => n.Node.IsEntry), n => Assert.Equal(0, n.Layer));
    }

    [Fact]
    public void Cards_never_overlap_and_fit_the_canvas()
    {
        var layout = GraphLayout.Layout(Demo);

        foreach (var a in layout.Nodes)
        {
            Assert.True(a.X >= 0 && a.Y >= 0 && a.X + a.Width <= layout.Width && a.Y + a.Height <= layout.Height);
            foreach (var b in layout.Nodes.Where(b => !ReferenceEquals(a, b)))
                Assert.False(a.X < b.X + b.Width && b.X < a.X + a.Width && a.Y < b.Y + b.Height && b.Y < a.Y + a.Height, a.Node.Key + " overlaps " + b.Node.Key);
        }
    }

    [Fact]
    public void Same_map_same_drawing()
    {
        var first = GraphLayout.Layout(Demo);
        var second = GraphLayout.Layout(ChangeMapDemo.Map());

        Assert.Equal(first.Nodes.Select(n => (n.Node.Key, n.X, n.Y)), second.Nodes.Select(n => (n.Node.Key, n.X, n.Y)));
        Assert.Equal(first.Edges.Select(e => e.Curve), second.Edges.Select(e => e.Curve), new FigureComparer());
    }

    [Fact]
    public void A_cycle_still_gets_a_layout()
    {
        var a = Demo.Nodes[0];
        var b = Demo.Nodes[2];
        var map = Demo with
        {
            Nodes = new[] { a, b },
            Edges = new[]
            {
                new FlowEdge(a.Key, b.Key, ReferenceKind.Calls, Dispatch.Direct, ChangeKind.Unchanged, null, null),
                new FlowEdge(b.Key, a.Key, ReferenceKind.Calls, Dispatch.Direct, ChangeKind.Added, null, null),
            },
        };

        var layout = GraphLayout.Layout(map);

        Assert.Equal(2, layout.Nodes.Count);
        Assert.Equal(2, layout.Edges.Count);
        Assert.NotEqual(layout.Nodes[0].Layer, layout.Nodes[1].Layer);
    }

    [Fact]
    public void Separate_flows_get_their_own_rows_and_the_entry_point_flow_comes_first()
    {
        static FlowNode N(string name, ChangeKind change = ChangeKind.Unchanged, bool entry = false)
        {
            var d = new Declaration("p|" + name, DeclarationKind.Method, name, "Ns.T", "src/App/App.csproj", name + "()", "public", "src/App/T.cs", new LineSpan(1, 2),
                entry ? new EntryPoint(EntryKind.MessageConsumer, "", name) : null);
            return new FlowNode(d.Id, d, d, change, false);
        }

        static FlowEdge E(FlowNode from, FlowNode to) => new(from.Key, to.Key, ReferenceKind.Calls, Dispatch.Direct, ChangeKind.Unchanged, null, null);

        // Wiring comes first in the map, as it does by file order; the consumer's chain is the story.
        var startup = N("ConfigureServices");
        var register = N("Register", ChangeKind.Modified);
        var add = N("AddServices", ChangeKind.Modified);
        var consume = N("Consume", ChangeKind.Added, entry: true);
        var offboard = N("Offboard", ChangeKind.Added);
        var delete = N("Delete", ChangeKind.Added);
        var map = Demo with
        {
            Nodes = new[] { startup, register, add, consume, offboard, delete },
            Edges = new[] { E(startup, register), E(startup, add), E(consume, offboard), E(offboard, delete) },
            HiddenCallers = new Dictionary<string, int>(),
        };

        var layout = GraphLayout.Layout(map);
        var placed = layout.Nodes.ToDictionary(n => n.Node.Current.Name);

        Assert.Equal(placed["Consume"].Y, placed["Offboard"].Y);
        Assert.Equal(placed["Consume"].Y, placed["Delete"].Y);
        Assert.Equal(new[] { 0, 1, 2 }, new[] { placed["Consume"].Layer, placed["Offboard"].Layer, placed["Delete"].Layer });
        Assert.True(placed["Consume"].Y < placed["ConfigureServices"].Y);
        Assert.All(new[] { "ConfigureServices", "Register", "AddServices" }, name => Assert.True(placed[name].Y > placed["Delete"].Y));
        Assert.Equal(placed["ConfigureServices"].Y, placed["Register"].Y);
        Assert.True(placed["AddServices"].Y > placed["Register"].Y);
    }

    [Fact]
    public void A_card_sits_level_with_its_caller_when_the_row_is_free()
    {
        static FlowNode N(string name, bool entry = false)
        {
            var d = new Declaration("p|" + name, DeclarationKind.Method, name, "Ns.T", "src/App/App.csproj", name + "()", "public", "src/App/T.cs", new LineSpan(1, 2),
                entry ? new EntryPoint(EntryKind.HttpEndpoint, "GET", "/" + name) : null);
            return new FlowNode(d.Id, d, d, ChangeKind.Modified, false);
        }

        static FlowEdge E(FlowNode from, FlowNode to) => new(from.Key, to.Key, ReferenceKind.Calls, Dispatch.Direct, ChangeKind.Unchanged, null, null);

        var a = N("A", entry: true);
        var b = N("B", entry: true);
        var shared = N("Shared");
        var onlyB = N("OnlyB");
        var map = Demo with
        {
            Nodes = new[] { a, b, shared, onlyB },
            Edges = new[] { E(a, shared), E(b, shared), E(b, onlyB) },
            HiddenCallers = new Dictionary<string, int>(),
        };

        var placed = GraphLayout.Layout(map).Nodes.ToDictionary(n => n.Node.Current.Name);

        Assert.Equal(placed["A"].Y, placed["Shared"].Y);
        Assert.Equal(placed["B"].Y, placed["OnlyB"].Y);
    }

    [Fact]
    public void Hidden_callers_are_carried_to_the_card()
    {
        var layout = GraphLayout.Layout(Demo);

        Assert.Equal(2, Assert.Single(layout.Nodes, n => n.Node.SignatureChanged && n.Node.Current.Container.EndsWith("IBinderService", StringComparison.Ordinal)).HiddenCallers);
    }

    [Fact]
    public void Every_demo_call_site_points_at_the_call()
    {
        var keys = Demo.Nodes.ToDictionary(n => n.Key);
        foreach (var edge in Demo.Edges.Where(e => e.Kind == ReferenceKind.Calls))
        {
            foreach (var site in new[] { edge.BaseSite, edge.HeadSite }.OfType<CodeLocation>())
            {
                var text = ChangeMapDemo.SourceText(site.Side, site.File);
                Assert.NotNull(text);
                var line = Assert.Single(SourceSlice.Around(text, site.Line), l => l.IsTarget);
                Assert.Contains(keys[edge.ToKey].Current.Name, line.Text, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void A_source_slice_keeps_numbers_and_drops_the_common_indent()
    {
        var slice = SourceSlice.Around("a\n    b\n        c\n    d\n", 3, before: 1, after: 1);

        Assert.Equal(new[] { 2, 3, 4 }, slice.Select(l => l.Number));
        Assert.Equal(new[] { "b", "    c", "d" }, slice.Select(l => l.Text));
        Assert.True(slice[1].IsTarget);
        Assert.Empty(SourceSlice.Around("a", 5));
    }

    private sealed class FigureComparer : IEqualityComparer<Cshubben.Core.Shared.SvgFigure>
    {
        public bool Equals(Cshubben.Core.Shared.SvgFigure? x, Cshubben.Core.Shared.SvgFigure? y) =>
            x is not null && y is not null && x.Start == y.Start && x.Segments.SequenceEqual(y.Segments);

        public int GetHashCode(Cshubben.Core.Shared.SvgFigure obj) => obj.Start.GetHashCode();
    }
}
