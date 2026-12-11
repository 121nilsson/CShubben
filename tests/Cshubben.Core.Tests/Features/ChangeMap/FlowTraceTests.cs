using Cshubben.Core.Features.ChangeMap;
using Xunit;

namespace Cshubben.Core.Tests.ChangeMaps;

public class FlowTraceTests
{
    private static FlowEdge E(string from, string to) => new(from, to, ReferenceKind.Calls, Dispatch.Direct, ChangeKind.Unchanged, null, null);

    // entry -> service -> store -> disk, other -> service, service -> log, lonely -> island
    private static readonly FlowEdge[] Edges =
    {
        E("entry", "service"), E("service", "store"), E("store", "disk"), E("other", "service"), E("service", "log"), E("lonely", "island"),
    };

    [Fact]
    public void A_card_lights_the_whole_way_in_and_everything_it_reaches()
    {
        var path = FlowTrace.Node(Edges, "store");

        Assert.Equal(new[] { "disk", "entry", "other", "service", "store" }, path.Nodes.Order().ToArray());
        Assert.Equal(new[] { 0, 1, 2, 3 }, path.Edges.Order().ToArray());
        Assert.Equal(new[] { 1, 2 }, path.Direct.Order().ToArray());
    }

    [Fact]
    public void A_sibling_callee_and_another_flow_stay_dark()
    {
        var path = FlowTrace.Node(Edges, "store");

        Assert.DoesNotContain("log", path.Nodes);
        Assert.DoesNotContain("island", path.Nodes);
        Assert.DoesNotContain(4, path.Edges);
    }

    [Fact]
    public void A_call_lights_what_leads_to_its_caller_and_what_its_target_reaches()
    {
        var path = FlowTrace.Edge(Edges, 1);

        Assert.Equal(new[] { "disk", "entry", "other", "service", "store" }, path.Nodes.Order().ToArray());
        Assert.Equal(new[] { 0, 1, 2, 3 }, path.Edges.Order().ToArray());
        Assert.Equal(new[] { 1 }, path.Direct.ToArray());
    }

    [Fact]
    public void A_cycle_ends()
    {
        var path = FlowTrace.Node(new[] { E("a", "b"), E("b", "a"), E("b", "c") }, "a");

        Assert.Equal(new[] { "a", "b", "c" }, path.Nodes.Order().ToArray());
        Assert.Equal(new[] { 0, 1, 2 }, path.Edges.Order().ToArray());
    }
}
