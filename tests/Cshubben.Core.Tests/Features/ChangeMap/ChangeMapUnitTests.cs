using System.Text;
using Cshubben.Core.Features.ChangeMap;
using Xunit;

namespace Cshubben.Core.Tests.ChangeMaps;

public class GitBatchReaderTests
{
    [Fact]
    public void Frames_by_bytes_so_non_ascii_in_one_blob_does_not_shift_the_next()
    {
        var first = "// Översätt å, ä och ö — 漢字\nclass A {}\n";
        var second = "class B {}\n";
        var bytes = new List<byte>();
        void Frame(string sha, string text)
        {
            var body = Encoding.UTF8.GetBytes(text);
            bytes.AddRange(Encoding.ASCII.GetBytes($"{sha} blob {body.Length}\n"));
            bytes.AddRange(body);
            bytes.Add((byte)'\n');
        }

        Frame("1111111", first);
        Frame("2222222", second);
        bytes.AddRange(Encoding.ASCII.GetBytes("abc:gone.cs missing\n"));

        var blobs = GitBatchReader.Parse(bytes.ToArray(), new[] { "abc:a.cs", "abc:b.cs", "abc:gone.cs" });

        Assert.Equal(first, blobs[0].Text);
        Assert.Equal(second, blobs[1].Text);
        Assert.Null(blobs[2].Text);
    }

    [Fact]
    public void Strips_a_byte_order_mark()
    {
        var body = new byte[] { 0xEF, 0xBB, 0xBF, (byte)'x' };
        var output = Encoding.ASCII.GetBytes("1111111 blob 4\n").Concat(body).Append((byte)'\n').ToArray();

        Assert.Equal("x", GitBatchReader.Parse(output, new[] { "r" })[0].Text);
    }

    [Fact]
    public void Throws_when_the_output_is_cut_short()
    {
        var output = Encoding.ASCII.GetBytes("1111111 blob 10\nabc");

        Assert.Throws<FormatException>(() => GitBatchReader.Parse(output, new[] { "r" }));
    }
}

public class ChangedLinesTests
{
    [Fact]
    public void Reads_hunks_per_side_including_pure_additions_and_deletions()
    {
        const string diff = """
            diff --git a/src/A.cs b/src/A.cs
            index 1111111..2222222 100644
            --- a/src/A.cs
            +++ b/src/A.cs
            @@ -10 +10 @@ class A
            -old
            +new
            @@ -20,0 +21,2 @@ class A
            +added one
            +added two
            @@ -30,3 +32,0 @@ class A
            -gone
            -gone
            -gone
            """;

        var file = Assert.Single(ChangedLines.Parse(diff));

        Assert.Equal("src/A.cs", file.Path);
        Assert.Null(file.OldPath);
        Assert.Equal(new[] { new LineSpan(10, 10), new LineSpan(20, 20), new LineSpan(30, 32) }, file.BaseLines);
        Assert.Equal(new[] { new LineSpan(10, 10), new LineSpan(21, 22), new LineSpan(32, 32) }, file.HeadLines);
    }

    [Fact]
    public void Follows_renames_and_new_and_deleted_files()
    {
        const string diff = """
            diff --git a/old/B.cs b/new/B.cs
            similarity index 90%
            rename from old/B.cs
            rename to new/B.cs
            @@ -1 +1 @@
            -a
            +b
            diff --git a/C.cs b/C.cs
            new file mode 100644
            @@ -0,0 +1,2 @@
            +x
            +y
            diff --git a/D.cs b/D.cs
            deleted file mode 100644
            @@ -1,2 +0,0 @@
            -x
            -y
            """;

        var files = ChangedLines.Parse(diff);

        Assert.Equal(("new/B.cs", "old/B.cs", FileChangeStatus.Renamed), (files[0].Path, files[0].BasePath, files[0].Status));
        Assert.Equal(FileChangeStatus.Added, files[1].Status);
        Assert.Equal(FileChangeStatus.Deleted, files[2].Status);
        Assert.Equal(new[] { new LineSpan(1, 2) }, files[2].BaseLines);
    }
}

public class ProjectScopeTests
{
    private static readonly IReadOnlyList<CsProject> Projects = ProjectScope.Projects(new Dictionary<string, string>
    {
        ["src/Api/Api.csproj"] = """<ProjectReference Include="..\App\App.csproj" />""",
        ["src/App/App.csproj"] = """<ProjectReference Include="..\Domain\Domain.csproj" />""",
        ["src/Domain/Domain.csproj"] = "",
        ["src/Worker/Worker.csproj"] = """<ProjectReference Include="../Domain/Domain.csproj" />""",
        ["tools/Other/Other.csproj"] = "",
    });

    private static readonly string[] Files =
    {
        "src/Api/C.cs", "src/App/S.cs", "src/Domain/E.cs", "src/Worker/W.cs", "tools/Other/O.cs", "src/App/obj/G.cs", "loose.cs",
    };

    [Fact]
    public void A_change_reaches_what_it_references_and_what_references_it()
    {
        var scope = ProjectScope.Compute(Files, Projects, new[] { "src/App/S.cs" });

        Assert.Equal(new[] { "Api", "App", "Domain" }, scope.Projects.Select(p => p.Name).Order());
        Assert.DoesNotContain("src/Worker/W.cs", scope.FileProjects.Keys);
        Assert.DoesNotContain("src/App/obj/G.cs", scope.FileProjects.Keys);
    }

    [Fact]
    public void A_change_in_a_shared_project_pulls_in_every_dependent()
    {
        var scope = ProjectScope.Compute(Files, Projects, new[] { "src/Domain/E.cs" });

        Assert.Equal(new[] { "Api", "App", "Domain", "Worker" }, scope.Projects.Select(p => p.Name).Order());
        Assert.NotEqual(ProjectScope.Compute(Files, Projects, new[] { "src/App/S.cs" }).Key, scope.Key);
    }

    [Fact]
    public void Files_outside_projects_form_the_root_project()
    {
        var scope = ProjectScope.Compute(Files, Projects, new[] { "loose.cs" });

        Assert.Equal(ProjectScope.RootProject, scope.FileProjects["loose.cs"]);
        Assert.Single(scope.Projects);
    }
}

public class EntryPointsTests
{
    [Theory]
    [InlineData("api/[controller]", "", "OrdersController", "Create", "/api/Orders")]
    [InlineData("api/[controller]", "{id}", "OrdersController", "Get", "/api/Orders/{id}")]
    [InlineData("api/[controller]", "/health", "OrdersController", "Ping", "/health")]
    [InlineData(null, "[action]", "AdminController", "Reset", "/Reset")]
    [InlineData("/v1/[controller]/", "~/root", "XController", "A", "/root")]
    public void Combines_routes_like_attribute_routing(string? controllerRoute, string template, string controller, string action, string expected) =>
        Assert.Equal(expected, EntryPoints.Combine(controllerRoute, template, controller, action));
}

public class DeclarationMatcherTests
{
    private static Declaration Method(string id, string name, string signature, string container = "Shop.Store") =>
        new("App|M:" + id, DeclarationKind.Method, name, container, "App", signature, "public", "Store.cs", new LineSpan(1, 2), null);

    [Fact]
    public void Overloads_with_unchanged_signatures_match_exactly()
    {
        var byOrder = Method("Shop.Store.Save(Shop.Order)", "Save", "Save(Order order)");
        var byId = Method("Shop.Store.Save(System.String)", "Save", "Save(string id)");
        var matcher = new DeclarationMatcher(new[] { byOrder, byId }, new[] { byOrder, byId });

        Assert.Same(byOrder, matcher.Counterpart(byOrder, Side.Base));
        Assert.Same(byId, matcher.Counterpart(byId, Side.Base));
    }

    [Fact]
    public void A_single_changed_signature_is_matched()
    {
        var before = Method("Shop.Store.Save(Shop.Order)", "Save", "Save(Order order)");
        var after = Method("Shop.Store.Save(Shop.Order,System.Boolean)", "Save", "Save(Order order, bool flush)");
        var matcher = new DeclarationMatcher(new[] { before }, new[] { after });

        Assert.Same(after, matcher.Counterpart(before, Side.Base));
        Assert.Same(before, matcher.Counterpart(after, Side.Head));
    }

    [Fact]
    public void Ambiguous_overload_changes_stay_removed_and_added()
    {
        var a = Method("Shop.Store.Save(Shop.Order)", "Save", "Save(Order order)");
        var b = Method("Shop.Store.Save(System.String)", "Save", "Save(string id)");
        var c = Method("Shop.Store.Save(Shop.Order,System.Boolean)", "Save", "Save(Order order, bool flush)");
        var d = Method("Shop.Store.Save(System.Guid)", "Save", "Save(Guid id)");
        var matcher = new DeclarationMatcher(new[] { a, b }, new[] { c, d });

        Assert.Null(matcher.Counterpart(a, Side.Base));
        Assert.Null(matcher.Counterpart(d, Side.Head));
    }

    [Fact]
    public void Same_name_in_another_type_is_not_a_match()
    {
        var before = Method("Shop.LegacyStore.Save(Shop.Order)", "Save", "Save(Order order)", "Shop.LegacyStore");
        var after = Method("Shop.Store.Save(Shop.Order)", "Save", "Save(Order order)");
        var matcher = new DeclarationMatcher(new[] { before }, new[] { after });

        Assert.Null(matcher.Counterpart(before, Side.Base));
    }
}

public class CSharpIndexTests
{
    private const string Source = """
        namespace Shop;

        public class Order { }

        public interface IStore { void Save(Order order); }

        public class Store : IStore
        {
            public void Save(Order order) { }
            public void Save(string id) { }
        }

        public class Service
        {
            private readonly IStore _store = new Store();
            public void A() { _store.Save(new Order()); }
            public void B() { new Store().Save("x"); }
            public void C() { A(); B(); }
        }
        """;

    private static CSharpIndex Build()
    {
        var scope = ProjectScope.Compute(new[] { "Shop.cs" }, Array.Empty<CsProject>(), new[] { "Shop.cs" });
        return CSharpIndex.Build("abc1234", scope, new Dictionary<string, string> { ["Shop.cs"] = Source });
    }

    private static string Id(CSharpIndex index, string displayName, string signaturePart) =>
        index.Declarations.Single(d => d.DisplayName == displayName && d.Signature.Contains(signaturePart, StringComparison.Ordinal)).Id;

    [Fact]
    public void Overloads_get_different_ids()
    {
        var index = Build();

        Assert.NotEqual(Id(index, "Store.Save", "Order"), Id(index, "Store.Save", "string"));
    }

    [Fact]
    public void Calls_through_an_interface_target_the_interface_member()
    {
        var index = Build();
        var call = Assert.Single(index.CalleesOf(Id(index, "Service.A", "A")), r => r.ToId.Contains("Save", StringComparison.Ordinal));

        Assert.Equal(Id(index, "IStore.Save", "Order"), call.ToId);
        Assert.Equal(Dispatch.Interface, call.Dispatch);
        Assert.Contains(Id(index, "IStore.Save", "Order"), index.InterfaceMembersOf(Id(index, "Store.Save", "Order")));
    }

    [Fact]
    public void Callers_are_the_same_whatever_was_asked_before()
    {
        var warmed = Build();
        _ = warmed.CallersOf(Id(warmed, "Store.Save", "string"));
        _ = warmed.CallersOf(Id(warmed, "Service.A", "A"));
        var fresh = Build();

        Assert.Equal(fresh.CallersOf(Id(fresh, "Service.B", "B")), warmed.CallersOf(Id(warmed, "Service.B", "B")));
        Assert.Equal(new[] { Id(warmed, "Service.B", "B") }, warmed.CallersOf(Id(warmed, "Store.Save", "string")).Select(r => r.FromId));
        Assert.Empty(warmed.CallersOf(Id(warmed, "Store.Save", "Order")));
    }
}
