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
