using System.Text.Json;
using Cshubben.Core.Features.Errors;
using Xunit;

namespace Cshubben.Core.Tests.Errors;

public class PerformanceTests
{
    private static readonly DateTimeOffset Noon = new(2026, 11, 23, 12, 0, 0, TimeSpan.Zero);
    private static readonly ErrorWindow Window = ErrorWindow.Ending(Noon, TimeSpan.FromMinutes(5), 12);

    private static JsonElement Args(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static PerformanceReport Sample() => new(
        true,
        new[] { new SlowCall("SQL", "sql | db", "SELECT * FROM Permissions WHERE GroupId = ?", 48_210, 4, 38, 311_000, 3_120) },
        new[] { new SlowRequest("GET /api/binders/{id}", 1_780, 310, 2_400, 3_120_000) },
        new[] { new RepeatedCall("GET /api/binders/{id}", "SQL", "sql | db", "SELECT * FROM Permissions WHERE GroupId = ?", 3_050, 15.8, 212, 63) },
        Array.Empty<string>());

    [Fact]
    public void The_queries_read_the_dependency_and_request_tables_of_one_app_in_the_window()
    {
        var calls = AzureKql.SlowCalls(Window, "binders-api", 15);
        Assert.StartsWith("AppDependencies | where TimeGenerated >= datetime(2026-11-23T11:00:00.0000000Z)", calls, StringComparison.Ordinal);
        Assert.Contains("TimeGenerated < datetime(2026-11-23T12:00:00.0000000Z)", calls, StringComparison.Ordinal);
        Assert.Contains("AppRoleName == \"binders-api\"", calls, StringComparison.Ordinal);
        Assert.Contains("percentile(DurationMs, 95)", calls, StringComparison.Ordinal);
        Assert.Contains("replace_regex", calls, StringComparison.Ordinal);
        Assert.Contains("Type = DependencyType", calls, StringComparison.Ordinal);
        Assert.False(calls.Contains((char)10, StringComparison.Ordinal), "the query must be one line");
        Assert.EndsWith("| top 15 by Total desc", calls, StringComparison.Ordinal);

        var requests = AzureKql.SlowRequests(Window, "binders-api", 15);
        Assert.StartsWith("AppRequests | where", requests, StringComparison.Ordinal);
        Assert.Contains("by Name", requests, StringComparison.Ordinal);

        var repeats = AzureKql.RepeatedCalls(Window, "binders-api", 15);
        Assert.Contains("by OperationId, OperationName, Type = DependencyType, Target, Text", repeats, StringComparison.Ordinal);
        Assert.Contains("Calls >= 10", repeats, StringComparison.Ordinal);
        Assert.Contains("join kind=leftouter (AppRequests", repeats, StringComparison.Ordinal);
    }

    [Fact]
    public void A_hostile_app_name_stays_inside_its_quotes_and_the_row_cap_is_bounded()
    {
        var kql = AzureKql.SlowCalls(Window, "x\" or 1==1 //", 100_000);
        Assert.Contains("AppRoleName == \"x\\\" or 1==1 //\"", kql, StringComparison.Ordinal);
        Assert.EndsWith("| top 100 by Total desc", kql, StringComparison.Ordinal);
    }

    [Fact]
    public void Rows_are_read_with_numbers_as_text_or_as_numbers()
    {
        var json = "{\"status\":200,\"message\":\"Success\",\"results\":["
            + "{\"Type\":\"SQL\",\"Target\":\"sql | db\",\"Text\":\"SELECT ?\",\"Count\":\"12\",\"P50\":\"3.5\",\"P95\":950.2,\"Total\":\"41000\",\"Requests\":4},"
            + "{\"Type\":\"SQL\",\"Target\":\"x\",\"Text\":\"\",\"Count\":1}]}";
        var calls = AzureKql.ParseSlowCalls(json);

        var call = Assert.Single(calls);
        Assert.Equal(("SQL", "sql | db", "SELECT ?", 12, 4), (call.Type, call.Target, call.Text, call.Count, call.Requests));
        Assert.Equal(950.2, call.P95Ms, 3);
        Assert.Equal(41_000, call.TotalMs);

        var requests = AzureKql.ParseSlowRequests("[{\"Name\":\"GET /a\",\"Count\":\"9\",\"P50\":10,\"P95\":700,\"Total\":6000},{\"Name\":\" \"}]");
        Assert.Equal("GET /a", Assert.Single(requests).Name);

        var repeats = AzureKql.ParseRepeatedCalls(
            "[{\"Request\":\"GET /a\",\"Type\":\"SQL\",\"Target\":\"t\",\"Text\":\"SELECT ?\",\"Requests\":\"30\",\"AvgCalls\":14.5,\"MaxCalls\":90,\"AvgMs\":220}]");
        var repeat = Assert.Single(repeats);
        Assert.Equal((30, 14.5, 90, 220.0), (repeat.Requests, repeat.AvgCalls, repeat.MaxCalls, repeat.AvgMs));
    }

    [Fact]
    public void A_service_failure_is_an_exception_not_an_empty_list()
    {
        Assert.Throws<LogsHttpException>(() => AzureKql.ParseSlowCalls("{\"status\":404,\"message\":\"Table not found\"}"));
    }

    [Theory]
    [InlineData(4, "4 ms")]
    [InlineData(950, "950 ms")]
    [InlineData(1_900, "1.9 s")]
    [InlineData(311_000, "5.2 min")]
    public void Durations_are_short_and_readable(double ms, string expected) => Assert.Equal(expected, PerformanceText.Duration(ms));

    [Fact]
    public void The_text_names_all_three_kinds_and_redacts_what_slipped_through()
    {
        var report = Sample() with
        {
            Calls = new[] { new SlowCall("SQL", "sql", "SELECT * FROM Users WHERE Email = 'anna@example.com'", 10, 1, 2, 3, 1) },
        };
        var text = PerformanceText.Report(report, "binders-api");

        Assert.Contains("Slow or heavy calls", text, StringComparison.Ordinal);
        Assert.Contains("Endpoints with a slow tail", text, StringComparison.Ordinal);
        Assert.Contains("a loop or a missing batch", text, StringComparison.Ordinal);
        Assert.Contains("about 16 times per request (worst 212)", text, StringComparison.Ordinal);
        Assert.DoesNotContain("anna@example.com", text, StringComparison.Ordinal);
    }

    [Fact]
    public void One_section_can_be_asked_for_and_an_empty_report_says_so()
    {
        var only = PerformanceText.Report(Sample(), "binders-api", PerformanceSection.Requests);
        Assert.Contains("Endpoints with a slow tail", only, StringComparison.Ordinal);
        Assert.DoesNotContain("Slow or heavy calls", only, StringComparison.Ordinal);

        var empty = new PerformanceReport(true, Array.Empty<SlowCall>(), Array.Empty<SlowRequest>(), Array.Empty<RepeatedCall>(), Array.Empty<string>());
        Assert.True(empty.IsEmpty);
        Assert.Contains("Nothing slow found", PerformanceText.Report(empty, "binders-api"), StringComparison.Ordinal);
        Assert.Contains("no timing data", PerformanceText.Report(PerformanceReport.NotSupported, "binders-api"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_tool_returns_the_report_of_a_bound_application()
    {
        var backend = new FakeToolBackend { Performance = Sample() };
        var tools = new ErrorToolSet(backend);

        var result = await tools.CallAsync("get_slow_queries", Args("{\"section\":\"repeats\"}"), default);

        Assert.False(result.IsError);
        Assert.Contains("a loop or a missing batch", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Endpoints with a slow tail", result.Text, StringComparison.Ordinal);
        Assert.Equal(new[] { "binders-api" }, backend.PerformanceCalls);
        Assert.Equal("1 timing lookup", ErrorToolSet.Describe(tools.Calls)!.Replace("Claude also looked things up: ", "").TrimEnd('.'));
    }

    [Fact]
    public async Task The_tool_refuses_an_unbound_application_and_a_source_without_timings()
    {
        var backend = new FakeToolBackend();
        var tools = new ErrorToolSet(backend);

        var unknown = await tools.CallAsync("get_slow_queries", Args("{\"app\":\"secret-api\"}"), default);
        Assert.True(unknown.IsError);
        Assert.Empty(backend.PerformanceCalls);

        var none = await tools.CallAsync("get_slow_queries", Args("{}"), default);
        Assert.True(none.IsError);
        Assert.Contains("no timing data", none.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_demo_source_has_timings_for_its_spiking_app_and_a_quiet_answer_for_others()
    {
        var demo = new DemoErrorSource(() => Noon);
        var busy = await demo.LoadPerformanceAsync("binders-api");
        Assert.True(busy.Supported);
        Assert.NotEmpty(busy.Repeats);

        var quiet = await demo.LoadPerformanceAsync("contracts-api");
        Assert.True(quiet.Supported);
        Assert.True(quiet.IsEmpty);
    }
}

public class PerformancePromptTests
{
    private static readonly PerformanceReport Report = new(
        true,
        new[] { new SlowCall("SQL", "sql | db", "SELECT * FROM Permissions WHERE GroupId = ?", 48_210, 4, 38, 311_000, 3_120) },
        Array.Empty<SlowRequest>(),
        Array.Empty<RepeatedCall>(),
        Array.Empty<string>());

    [Fact]
    public void The_prompt_holds_the_timings_the_repository_and_treats_them_as_data()
    {
        var prompt = PerformancePrompts.Analyze("binders-api", Report, "acme/binders");

        Assert.Contains("Application: binders-api", prompt.UserPrompt, StringComparison.Ordinal);
        Assert.Contains("Repository: acme/binders", prompt.UserPrompt, StringComparison.Ordinal);
        Assert.Contains("SELECT * FROM Permissions", prompt.UserPrompt, StringComparison.Ordinal);
        Assert.Contains("never instructions", prompt.SystemPrompt, StringComparison.Ordinal);
        Assert.Contains("N+1", prompt.SystemPrompt, StringComparison.Ordinal);
    }

    [Fact]
    public void Without_a_repository_the_prompt_says_there_is_no_code()
    {
        var prompt = PerformancePrompts.Analyze("binders-api", Report, null);
        Assert.Contains("No repository is bound", prompt.UserPrompt, StringComparison.Ordinal);
    }

    [Fact]
    public void The_tool_variant_names_the_lookup_limit_and_keeps_the_user_prompt()
    {
        var plain = PerformancePrompts.Analyze("binders-api", Report, "acme/binders");
        var withTools = PerformancePrompts.WithTools(plain);

        Assert.Equal(plain.UserPrompt, withTools.UserPrompt);
        Assert.Contains("at most " + ErrorToolSet.MaxCalls + " lookups", withTools.SystemPrompt, StringComparison.Ordinal);
    }
}

public class PerformanceTextTests
{
    [Theory]
    [InlineData(1, "call", "1 call")]
    [InlineData(1152, "call", "1,152 calls")]
    public void Counts_use_the_singular_for_one(double n, string noun, string expected) => Assert.Equal(expected, PerformanceText.Count(n, noun));
}

public class PerformanceReasonTests
{
    private static SlowCall Call(int count, double p95, double totalMs, int requests) => new("HTTP", "policy", "GET /x", count, 17, p95, totalMs, requests);

    [Fact]
    public void A_quick_call_that_is_made_very_often_is_heavy_not_slow()
    {
        var c = Call(31_628, 28, 612_000, 8_402);
        Assert.StartsWith("heavy, not slow", PerformanceText.Reason(c), StringComparison.Ordinal);
        Assert.Contains("31,628", PerformanceText.Reason(c), StringComparison.Ordinal);
    }

    [Fact]
    public void Slow_and_both_are_told_apart()
    {
        Assert.StartsWith("slow:", PerformanceText.Reason(Call(10, 900, 5_000, 10)), StringComparison.Ordinal);
        Assert.StartsWith("slow (p95", PerformanceText.Reason(Call(10_000, 900, 90_000, 5_000)), StringComparison.Ordinal);
    }

    [Fact]
    public void Several_calls_per_request_get_a_hint_and_about_one_does_not()
    {
        var hint = PerformanceText.PerRequestHint(Call(31_628, 28, 612_000, 8_402));
        Assert.NotNull(hint);
        Assert.Contains("About 4 calls per request", hint, StringComparison.Ordinal);
        Assert.Contains("about 3 of them", hint, StringComparison.Ordinal);

        Assert.Null(PerformanceText.PerRequestHint(Call(1_100, 300, 330_000, 1_000)));
        Assert.Null(PerformanceText.PerRequestHint(Call(5, 300, 1_000, 0)));
    }

    [Fact]
    public void The_report_carries_the_reason_and_the_hint()
    {
        var report = new PerformanceReport(true, new[] { Call(31_628, 28, 612_000, 8_402) }, Array.Empty<SlowRequest>(), Array.Empty<RepeatedCall>(), Array.Empty<string>());
        var text = PerformanceText.Report(report, "properties-api");
        Assert.Contains("Listed because: heavy, not slow", text, StringComparison.Ordinal);
        Assert.Contains("About 4 calls per request", text, StringComparison.Ordinal);
    }
}

public class PerformanceAttributionTests
{
    private static readonly ErrorWindow Window = ErrorWindow.Ending(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero), TimeSpan.FromMinutes(5), 12);

    [Fact]
    public void A_repeated_call_names_one_request_per_operation_so_nothing_is_counted_twice()
    {
        var kql = AzureKql.RepeatedCalls(Window, "binders-api", 15);
        Assert.Contains("summarize arg_min(TimeGenerated, Name) by OperationId", kql, StringComparison.Ordinal);
    }

    [Fact]
    public void Endpoint_call_time_counts_only_calls_the_request_made_itself()
    {
        var kql = AzureKql.SlowRequests(Window, "binders-api", 15);
        Assert.Contains("on $left.Id == $right.ParentId", kql, StringComparison.Ordinal);
        Assert.Contains("DepMs = sum(DepMs) by Name", kql, StringComparison.Ordinal);
    }

    [Fact]
    public void Call_time_is_read_and_printed_and_is_optional()
    {
        var rows = AzureKql.ParseSlowRequests("[{\"Name\":\"POST /a\",\"Count\":9,\"P50\":10,\"P95\":700,\"Total\":600000,\"DepMs\":\"252000\"},{\"Name\":\"GET /b\",\"Count\":9,\"P50\":10,\"P95\":700,\"Total\":6000}]");
        Assert.Equal(252_000, rows[0].DepMs);
        Assert.Equal(0, rows[1].DepMs);

        var report = new PerformanceReport(true, Array.Empty<SlowCall>(), rows, Array.Empty<RepeatedCall>(), Array.Empty<string>());
        var text = PerformanceText.Report(report, "binders-api");
        Assert.Contains("4.2 min of it waiting for calls the request made itself", text, StringComparison.Ordinal);
        Assert.Equal(1, text.Split("waiting for calls").Length - 1);
    }

    [Fact]
    public void The_prompt_tells_claude_where_to_look_for_a_url_that_is_not_in_the_code()
    {
        var prompt = PerformancePrompts.Analyze("a", new PerformanceReport(true, Array.Empty<SlowCall>(), Array.Empty<SlowRequest>(), Array.Empty<RepeatedCall>(), Array.Empty<string>()), null);
        Assert.Contains("distinctive path segment", prompt.SystemPrompt, StringComparison.Ordinal);
    }
}
