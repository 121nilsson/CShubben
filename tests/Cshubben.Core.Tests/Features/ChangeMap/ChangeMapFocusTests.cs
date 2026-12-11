using Cshubben.Core.Features.ChangeMap;
using Xunit;

namespace Cshubben.Core.Tests.ChangeMaps;

public class ChangeMapFocusTests
{
    private static FlowNode Node(string name, ChangeKind change = ChangeKind.Unchanged, bool entry = false, string project = "src/App/App.csproj")
    {
        var d = new Declaration("p|M:" + name, DeclarationKind.Method, name, "Ns.T", project, name + "()", "public", "src/App/T.cs", new LineSpan(1, 2),
            entry ? new EntryPoint(EntryKind.HttpEndpoint, "GET", "/" + name) : null);
        return new FlowNode(d.Id, change == ChangeKind.Added ? null : d, change == ChangeKind.Removed ? null : d, change, false);
    }

    private static FlowEdge Call(FlowNode from, FlowNode to, ChangeKind change = ChangeKind.Unchanged) =>
        new(from.Key, to.Key, ReferenceKind.Calls, Dispatch.Direct, change, null, null);

    private static ChangeMap Map(FlowNode[] nodes, FlowEdge[] edges) =>
        new(new ChangeRange("a", "b", ChangeRangeKind.MergeBase), nodes, edges, new Dictionary<string, int>(), AnalysisCoverage.Empty);

    private static string[] Names(FocusedMap focused) => focused.Map.Nodes.Select(n => n.Current.Name).Order().ToArray();

    [Fact]
    public void Keeps_the_path_from_the_endpoint_and_the_changed_calls_and_drops_unchanged_context()
    {
        var endpoint = Node("Endpoint", entry: true);
        var service = Node("Service");
        var changed = Node("Changed", ChangeKind.Modified);
        var sameCallee = Node("SameCallee");
        var newCallee = Node("NewCallee");
        var deadEndCaller = Node("DeadEndCaller");
        var map = Map(
            new[] { endpoint, service, changed, sameCallee, newCallee, deadEndCaller },
            new[] { Call(endpoint, service), Call(service, changed), Call(changed, sameCallee), Call(changed, newCallee, ChangeKind.Added), Call(deadEndCaller, changed) });

        var focused = ChangeMapFocus.Focus(map);

        Assert.Equal(new[] { "Changed", "Endpoint", "NewCallee", "Service" }, Names(focused));
        Assert.Equal(2, focused.HiddenContext);
        Assert.All(focused.Map.Edges, e => Assert.Contains(focused.Map.Nodes, n => n.Key == e.ToKey));
    }

    [Fact]
    public void Hides_tests_and_counts_them()
    {
        var endpoint = Node("Endpoint", entry: true);
        var changed = Node("Changed", ChangeKind.Modified);
        var test = Node("Changed_works", ChangeKind.Added, project: "tests/App.Tests/App.Tests.csproj");
        var map = Map(new[] { endpoint, changed, test }, new[] { Call(endpoint, changed), Call(test, changed, ChangeKind.Added) });

        var focused = ChangeMapFocus.Focus(map);

        Assert.Equal(new[] { "Changed", "Endpoint" }, Names(focused));
        Assert.Equal(1, focused.HiddenTests);
        Assert.Equal(3, ChangeMapFocus.Focus(map, hideTests: false).Map.Nodes.Count);
    }

    [Fact]
    public void Grouping_folds_every_test_into_one_card_with_one_unchanged_call_per_target()
    {
        var endpoint = Node("Endpoint", entry: true);
        var changed = Node("Changed", ChangeKind.Modified);
        var helper = Node("Helper");
        var a = Node("A_works", ChangeKind.Added, project: "tests/App.Tests/App.Tests.csproj");
        var b = Node("B_works", project: "tests/App.Tests/App.Tests.csproj");
        var map = Map(new[] { endpoint, changed, helper, a, b },
            new[] { Call(endpoint, changed), Call(a, changed, ChangeKind.Added), Call(b, changed), Call(b, helper), Call(a, b) });

        var grouped = ChangeMapFocus.GroupTests(map);

        Assert.Equal(2, grouped.Tests.Count);
        var card = Assert.Single(grouped.Map.Nodes, n => n.Key == ChangeMapFocus.TestsKey);
        Assert.Equal("2 tests", card.Current.Name);
        Assert.Equal(new[] { "Changed", "Endpoint", "Helper" }, grouped.Map.Nodes.Where(n => n != card).Select(n => n.Current.Name).Order().ToArray());
        var fromTests = grouped.Map.Edges.Where(e => e.FromKey == ChangeMapFocus.TestsKey).ToArray();
        Assert.Equal(new[] { changed.Key, helper.Key }, fromTests.Select(e => e.ToKey).Order().ToArray());
        Assert.All(fromTests, e => Assert.Equal(ChangeKind.Unchanged, e.Change));
        var withoutTests = Map(new[] { endpoint, changed }, new[] { Call(endpoint, changed) });
        Assert.Same(withoutTests, ChangeMapFocus.GroupTests(withoutTests).Map);
    }

    [Fact]
    public void A_change_no_entry_point_reaches_keeps_its_direct_callers()
    {
        var caller = Node("Caller");
        var grandCaller = Node("GrandCaller");
        var changed = Node("Changed", ChangeKind.Modified);
        var map = Map(new[] { grandCaller, caller, changed }, new[] { Call(grandCaller, caller), Call(caller, changed) });

        Assert.Equal(new[] { "Caller", "Changed" }, Names(ChangeMapFocus.Focus(map)));
    }

    [Fact]
    public void The_demo_loses_only_unchanged_callees()
    {
        var focused = ChangeMapFocus.Focus(ChangeMapDemo.Map());

        Assert.DoesNotContain(focused.Map.Nodes, n => n.Current.Name == "SaveAsync");
        Assert.Contains(focused.Map.Nodes, n => n.Current.Name == "Write");
        Assert.Equal(2, focused.Map.AffectedEntries.Count());
    }

    [Theory]
    [InlineData("tests/Documents.Api.Tests/Documents.Api.Tests.csproj", true)]
    [InlineData("src/Documents.IntegrationTests/Documents.IntegrationTests.csproj", true)]
    [InlineData("src/Documents.Api/Documents.Api.csproj", false)]
    [InlineData("src/Contest/Contest.csproj", false)]
    public void Recognises_test_projects(string path, bool expected) => Assert.Equal(expected, ProjectScope.IsTestProject(path));
}
