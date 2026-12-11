using Cshubben.Core.Features.ChangeMap;
using Xunit;

namespace Cshubben.Core.Tests.ChangeMaps;

/// <summary>
/// The test the change map has to pass to be worth drawing: an unchanged controller calls an unchanged service through an interface, the
/// pull request redirects one repository call, and main moves on independently. A reviewer must see the affected endpoint, the old and the
/// new call with their lines, and nothing from main.
/// </summary>
public sealed class ChangeMapAcceptanceTests : IDisposable
{
    private const string ServicePath = "Shop.App/OrderService.cs";
    private readonly GitFixture _repo = new();
    private readonly string _forkPoint;
    private readonly string _head;
    private readonly string _mainTip;

    public ChangeMapAcceptanceTests()
    {
        _repo.Write("Shop.Api/Shop.Api.csproj", """
            <Project Sdk="Microsoft.NET.Sdk.Web">
              <ItemGroup><ProjectReference Include="..\Shop.App\Shop.App.csproj" /></ItemGroup>
            </Project>
            """);
        _repo.Write("Shop.Api/OrdersController.cs", """
            using Shop.App;

            namespace Shop.Api;

            [ApiController]
            [Route("api/[controller]")]
            public class OrdersController : ControllerBase
            {
                private readonly IOrderService _orders;

                public OrdersController(IOrderService orders) => _orders = orders;

                [HttpPost]
                public void Create(Order order)
                {
                    _orders.Submit(order);
                }
            }
            """);
        _repo.Write("Shop.App/Shop.App.csproj", """<Project Sdk="Microsoft.NET.Sdk" />""");
        _repo.Write("Shop.App/Orders.cs", """
            namespace Shop.App;

            public class Order
            {
                public string Id { get; set; } = "";
            }

            public interface IOrderService
            {
                void Submit(Order order);
            }
            """);
        _repo.Write(ServicePath, Service("_legacy.Save(order);"));
        _repo.Write("Shop.App/Stores.cs", """
            namespace Shop.App;

            public class LegacyStore
            {
                public void Save(Order order) { }
            }

            public class Store
            {
                public void Save(Order order) { }

                public void Save(string id) { }
            }
            """);
        _forkPoint = _repo.Commit("Shop");

        _repo.Checkout("feature", create: true);
        _repo.Write(ServicePath, Service("_store.Save(order);"));
        _head = _repo.Commit("Save orders in the new store");

        _repo.Checkout("main");
        _repo.Write("Shop.Api/HealthController.cs", """
            using Shop.App;

            namespace Shop.Api;

            [ApiController]
            public class HealthController : ControllerBase
            {
                [HttpGet("/health")]
                public void Ping()
                {
                    new LegacyStore().Save(new Order());
                }
            }
            """);
        _mainTip = _repo.Commit("Health endpoint on main");
    }

    private static string Service(string call) => $$"""
        namespace Shop.App;

        public class OrderService : IOrderService
        {
            private readonly LegacyStore _legacy = new();
            private readonly Store _store = new();

            public void Submit(Order order)
            {
                {{call}}
            }
        }
        """;

    private ChangeMapBuilder Builder(SnapshotCache? cache = null) => new(new GitCli(_repo.Root), cache ?? new SnapshotCache(), "shop");

    private async Task<ChangeMap> PullRequestMapAsync()
    {
        var builder = Builder();
        var range = await builder.PullRequestRangeAsync(_mainTip, _head, pullRef: null);
        return await builder.BuildAsync(range);
    }

    private static FlowNode Node(ChangeMap map, string displayName, string? signatureContains = null) =>
        Assert.Single(map.Nodes, n => n.Current.DisplayName == displayName && (signatureContains is null || n.Current.Signature.Contains(signatureContains, StringComparison.Ordinal)));

    private static FlowEdge Edge(ChangeMap map, FlowNode from, FlowNode to) =>
        Assert.Single(map.Edges, e => e.FromKey == from.Key && e.ToKey == to.Key);

    [Fact]
    public async Task Range_is_the_merge_base_not_the_tip_of_main()
    {
        var range = await Builder().PullRequestRangeAsync(_mainTip, _head, pullRef: null);

        Assert.Equal(_forkPoint, range.BaseSha);
        Assert.Equal(_head, range.HeadSha);
        Assert.Equal(ChangeRangeKind.MergeBase, range.Kind);
    }

    [Fact]
    public async Task Finds_the_affected_endpoint_two_calls_up_through_the_interface()
    {
        var map = await PullRequestMapAsync();

        var endpoint = Assert.Single(map.AffectedEntries);
        Assert.Equal("POST /api/Orders", endpoint.Current.Entry!.Label);
        Assert.Equal(ChangeKind.Unchanged, endpoint.Change);

        var contract = Node(map, "IOrderService.Submit");
        var service = Node(map, "OrderService.Submit");
        var call = Edge(map, endpoint, contract);
        Assert.Equal(Dispatch.Interface, call.Dispatch);
        Assert.Equal(ChangeKind.Unchanged, call.Change);
        var implementation = Edge(map, contract, service);
        Assert.Equal(ReferenceKind.ImplementedBy, implementation.Kind);
    }

    [Fact]
    public async Task Shows_the_old_call_as_removed_and_the_new_call_as_added_with_their_lines()
    {
        var map = await PullRequestMapAsync();
        var service = Node(map, "OrderService.Submit");
        Assert.Equal(ChangeKind.Modified, service.Change);
        Assert.False(service.SignatureChanged);

        var legacy = Node(map, "LegacyStore.Save");
        var store = Node(map, "Store.Save", "Order");
        Assert.Equal(ChangeKind.Unchanged, legacy.Change);
        Assert.Equal(ChangeKind.Unchanged, store.Change);

        var removed = Edge(map, service, legacy);
        Assert.Equal(ChangeKind.Removed, removed.Change);
        Assert.Null(removed.HeadSite);
        Assert.Equal(new SourceLocation(Side.Base, ServicePath, _repo.LineOf(_forkPoint, ServicePath, "_legacy.Save(order)")), removed.BaseSite);

        var added = Edge(map, service, store);
        Assert.Equal(ChangeKind.Added, added.Change);
        Assert.Null(added.BaseSite);
        Assert.Equal(new SourceLocation(Side.Head, ServicePath, _repo.LineOf(_head, ServicePath, "_store.Save(order)")), added.HeadSite);
    }

    [Fact]
    public async Task Keeps_overloads_apart()
    {
        var map = await PullRequestMapAsync();

        Assert.DoesNotContain(map.Nodes, n => n.Current.Signature.Contains("string id", StringComparison.Ordinal));
        Assert.Single(map.Nodes, n => n.Current.DisplayName == "Store.Save");
    }

    [Fact]
    public async Task Leaves_out_what_only_changed_on_main()
    {
        var map = await PullRequestMapAsync();

        Assert.DoesNotContain(map.Nodes, n => n.Current.File.Contains("HealthController", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Comparing_against_the_tip_of_main_would_have_blamed_the_pull_request()
    {
        // Why the range matters: against main's tip, main's new endpoint looks deleted by the pull request.
        var map = await Builder().BuildAsync(new ChangeRange(_mainTip, _head, ChangeRangeKind.SinceCommit));

        var health = Assert.Single(map.Nodes, n => n.Current.DisplayName == "HealthController.Ping");
        Assert.Equal(ChangeKind.Removed, health.Change);
    }

    [Fact]
    public async Task A_cached_index_answers_a_second_comparison_completely()
    {
        var cache = new SnapshotCache();
        var builder = Builder(cache);
        var range = await builder.PullRequestRangeAsync(_mainTip, _head, pullRef: null);
        var first = await builder.BuildAsync(range);
        var again = await builder.BuildAsync(range);
        var fresh = await Builder().BuildAsync(range);

        Assert.Equal(fresh.Edges, again.Edges);
        Assert.Equal(first.Edges, again.Edges);
        Assert.Equal(fresh.Nodes.Select(n => n.Key), again.Nodes.Select(n => n.Key));
    }

    public void Dispose() => _repo.Dispose();
}
