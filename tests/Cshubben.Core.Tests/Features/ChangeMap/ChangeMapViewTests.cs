using Cshubben.Core.Features.ChangeMap;
using Xunit;

namespace Cshubben.Core.Tests.ChangeMaps;

public class ChangeMapViewTests
{
    private const string TestProject = "tests/App.Tests/App.Tests.csproj";

    private static FlowNode Node(
        string name, ChangeKind change = ChangeKind.Unchanged, string type = "Ns.T", DeclarationKind kind = DeclarationKind.Method, bool entry = false,
        string project = "src/App/App.csproj", int added = 0, int removed = 0)
    {
        var d = new Declaration("p|" + type + "." + name, kind, name, type, project, name + "()", "public", "src/App/T.cs", new LineSpan(1, 2),
            entry ? new EntryPoint(EntryKind.HttpEndpoint, "GET", "/" + name) : null);
        return new FlowNode(d.Id, change == ChangeKind.Added ? null : d, change == ChangeKind.Removed ? null : d, change, false, added, removed);
    }

    private static FlowEdge Call(FlowNode from, FlowNode to, ChangeKind change = ChangeKind.Unchanged) =>
        new(from.Key, to.Key, ReferenceKind.Calls, Dispatch.Direct, change, null, null);

    private static FlowEdge Implements(FlowNode member, FlowNode implementation) =>
        new(member.Key, implementation.Key, ReferenceKind.ImplementedBy, Dispatch.Interface, ChangeKind.Unchanged, null, null);

    private static ChangeMap Map(FlowNode[] nodes, FlowEdge[] edges, Dictionary<string, int>? hidden = null) =>
        new(new ChangeRange("a", "b", ChangeRangeKind.MergeBase), nodes, edges, hidden ?? new Dictionary<string, int>(), AnalysisCoverage.Empty);

    [Fact]
    public void An_interface_member_with_one_implementation_becomes_one_card()
    {
        var caller = Node("Caller", entry: true);
        var member = Node("Run", ChangeKind.Added, type: "Ns.IService", added: 1);
        var implementation = Node("Run", ChangeKind.Added, type: "Ns.Service", added: 20);
        var callee = Node("Save", type: "Ns.Store");
        var map = Map(
            new[] { caller, member, implementation, callee },
            new[] { Call(caller, member, ChangeKind.Added), Implements(member, implementation), Call(implementation, callee, ChangeKind.Added) },
            new Dictionary<string, int> { [member.Key] = 2 });

        var collapsed = ChangeMapView.CollapseInterfaces(map);

        Assert.DoesNotContain(collapsed.Nodes, n => n.Key == member.Key);
        var card = Assert.Single(collapsed.Nodes, n => n.Key == implementation.Key);
        Assert.Equal("Ns.IService", card.Via?.Container);
        Assert.Equal(21, card.AddedLines);
        Assert.Equal(new[] { (caller.Key, implementation.Key), (implementation.Key, callee.Key) }.Order().ToArray(), collapsed.Edges.Select(e => (e.FromKey, e.ToKey)).Order().ToArray());
        Assert.All(collapsed.Edges, e => Assert.Equal(ReferenceKind.Calls, e.Kind));
        Assert.Equal(ChangeKind.Added, collapsed.Edges.Single(e => e.FromKey == caller.Key).Change);
        Assert.Equal(2, collapsed.HiddenCallers[implementation.Key]);
    }

    [Fact]
    public void An_interface_member_stays_when_it_has_two_implementations_or_is_the_only_change()
    {
        var member = Node("Run", type: "Ns.IService");
        var first = Node("Run", ChangeKind.Modified, type: "Ns.First");
        var second = Node("Run", type: "Ns.Second");
        var two = Map(new[] { member, first, second }, new[] { Implements(member, first), Implements(member, second) });

        Assert.Same(two, ChangeMapView.CollapseInterfaces(two));

        var changedContract = Node("Run", ChangeKind.Modified, type: "Ns.IService");
        var contract = Map(new[] { changedContract, second }, new[] { Implements(changedContract, second) });

        Assert.Same(contract, ChangeMapView.CollapseInterfaces(contract));
    }

    [Fact]
    public void A_caller_that_reaches_the_card_both_ways_keeps_one_call_and_the_changed_one_wins()
    {
        var caller = Node("Caller");
        var member = Node("Run", type: "Ns.IService");
        var implementation = Node("Run", ChangeKind.Modified, type: "Ns.Service");
        var map = Map(new[] { caller, member, implementation },
            new[] { Call(caller, implementation), Call(caller, member, ChangeKind.Added), Implements(member, implementation) });

        var edge = Assert.Single(ChangeMapView.CollapseInterfaces(map).Edges);

        Assert.Equal(ChangeKind.Added, edge.Change);
    }

    [Fact]
    public void Unconnected_members_leave_the_drawing_grouped_by_type_and_entry_points_stay()
    {
        var endpoint = Node("Get", ChangeKind.Modified, type: "Ns.Controller", entry: true);
        var loneEndpoint = Node("Ping", ChangeKind.Added, type: "Ns.Controller", entry: true);
        var service = Node("Load", ChangeKind.Modified, type: "Ns.Service");
        var serviceType = Node("Service", ChangeKind.Added, type: "Ns", kind: DeclarationKind.Class);
        var optionsType = Node("Options", ChangeKind.Added, type: "Ns", kind: DeclarationKind.Class);
        var name = Node("Name", ChangeKind.Added, type: "Ns.Options", kind: DeclarationKind.Property);
        var size = Node("Size", ChangeKind.Added, type: "Ns.Options", kind: DeclarationKind.Property);
        var helper = Node("Format", ChangeKind.Added, type: "Ns.Helper");
        var marker = Node("Marker", ChangeKind.Added, type: "Ns", kind: DeclarationKind.Interface);
        var map = Map(new[] { endpoint, loneEndpoint, service, serviceType, optionsType, name, size, helper, marker }, new[] { Call(endpoint, service) });

        var (graph, loose) = ChangeMapView.SplitLoose(map);

        Assert.Equal(new[] { "Get", "Load", "Ping" }, graph.Nodes.Select(n => n.Current.Name).Order().ToArray());
        Assert.Equal(new[] { "Options", "Helper", "Marker" }, loose.Select(g => g.Title).ToArray());
        Assert.Same(optionsType, loose[0].Type);
        Assert.Equal(new[] { "Name", "Size" }, loose[0].Members.Select(m => m.Current.Name).ToArray());
        Assert.Null(loose[1].Type);
        Assert.Same(marker, loose[2].Type);
        Assert.Empty(loose[2].Members);
    }

    [Fact]
    public void A_map_where_every_member_is_connected_is_returned_as_it_is()
    {
        var a = Node("A", entry: true);
        var b = Node("B", ChangeKind.Modified);
        var map = Map(new[] { a, b }, new[] { Call(a, b) });

        var (graph, loose) = ChangeMapView.SplitLoose(map);

        Assert.Same(map, graph);
        Assert.Empty(loose);
    }

    [Fact]
    public void Tests_are_counted_through_calls_and_interfaces_and_a_changed_method_without_any_is_flagged()
    {
        var member = Node("Run", type: "Ns.IService");
        var implementation = Node("Run", ChangeKind.Modified, type: "Ns.Service");
        var store = Node("Save", ChangeKind.Modified, type: "Ns.Store");
        var untested = Node("Purge", ChangeKind.Added, type: "Ns.Store");
        var unchanged = Node("Read", type: "Ns.Store");
        var property = Node("Count", ChangeKind.Added, type: "Ns.Store", kind: DeclarationKind.Property);
        var manyCallers = Node("Log", ChangeKind.Modified, type: "Ns.Log");
        var first = Node("Runs", project: TestProject, type: "Ns.ServiceTests");
        var second = Node("Saves", ChangeKind.Added, project: TestProject, type: "Ns.StoreTests");
        var dropped = Node("Purges", project: TestProject, type: "Ns.StoreTests");
        var map = Map(
            new[] { member, implementation, store, untested, unchanged, property, manyCallers, first, second, dropped },
            new[]
            {
                Call(first, member), Implements(member, implementation), Call(implementation, store), Call(second, store, ChangeKind.Added),
                Call(dropped, untested, ChangeKind.Removed),
            },
            new Dictionary<string, int> { [manyCallers.Key] = 4 });

        var signals = ChangeMapView.Signals(map);

        Assert.Equal(new CardSignal(1, false), signals[implementation.Key]);
        Assert.Equal(new CardSignal(2, false), signals[store.Key]);
        Assert.Equal(new CardSignal(0, true), signals[untested.Key]);
        Assert.False(signals.ContainsKey(unchanged.Key));
        Assert.False(signals.ContainsKey(property.Key));
        Assert.False(signals.ContainsKey(manyCallers.Key));
        Assert.False(signals.ContainsKey(first.Key));
    }

    [Fact]
    public void The_demo_draws_the_service_once_with_its_interface_and_both_entry_points_call_it()
    {
        var view = ChangeMapView.Build(ChangeMapDemo.Map(), showAll: false);

        var service = Assert.Single(view.Graph.Nodes, n => n.Current.Name == "UpdateAsync");
        Assert.Equal("IBinderService", service.Via?.ShortContainer);

        // Two callers of the interface member were not walked, so "no test" is not claimed for its implementation.
        Assert.False(view.Signals.ContainsKey(service.Key));
        Assert.True(service.SignatureChanged);
        Assert.Equal(2, view.Graph.Edges.Count(e => e.ToKey == service.Key));
        var options = Assert.Single(view.Loose);
        Assert.Equal("AuditOptions", options.Title);
        Assert.NotNull(options.Type);
        Assert.Equal(new[] { "Topic", "MaxPublishRetries" }, options.Members.Select(m => m.Current.Name).ToArray());
        Assert.Equal(view.Graph.Nodes.Count + 3, view.Shown);
    }

    [Fact]
    public void Diff_lines_are_counted_per_side_without_the_stand_in_lines()
    {
        var file = Assert.Single(ChangedLines.Parse(
            "diff --git a/src/A.cs b/src/A.cs\n--- a/src/A.cs\n+++ b/src/A.cs\n@@ -10,2 +10,5 @@\n@@ -20,0 +24,3 @@\n@@ -30,4 +36,0 @@\n"));

        Assert.Equal(8, file.Count(Side.Head, new LineSpan(1, 100)));
        Assert.Equal(6, file.Count(Side.Base, new LineSpan(1, 100)));
        Assert.Equal(3, file.Count(Side.Head, new LineSpan(13, 24)));
        Assert.Equal(0, file.Count(Side.Head, new LineSpan(30, 40)));
    }
}
