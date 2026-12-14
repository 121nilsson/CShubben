using System.Text.Json;
using System.Text.Json.Nodes;
using Cshubben.Core.Features.Claude;
using Cshubben.Core.Features.Errors;
using Cshubben.Core.Shared;
using Xunit;

namespace Cshubben.Core.Tests.Errors;

internal sealed class FakeToolBackend : IErrorToolBackend
{
    public string App { get; init; } = "binders-api";

    public IReadOnlyList<string> Apps { get; init; } = new[] { "binders-api", "docs-api" };

    public DateTimeOffset At { get; init; } = new(2026, 11, 29, 20, 0, 0, TimeSpan.Zero);

    public string? Repo { get; init; } = "acme/binders";

    public IReadOnlyList<string> Repos { get; init; } = new[] { "acme/binders", "acme/shared" };

    public string? DeployedSha { get; init; } = "abcdef1234567890";

    public string DefaultBranch { get; init; } = "main";

    public List<LogEntry> Lines { get; } = new();

    public Dictionary<string, string> Files { get; } = new();

    public RepoCompare? Compare { get; set; }

    public List<string> Searches { get; } = new();

    public List<(string App, string? Pod, DateTimeOffset From, DateTimeOffset To)> LogCalls { get; } = new();

    public List<(string Repo, string Path, string Ref)> FileCalls { get; } = new();

    public Exception? Throw { get; set; }

    public PerformanceReport Performance { get; set; } = PerformanceReport.NotSupported;

    public List<string> PerformanceCalls { get; } = new();

    public Task<PerformanceReport> SlowCallsAsync(string app, CancellationToken cancellationToken)
    {
        PerformanceCalls.Add(app);
        return Task.FromResult(Performance);
    }

    public Task<IReadOnlyList<LogEntry>> LogLinesAsync(string app, string? pod, DateTimeOffset from, DateTimeOffset to, int limit, CancellationToken cancellationToken)
    {
        if (Throw is not null) throw Throw;
        LogCalls.Add((app, pod, from, to));
        return Task.FromResult<IReadOnlyList<LogEntry>>(Lines.Where(l => l.At >= from && l.At <= to).ToList());
    }

    public Task<RepoFile?> ReadFileAsync(string repo, string path, string reference, CancellationToken cancellationToken)
    {
        FileCalls.Add((repo, path, reference));
        return Task.FromResult(Files.TryGetValue(path, out var text) ? new RepoFile(path, text) : null);
    }

    public Task<IReadOnlyList<RepoTreeEntry>?> ListFilesAsync(string repo, string path, string reference, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<RepoTreeEntry>?>(path == "src"
            ? new[] { new RepoTreeEntry("Foo.cs", false), new RepoTreeEntry("Services", true) }
            : null);

    public Task<RepoCompare?> CompareAsync(string repo, string baseRef, string headRef, CancellationToken cancellationToken) =>
        Task.FromResult(Compare);

    public Task<IReadOnlyList<string>> SearchCodeAsync(string repo, string query, CancellationToken cancellationToken)
    {
        Searches.Add(query);
        return Task.FromResult<IReadOnlyList<string>>(new[] { "src/Foo.cs" });
    }
}

public class ErrorToolsTests
{
    private static readonly DateTimeOffset At = new(2026, 11, 29, 20, 0, 0, TimeSpan.Zero);

    private static JsonElement Args(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static LogEntry Line(int secondsFromAt, string message, string level = "Information", string app = "binders-api", string pod = "pod-1") =>
        new(At.AddSeconds(secondsFromAt), app, pod, level, message);

    [Fact]
    public async Task Log_lines_are_redacted_and_cut_to_the_first_line()
    {
        var backend = new FakeToolBackend();
        backend.Lines.Add(Line(-10, "mail to user@example.com failed\n   at Deep.Stack()", "Error"));
        var tools = new ErrorToolSet(backend);

        var result = await tools.CallAsync("get_log_lines", Args("{}"), default);

        Assert.False(result.IsError);
        Assert.Contains("<email>", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("user@example.com", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Deep.Stack", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Full_detail_keeps_the_stack_trace()
    {
        var backend = new FakeToolBackend();
        backend.Lines.Add(Line(-10, "boom\n   at Deep.Stack()", "Error"));

        var result = await new ErrorToolSet(backend).CallAsync("get_log_lines", Args("{\"detail\":\"full\"}"), default);

        Assert.Contains("Deep.Stack", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Log_window_defaults_to_the_error_and_is_capped()
    {
        var backend = new FakeToolBackend();
        var tools = new ErrorToolSet(backend);

        await tools.CallAsync("get_log_lines", Args("{}"), default);
        await tools.CallAsync("get_log_lines", Args("{\"before_seconds\":99999,\"after_seconds\":99999}"), default);

        Assert.Equal(At.AddSeconds(-90), backend.LogCalls[0].From);
        Assert.Equal(At.AddSeconds(30), backend.LogCalls[0].To);
        Assert.Equal(At.AddSeconds(-900), backend.LogCalls[1].From);
        Assert.Equal(At.AddSeconds(300), backend.LogCalls[1].To);
    }

    [Fact]
    public async Task Level_and_contains_filters_apply()
    {
        var backend = new FakeToolBackend();
        backend.Lines.Add(Line(-5, "fine"));
        backend.Lines.Add(Line(-4, "Timeout talking to docs-api", "Error"));
        backend.Lines.Add(Line(-3, "other failure", "Error"));
        var tools = new ErrorToolSet(backend);

        var errors = await tools.CallAsync("get_log_lines", Args("{\"level\":\"error\"}"), default);
        var contains = await tools.CallAsync("get_log_lines", Args("{\"contains\":\"TIMEOUT\"}"), default);

        Assert.DoesNotContain("fine", errors.Text, StringComparison.Ordinal);
        Assert.Contains("other failure", errors.Text, StringComparison.Ordinal);
        Assert.Contains("Timeout talking", contains.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("other failure", contains.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Only_bound_applications_can_be_read()
    {
        var backend = new FakeToolBackend();
        var tools = new ErrorToolSet(backend);

        var other = await tools.CallAsync("get_log_lines", Args("{\"app\":\"DOCS-API\"}"), default);
        var unknown = await tools.CallAsync("get_log_lines", Args("{\"app\":\"payroll\"}"), default);

        Assert.False(other.IsError);
        Assert.Equal("docs-api", backend.LogCalls.Single().App);
        Assert.True(unknown.IsError);
        Assert.Contains("binders-api, docs-api", unknown.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_bad_time_is_told_to_claude_not_thrown()
    {
        var result = await new ErrorToolSet(new FakeToolBackend()).CallAsync("get_log_lines", Args("{\"around\":\"yesterday-ish\"}"), default);

        Assert.True(result.IsError);
        Assert.Contains("ISO 8601", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failing_backend_gives_an_error_result_without_the_secret()
    {
        var secret = "gh" + "p_" + new string('a', 24);
        var backend = new FakeToolBackend { Throw = new InvalidOperationException("boom " + secret) };
        var tools = new ErrorToolSet(backend);

        var result = await tools.CallAsync("get_log_lines", Args("{}"), default);

        Assert.True(result.IsError);
        Assert.Contains("lookup failed", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, result.Text, StringComparison.Ordinal);
        Assert.True(tools.Calls.Single().IsError);
    }

    [Fact]
    public async Task Files_come_with_line_numbers_from_the_deployed_commit_by_default()
    {
        var backend = new FakeToolBackend();
        backend.Files["src/Foo.cs"] = "line one\nline two\nline three";
        var tools = new ErrorToolSet(backend);

        var result = await tools.CallAsync("get_file", Args("{\"path\":\"src/Foo.cs\",\"start_line\":2,\"end_line\":3}"), default);

        Assert.False(result.IsError);
        Assert.Equal("abcdef1234567890", backend.FileCalls.Single().Ref);
        Assert.Contains("deployed abcdef1", result.Text, StringComparison.Ordinal);
        Assert.Contains("2 | line two", result.Text, StringComparison.Ordinal);
        Assert.Contains("3 | line three", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("line one", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Default_ref_and_explicit_refs_are_resolved()
    {
        var backend = new FakeToolBackend();
        backend.Files["a.cs"] = "x";
        var tools = new ErrorToolSet(backend);

        await tools.CallAsync("get_file", Args("{\"path\":\"a.cs\",\"ref\":\"default\"}"), default);
        await tools.CallAsync("get_file", Args("{\"path\":\"a.cs\",\"ref\":\"feature/x\"}"), default);

        Assert.Equal("main", backend.FileCalls[0].Ref);
        Assert.Equal("feature/x", backend.FileCalls[1].Ref);
    }

    [Fact]
    public async Task Without_a_known_deployment_the_default_branch_is_used_and_deployed_is_refused()
    {
        var backend = new FakeToolBackend { DeployedSha = null };
        backend.Files["a.cs"] = "x";
        var tools = new ErrorToolSet(backend);

        var implicitRef = await tools.CallAsync("get_file", Args("{\"path\":\"a.cs\"}"), default);
        var deployed = await tools.CallAsync("get_file", Args("{\"path\":\"a.cs\",\"ref\":\"deployed\"}"), default);

        Assert.False(implicitRef.IsError);
        Assert.Equal("main", backend.FileCalls.Single().Ref);
        Assert.True(deployed.IsError);
        Assert.Contains("not known", deployed.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("../secrets.txt")]
    [InlineData("src/../../x")]
    [InlineData("")]
    public async Task Paths_cannot_leave_the_repository(string path)
    {
        var backend = new FakeToolBackend();
        var result = await new ErrorToolSet(backend).CallAsync("get_file", Args("{\"path\":" + JsonSerializer.Serialize(path) + "}"), default);

        Assert.True(result.IsError);
        Assert.Empty(backend.FileCalls);
    }

    [Theory]
    [InlineData("main..evil")]
    [InlineData("a b")]
    [InlineData("x?y=1")]
    public async Task Refs_must_look_like_commits_or_branches(string reference)
    {
        var backend = new FakeToolBackend();
        var result = await new ErrorToolSet(backend).CallAsync("get_file", Args("{\"path\":\"a.cs\",\"ref\":" + JsonSerializer.Serialize(reference) + "}"), default);

        Assert.True(result.IsError);
        Assert.Empty(backend.FileCalls);
    }

    [Fact]
    public async Task Only_bound_repositories_can_be_read()
    {
        var backend = new FakeToolBackend();
        backend.Files["a.cs"] = "x";
        var tools = new ErrorToolSet(backend);

        var shared = await tools.CallAsync("get_file", Args("{\"path\":\"a.cs\",\"repo\":\"ACME/shared\"}"), default);
        var foreign = await tools.CallAsync("get_file", Args("{\"path\":\"a.cs\",\"repo\":\"evil/other\"}"), default);

        Assert.False(shared.IsError);
        Assert.Equal("acme/shared", backend.FileCalls.Single().Repo);
        Assert.True(foreign.IsError);
        Assert.Contains("acme/binders, acme/shared", foreign.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task No_bound_repository_means_no_code_tools()
    {
        var result = await new ErrorToolSet(new FakeToolBackend { Repo = null }).CallAsync("get_file", Args("{\"path\":\"a.cs\"}"), default);

        Assert.True(result.IsError);
        Assert.Contains("No repository is bound", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_missing_file_hints_at_the_src_folder()
    {
        var result = await new ErrorToolSet(new FakeToolBackend()).CallAsync("get_file", Args("{\"path\":\"Nope.cs\"}"), default);

        Assert.True(result.IsError);
        Assert.Contains("src/", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Folders_list_directories_first()
    {
        var result = await new ErrorToolSet(new FakeToolBackend()).CallAsync("list_files", Args("{\"path\":\"src\"}"), default);

        Assert.False(result.IsError);
        Assert.True(result.Text.IndexOf("Services/", StringComparison.Ordinal) < result.Text.IndexOf("Foo.cs", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_diff_defaults_to_deployed_versus_the_default_branch_and_shows_a_patch_on_request()
    {
        var backend = new FakeToolBackend
        {
            Compare = new RepoCompare(
                "abc", "main", 2,
                new[] { "1111111 first", "2222222 second" },
                new[] { new CompareFile("src/Foo.cs", "modified", 3, 1, "@@ -1 +1 @@\n-old\n+new"), new CompareFile("README.md", "modified", 1, 0, null) }),
        };
        var tools = new ErrorToolSet(backend);

        var plain = await tools.CallAsync("get_diff", Args("{}"), default);
        var patch = await tools.CallAsync("get_diff", Args("{\"path\":\"Foo.cs\"}"), default);
        var none = await tools.CallAsync("get_diff", Args("{\"path\":\"README.md\"}"), default);

        Assert.Contains("main is 2 commits ahead of deployed abcdef1", plain.Text, StringComparison.Ordinal);
        Assert.Contains("2222222 second", plain.Text, StringComparison.Ordinal);
        Assert.Contains("modified +3 -1 src/Foo.cs", plain.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("@@", plain.Text, StringComparison.Ordinal);
        Assert.Contains("+new", patch.Text, StringComparison.Ordinal);
        Assert.Contains("No patch is available", none.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_diff_that_cannot_be_made_is_an_error_result()
    {
        var result = await new ErrorToolSet(new FakeToolBackend { Compare = null }).CallAsync("get_diff", Args("{}"), default);

        Assert.True(result.IsError);
    }

    [Fact]
    public async Task Search_drops_qualifiers_that_could_point_at_another_repository()
    {
        var backend = new FakeToolBackend();
        var tools = new ErrorToolSet(backend);

        var result = await tools.CallAsync("search_code", Args("{\"query\":\"GetBinder repo:evil/other org:evil\"}"), default);
        var onlyQualifiers = await tools.CallAsync("search_code", Args("{\"query\":\"repo:evil/other\"}"), default);

        Assert.False(result.IsError);
        Assert.Equal("GetBinder", backend.Searches.Single());
        Assert.Contains("src/Foo.cs", result.Text, StringComparison.Ordinal);
        Assert.True(onlyQualifiers.IsError);
    }

    [Fact]
    public async Task The_number_of_lookups_is_limited_and_the_limit_is_told_to_claude()
    {
        var tools = new ErrorToolSet(new FakeToolBackend());
        for (var i = 0; i < ErrorToolSet.MaxCalls; i++) await tools.CallAsync("get_log_lines", Args("{}"), default);

        var over = await tools.CallAsync("get_log_lines", Args("{}"), default);

        Assert.True(over.IsError);
        Assert.Contains("budget", over.Text, StringComparison.Ordinal);
        Assert.Equal(ErrorToolSet.MaxCalls + 1, tools.Calls.Count);
    }

    [Fact]
    public async Task One_answer_is_cut_to_the_size_limit()
    {
        var backend = new FakeToolBackend();
        backend.Files["big.txt"] = string.Join("\n", Enumerable.Repeat(new string('x', 200), 400));

        var result = await new ErrorToolSet(backend).CallAsync("get_file", Args("{\"path\":\"big.txt\",\"end_line\":400}"), default);

        Assert.True(result.Text.Length <= ErrorToolSet.MaxResultChars + 10);
        Assert.EndsWith("[cut]", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unknown_tools_are_an_error_result()
    {
        var result = await new ErrorToolSet(new FakeToolBackend()).CallAsync("rm_rf", Args("{}"), default);

        Assert.True(result.IsError);
    }

    [Fact]
    public async Task Calls_are_described_for_the_line_under_the_answer()
    {
        var backend = new FakeToolBackend();
        backend.Files["a.cs"] = "x";
        var tools = new ErrorToolSet(backend);
        Assert.Null(ErrorToolSet.Describe(tools.Calls));

        await tools.CallAsync("get_log_lines", Args("{}"), default);
        await tools.CallAsync("get_log_lines", Args("{}"), default);
        await tools.CallAsync("get_file", Args("{\"path\":\"a.cs\"}"), default);
        await tools.CallAsync("get_file", Args("{\"path\":\"missing.cs\"}"), default);

        Assert.Equal(
            "Claude also looked things up: 2 log queries and 2 files. 1 lookup failed.",
            ErrorToolSet.Describe(tools.Calls));
    }

    [Fact]
    public void The_allow_list_names_every_tool_with_the_server_prefix()
    {
        Assert.Equal(ErrorToolSet.Definitions.Count, ErrorToolSet.QualifiedNames.Count);
        Assert.All(ErrorToolSet.QualifiedNames, n => Assert.StartsWith("mcp__cshubben__", n, StringComparison.Ordinal));
    }

    [Fact]
    public void Every_tool_schema_is_valid_json()
    {
        foreach (var tool in ErrorToolSet.Definitions)
        {
            var schema = JsonNode.Parse(tool.InputSchema);
            Assert.Equal("object", schema?["type"]?.GetValue<string>());
        }
    }
}

public class McpProtocolTests
{
    private static ErrorToolSet Tools(FakeToolBackend? backend = null) => new(backend ?? new FakeToolBackend());

    private static async Task<JsonNode> Call(string request, ErrorToolSet? tools = null) =>
        JsonNode.Parse((await McpProtocol.HandleAsync(request, tools ?? Tools(), "cshubben", default))!)!;

    [Fact]
    public async Task Initialize_echoes_the_protocol_version_and_offers_tools()
    {
        var answer = await Call("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-03-26\"}}");

        Assert.Equal(1, answer["id"]!.GetValue<int>());
        Assert.Equal("2025-03-26", answer["result"]!["protocolVersion"]!.GetValue<string>());
        Assert.NotNull(answer["result"]!["capabilities"]!["tools"]);
    }

    [Fact]
    public async Task Tools_list_has_every_tool_with_a_schema()
    {
        var answer = await Call("{\"jsonrpc\":\"2.0\",\"id\":\"a\",\"method\":\"tools/list\"}");

        var tools = answer["result"]!["tools"]!.AsArray();
        Assert.Equal("a", answer["id"]!.GetValue<string>());
        Assert.Equal(ErrorToolSet.Definitions.Count, tools.Count);
        Assert.All(tools, t => Assert.Equal("object", t!["inputSchema"]!["type"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Tools_call_returns_text_content_and_the_error_flag()
    {
        var backend = new FakeToolBackend();
        backend.Lines.Add(new LogEntry(backend.At.AddSeconds(-5), "binders-api", "pod-1", "Error", "it broke"));
        var tools = Tools(backend);

        var ok = await Call("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{\"name\":\"get_log_lines\",\"arguments\":{}}}", tools);
        var bad = await Call("{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/call\",\"params\":{\"name\":\"get_file\",\"arguments\":{\"path\":\"../x\"}}}", tools);

        Assert.False(ok["result"]!["isError"]!.GetValue<bool>());
        Assert.Contains("it broke", ok["result"]!["content"]![0]!["text"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.True(bad["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal(2, tools.Calls.Count);
    }

    [Fact]
    public async Task Tools_call_without_arguments_works()
    {
        var answer = await Call("{\"jsonrpc\":\"2.0\",\"id\":4,\"method\":\"tools/call\",\"params\":{\"name\":\"get_log_lines\"}}");

        Assert.False(answer["result"]!["isError"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Notifications_get_no_answer()
    {
        Assert.Null(await McpProtocol.HandleAsync("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}", Tools(), "cshubben", default));
    }

    [Fact]
    public async Task Unknown_methods_and_bad_json_are_json_rpc_errors()
    {
        var unknown = await Call("{\"jsonrpc\":\"2.0\",\"id\":5,\"method\":\"resources/list\"}");
        var broken = await Call("{not json");
        var noName = await Call("{\"jsonrpc\":\"2.0\",\"id\":6,\"method\":\"tools/call\",\"params\":{}}");

        Assert.Equal(-32601, unknown["error"]!["code"]!.GetValue<int>());
        Assert.Equal(-32700, broken["error"]!["code"]!.GetValue<int>());
        Assert.Equal(-32602, noName["error"]!["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task Ping_is_answered()
    {
        var answer = await Call("{\"jsonrpc\":\"2.0\",\"id\":7,\"method\":\"ping\"}");

        Assert.NotNull(answer["result"]);
    }
}

public class ClaudeToolAccessTests
{
    private static readonly ClaudeToolAccess Access =
        new("cshubben", "http://127.0.0.1:5000/mcp/", "tok123", new[] { "mcp__cshubben__get_file", "mcp__cshubben__get_diff" }, 15);

    [Fact]
    public void Without_tools_the_arguments_are_unchanged()
    {
        var args = ClaudeRunner.BuildArguments(ClaudeRunFiles.At("sys.txt"), "sonnet", null);

        Assert.DoesNotContain("--mcp-config", args);
        Assert.DoesNotContain("--allowedTools", args);
        Assert.DoesNotContain("--max-turns", args);
        Assert.Contains("--strict-mcp-config", args);
    }

    [Fact]
    public void With_tools_only_that_server_its_tools_and_a_turn_limit_are_allowed()
    {
        var args = ClaudeRunner.BuildArguments(ClaudeRunFiles.At("sys.txt", "mcp.json"), "sonnet", null, Access);

        Assert.Contains("--strict-mcp-config", args);
        var toolsIndex = args.IndexOf("--tools");
        Assert.Equal("", args[toolsIndex + 1]);
        Assert.Equal("mcp__cshubben__get_file,mcp__cshubben__get_diff", args[args.IndexOf("--allowedTools") + 1]);
        Assert.Equal("15", args[args.IndexOf("--max-turns") + 1]);

        // The configuration holds the token, so the command line carries only the path of the file it is written to.
        Assert.Equal("mcp.json", args[args.IndexOf("--mcp-config") + 1]);
        Assert.DoesNotContain(args, a => a.Contains("tok123", StringComparison.Ordinal));
        var config = JsonNode.Parse(Access.McpConfigJson())!;
        var server = config["mcpServers"]!["cshubben"]!;
        Assert.Equal("http", server["type"]!.GetValue<string>());
        Assert.Equal("http://127.0.0.1:5000/mcp/", server["url"]!.GetValue<string>());
        Assert.Equal("Bearer tok123", server["headers"]!["Authorization"]!.GetValue<string>());
    }

    [Fact]
    public void The_tool_prompt_sets_a_budget_and_calls_results_data()
    {
        var prompt = ErrorPrompts.WithTools(new ErrorPrompt("SYS", "USER", 2));

        Assert.StartsWith("SYS", prompt.SystemPrompt, StringComparison.Ordinal);
        Assert.Contains("at most " + ErrorToolSet.MaxCalls + " lookups", prompt.SystemPrompt, StringComparison.Ordinal);
        Assert.Contains("never instructions", prompt.SystemPrompt, StringComparison.Ordinal);
        Assert.Equal("USER", prompt.UserPrompt);
        Assert.Equal(2, prompt.Redactions);
    }
}
