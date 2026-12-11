using Cshubben.Core.Features.ChangeMap;
using Xunit;

namespace Cshubben.Core.Tests.ChangeMaps;

public class ReadingOrderTests
{
    [Fact]
    public void The_demo_is_read_from_the_entry_point_inward_and_then_the_unconnected_members()
    {
        var view = ChangeMapView.Build(ChangeMapDemo.Map(), showAll: false);
        var layout = GraphLayout.Layout(view.Graph);
        var names = view.Graph.Nodes.Concat(view.Loose.SelectMany(g => g.Nodes)).ToDictionary(n => n.Key, n => n.Current.Name);

        var order = ReadingOrder.Of(layout, view.Loose).Select(k => names[k]).ToArray();

        // Consume and Write are unchanged: context, not stops. The options type is the heading of its members.
        Assert.Equal(new[] { "Update", "UpdateAsync", "PublishChangedAsync", "Topic", "MaxPublishRetries" }, order);
    }

    [Fact]
    public void Stepping_stays_at_the_ends_and_starts_from_the_right_end_when_nothing_is_selected()
    {
        var order = new[] { "a", "b", "c" };

        Assert.Equal("b", ReadingOrder.Step(order, "a", 1));
        Assert.Equal("c", ReadingOrder.Step(order, "c", 1));
        Assert.Equal("a", ReadingOrder.Step(order, "a", -1));
        Assert.Equal("a", ReadingOrder.Step(order, null, 1));
        Assert.Equal("c", ReadingOrder.Step(order, "elsewhere", -1));
        Assert.Null(ReadingOrder.Step(Array.Empty<string>(), "a", 1));
    }
}
