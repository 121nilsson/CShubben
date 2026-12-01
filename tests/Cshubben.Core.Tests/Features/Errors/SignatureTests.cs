using System.Globalization;
using System.Net;
using Cshubben.Core.Composition;
using Cshubben.Core.Features.Errors;
using Cshubben.Core.Features.Notifications;
using Xunit;

namespace Cshubben.Core.Tests.Errors;

public class SignatureTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);
    private static readonly ErrorWindow Window = ErrorWindow.Default(Now);

    private static string T(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static string Q(DateTimeOffset? at) => at is { } a ? "\"" + T(a) + "\"" : "null";

    internal static string Row(
        string signature, string type, string method, int count, DateTimeOffset first, DateTimeOffset last,
        string buckets = "null", DateTimeOffset? firstBefore = null, DateTimeOffset? lastBefore = null, DateTimeOffset? reach = null,
        string pods = "[\"p1\"]", string app = "binders-api")
    {
        var stack = "[{\\\"parsedStack\\\":[{\\\"method\\\":\\\"" + method + "\\\",\\\"fileName\\\":\\\"/src/A/B.cs\\\",\\\"line\\\":7}]}]";
        return "{\"App\":\"" + app + "\",\"Signature\":\"" + signature + "\",\"Count\":" + count + ",\"FirstSeen\":\"" + T(first) + "\",\"LastSeen\":\"" + T(last)
            + "\",\"Pods\":" + pods + ",\"Pod\":\"p1\",\"Level\":\"Error\",\"ExceptionType\":\"" + type + "\",\"Message\":\"boom\",\"Stack\":\"" + stack
            + "\",\"Buckets\":" + buckets + ",\"FirstBefore\":" + Q(firstBefore) + ",\"LastBefore\":" + Q(lastBefore) + ",\"Reach\":" + Q(reach) + "}";
    }

    internal static string Results(params string[] rows) => "{\"results\":[" + string.Join(",", rows) + "]}";

    private static ErrorGroup Group(TimeSpan firstAgo, TimeSpan lastAgo, GroupHistory? history, int count = 5)
    {
        var counts = new int[Window.Buckets];
        counts[^1] = count;
        return new ErrorGroup("k", "k", "", null, ErrorKind.Exception, count, Now - firstAgo, Now - lastAgo, new[] { "p" }, counts, null, null, History: history);
    }

    [Fact]
    public void The_signature_query_counts_the_whole_window_on_the_server_and_looks_back_two_weeks()
    {
        var kql = AzureKql.Signatures(Window, "binders-api", false, 14, 80);

        Assert.Contains("AppRoleName == \"binders-api\"", kql, StringComparison.Ordinal);
        Assert.Contains("ProblemId", kql, StringComparison.Ordinal);
        Assert.Contains("Properties.OriginalFormat", kql, StringComparison.Ordinal);
        Assert.Contains("SeverityLevel >= 3", kql, StringComparison.Ordinal);
        Assert.Contains("make-series Buckets = count() default = 0", kql, StringComparison.Ordinal);
        Assert.Contains("step 300s", kql, StringComparison.Ordinal);
        Assert.Contains("datetime(2026-11-09T12:00:00.0000000Z)", kql, StringComparison.Ordinal);
        Assert.Contains("FirstBefore = min(TimeGenerated), LastBefore = max(TimeGenerated)", kql, StringComparison.Ordinal);
        Assert.Contains("| order by Seen asc, Count desc | take 80", kql, StringComparison.Ordinal);
    }

    [Fact]
    public void The_new_signature_query_covers_every_application_and_skips_unstable_text_keys()
    {
        var kql = AzureKql.NewSignatures(Now.AddHours(-1), true, 14, 30);

        Assert.Contains("isnotempty(AppRoleName)", kql, StringComparison.Ordinal);
        Assert.DoesNotContain("AppRoleName ==", kql, StringComparison.Ordinal);
        Assert.Contains("SeverityLevel >= 2", kql, StringComparison.Ordinal);
        Assert.Contains("Signature !startswith \"m|\"", kql, StringComparison.Ordinal);
        Assert.Contains("join kind=leftanti", kql, StringComparison.Ordinal);
        Assert.Contains("datetime(2026-11-10T11:00:00.0000000Z)", kql, StringComparison.Ordinal);
        Assert.EndsWith("| take 30", kql, StringComparison.Ordinal);
    }

    [Fact]
    public void Rows_are_read_with_their_series_pods_and_history_in_either_array_shape()
    {
        var text = Results(
            Row("x|1", "System.InvalidOperationException", "A.B.Run", 4, Now.AddHours(-2), Now.AddMinutes(-5), "[0,1,3]", Now.AddDays(-9), Now.AddDays(-2), Now.AddDays(-20), "[\"p2\",\"p1\"]"),
            Row("x|2", "System.ArgumentException", "A.B.Go", 2, Now.AddHours(-1), Now.AddMinutes(-1), "\"[2,0]\""));

        var rows = AzureKql.ParseSignatures(text, Window, "binders-api");

        Assert.Equal(2, rows.Count);
        Assert.Equal(4, rows[0].Count);
        Assert.Equal(new[] { "p1", "p2" }, rows[0].Pods);
        Assert.Equal(Window.Buckets, rows[0].Counts.Count);
        Assert.Equal(new[] { 0, 1, 3 }, rows[0].Counts.Take(3).ToArray());
        Assert.Equal(Now.AddDays(-2), rows[0].LastBefore);
        Assert.Equal(Now.AddDays(-9), rows[0].FirstBefore);
        Assert.Contains("A.B.Run", rows[0].Sample.Message, StringComparison.Ordinal);
        Assert.Equal(new[] { 2, 0 }, rows[1].Counts.Take(2).ToArray());
        Assert.Null(rows[1].LastBefore);
        Assert.Equal(Now.AddDays(-20), AzureKql.ParseReach(text));
    }

    [Fact]
    public void The_look_back_is_the_whole_days_the_logs_reach_and_zero_when_unknown()
    {
        var start = Window.Start;
        Assert.Equal(0, AzureKql.LookbackDays(null, start));
        Assert.Equal(14, AzureKql.LookbackDays(start.AddDays(-20), start));
        Assert.Equal(9, AzureKql.LookbackDays(start.AddDays(-9.7), start));
        Assert.Equal(0, AzureKql.LookbackDays(start.AddHours(-12), start));
        Assert.Equal(0, AzureKql.LookbackDays(start.AddHours(1), start));
    }

    [Fact]
    public void Signatures_with_the_same_fingerprint_merge_and_new_ones_come_first()
    {
        var rows = AzureKql.ParseSignatures(Results(
            Row("x|1", "System.InvalidOperationException", "A.B.Run", 40, Now.AddHours(-20), Now.AddMinutes(-5), "[1,2]", Now.AddDays(-9), Now.AddDays(-3), pods: "[\"p1\"]"),
            Row("x|2", "System.InvalidOperationException", "A.B.Run", 10, Now.AddHours(-10), Now.AddMinutes(-2), "[0,5]", Now.AddDays(-12), Now.AddDays(-4), pods: "[\"p2\"]"),
            Row("x|3", "System.ArgumentException", "A.B.Go", 2, Now.AddMinutes(-30), Now.AddMinutes(-1), "[0,0]")), Window, "binders-api");

        var groups = SignatureGrouping.Build(rows, Array.Empty<LogEntry>(), Window, 14);

        Assert.Equal(2, groups.Count);
        Assert.Contains("ArgumentException", groups[0].Title, StringComparison.Ordinal);
        Assert.False(groups[0].History!.SeenBefore);

        var merged = groups[1];
        Assert.Equal(50, merged.Count);
        Assert.Equal(new[] { 1, 7 }, merged.Counts.Take(2).ToArray());
        Assert.Equal(new[] { "p1", "p2" }, merged.Pods);
        Assert.Equal(Now.AddHours(-20), merged.FirstSeen);
        Assert.Equal(Now.AddMinutes(-2), merged.LastSeen);
        Assert.Equal(Now.AddDays(-12), merged.History!.FirstBefore);
        Assert.Equal(Now.AddDays(-3), merged.History.LastBefore);
        Assert.Equal(14, merged.History.LookbackDays);
        Assert.Single(merged.Samples!);
    }

    [Fact]
    public void Samples_and_missing_series_come_from_the_newest_lines()
    {
        var rows = AzureKql.ParseSignatures(Results(Row("x|1", "System.InvalidOperationException", "A.B.Run", 3, Now.AddHours(-1), Now.AddMinutes(-5))), Window, "binders-api");
        var line = AzureKql.Compose("System.InvalidOperationException", "boom", "[{\"parsedStack\":[{\"method\":\"A.B.Run\",\"fileName\":\"/src/A/B.cs\",\"line\":7}]}]");
        var lines = new[] { Now.AddMinutes(-5), Now.AddMinutes(-15) }.Select(at => new LogEntry(at, "binders-api", "p1", "Error", line)).ToList();

        var group = Assert.Single(SignatureGrouping.Build(rows, lines, Window, 0));

        Assert.Equal(2, group.Samples!.Count);
        Assert.Equal(2, group.Counts.Sum());
        Assert.Equal(3, group.Count);
        Assert.False(group.History!.Known);
    }

    [Fact]
    public void With_a_history_new_means_not_seen_in_the_days_before_even_after_it_stopped()
    {
        var g = Group(TimeSpan.FromHours(20), TimeSpan.FromHours(5), new GroupHistory(14, null, null));
        Assert.Equal(GroupStatus.New, GroupStatuses.Of(g, Window, Now));
        Assert.NotEqual(GroupStatus.New, GroupStatuses.Of(g, Window, Now, complete: false));
    }

    [Fact]
    public void With_a_history_an_error_seen_yesterday_is_not_new_however_recent_its_first_line_today()
    {
        var g = Group(TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(1), new GroupHistory(14, Now.AddDays(-5), Now.AddDays(-1)));
        Assert.NotEqual(GroupStatus.New, GroupStatuses.Of(g, Window, Now));
        Assert.Null(DeployCorrelation.FirstSeenLink(new[] { Deploy(Now.AddMinutes(-40)) }, g, Window));
    }

    [Fact]
    public void An_error_away_for_three_days_or_more_is_back_and_linked_to_the_deployment_before_it()
    {
        var g = Group(TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(1), new GroupHistory(14, Now.AddDays(-10), Now.AddDays(-4)));
        Assert.Equal(GroupStatus.Returned, GroupStatuses.Of(g, Window, Now));
        Assert.Equal("Back", GroupStatuses.Label(GroupStatus.Returned));
        Assert.NotNull(DeployCorrelation.FirstSeenLink(new[] { Deploy(Now.AddMinutes(-40)) }, g, Window));
        Assert.Equal("back after 3 quiet days", ErrorsText.HistoryLine(g));
    }

    [Fact]
    public void An_unknown_history_falls_back_to_the_rule_of_the_window_and_still_counts_as_complete()
    {
        var g = Group(TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(1), new GroupHistory(0, null, null), count: 900);
        Assert.Equal(GroupStatus.New, GroupStatuses.Of(g, Window, Now));
        Assert.True(GroupSampling.IsComplete(new[] { g }, AzureLogsErrorSource.GroupRowLimit));
        Assert.Null(ErrorsText.HistoryLine(g));
        Assert.Null(ErrorsText.HistorySentence(g, Window));
    }

    [Fact]
    public void History_texts_say_new_back_or_since_when()
    {
        var fresh = Group(TimeSpan.FromHours(2), TimeSpan.FromMinutes(1), new GroupHistory(14, null, null));
        Assert.Equal("first time in 14 days", ErrorsText.HistoryLine(fresh));
        Assert.Contains("not seen in the 14 days before 2026-11-23 12:00 UTC", ErrorsText.HistorySentence(fresh, Window), StringComparison.Ordinal);

        var old = Group(TimeSpan.FromHours(2), TimeSpan.FromMinutes(1), new GroupHistory(9, Now.AddDays(-8), Now.AddDays(-1)));
        Assert.Null(ErrorsText.HistoryLine(old));
        Assert.Equal(Now.AddDays(-8), ErrorsText.FirstSighting(old));
        Assert.Contains("since 2026-11-16 12:00 UTC (they reach back 9 days)", ErrorsText.HistorySentence(old, Window), StringComparison.Ordinal);
        Assert.Equal(Now.AddHours(-2), ErrorsText.FirstSighting(fresh));
    }

    [Fact]
    public void New_signatures_merge_per_application_and_need_two_days_of_logs()
    {
        var rows = AzureKql.ParseSignatures(Results(
            Row("x|1", "System.InvalidOperationException", "A.B.Run", 3, Now.AddMinutes(-20), Now.AddMinutes(-2)),
            Row("x|2", "System.InvalidOperationException", "A.B.Run", 2, Now.AddMinutes(-40), Now.AddMinutes(-9)),
            Row("x|1", "System.InvalidOperationException", "A.B.Run", 1, Now.AddMinutes(-5), Now.AddMinutes(-5), app: "other-api")), null);

        Assert.Empty(SignatureGrouping.New(rows, 1));
        var found = SignatureGrouping.New(rows, 14);

        Assert.Equal(2, found.Count);
        var binders = found.Single(f => f.App == "binders-api");
        Assert.Equal(5, binders.Count);
        Assert.Equal(Now.AddMinutes(-40), binders.FirstSeen);
        Assert.Contains("InvalidOperationException", binders.Title, StringComparison.Ordinal);
    }

    [Fact]
    public void A_new_error_is_a_toast_once_and_the_first_check_is_a_baseline()
    {
        var found = new[] { new NewSignature("binders-api", "fp1", "InvalidOperationException · B.cs:7", 3, Now.AddMinutes(-12), Now.AddMinutes(-1), 14) };
        var state = WatchSources.FromNewErrors(found, Now);

        var only = Assert.Single(state);
        Assert.Equal("binders-api:fp1", only.Key);
        Assert.Equal("InvalidOperationException · B.cs:7\n3 times, first 12 min ago, not seen in the 14 days before", only.Text);

        Assert.Empty(WatchDiff.NewErrors(null, state));
        var e = Assert.Single(WatchDiff.NewErrors(Array.Empty<WatchedNewError>(), state));
        Assert.Equal(NotificationKind.NewError, e.Kind);
        Assert.Equal("new-error:binders-api:fp1", e.Key);
        Assert.Equal("binders-api", WatchDiff.AppFromErrorsUrl(e.Url));
        Assert.Equal("New error in binders-api", NotificationText.Headline(e));
        Assert.Empty(WatchDiff.NewErrors(state, state));
        Assert.True(new NotificationPrefs().IsKindEnabled(NotificationKind.NewError));
    }

    [Fact]
    public async Task The_demo_has_a_new_error_since_the_deployment_and_one_that_is_back()
    {
        var source = new DemoErrorSource(() => Now);
        var window = ErrorWindow.Default(Now);

        var binders = await source.LoadGroupsAsync("binders-api");
        var fresh = Assert.Single(binders, g => (g.Method ?? "").Contains("DocumentListMapper", StringComparison.Ordinal));
        Assert.Equal(GroupStatus.New, GroupStatuses.Of(fresh, window, Now, GroupSampling.IsComplete(binders)));

        var riser = Assert.Single(await source.LoadGroupsAsync("notifications-messagefactory"));
        Assert.Equal(GroupStatus.Returned, GroupStatuses.Of(riser, window, Now));
    }

    private static DeployedVersion Deploy(DateTimeOffset at) => new("prod", new string('a', 40), "main", "anna", at);
}

public class SignatureSourceTests
{
    private static readonly DateTimeOffset Noon = new(2026, 11, 23, 12, 0, 0, TimeSpan.Zero);

    private static AzureLogsErrorSource Source(Func<string, string> tool)
    {
        var fake = new RouteFake((r, body) =>
        {
            string id = System.Text.Json.JsonDocument.Parse(body).RootElement.TryGetProperty("id", out var i) ? i.GetInt32().ToString(CultureInfo.InvariantCulture) : "";
            if (id.Length == 0) return new HttpResponseMessage(HttpStatusCode.Accepted);
            if (body.Contains("\"initialize\"", StringComparison.Ordinal))
                return RouteFake.Json(HttpStatusCode.OK, "{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"result\":{}}");
            var text = System.Text.Json.JsonSerializer.Serialize(tool(body));
            return RouteFake.Json(HttpStatusCode.OK, "{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"result\":{\"content\":[{\"type\":\"text\",\"text\":" + text + "}]}}");
        });
        var client = new McpClient(new HttpClient(fake), "https://logs.example.com", _ => Task.FromResult("tok"));
        return new AzureLogsErrorSource(client, new AzureLogsQuery("ws", "rg", false, new[] { "binders-api" }), () => Noon);
    }

    private static string Line(DateTimeOffset at) =>
        "{\"results\":[{\"TimeGenerated\":\"" + at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)
        + "\",\"Pod\":\"p1\",\"Level\":\"Error\",\"ExceptionType\":\"System.InvalidOperationException\",\"Message\":\"boom\",\"Stack\":\"[{\\\"parsedStack\\\":[{\\\"method\\\":\\\"A.B.Run\\\",\\\"fileName\\\":\\\"/src/A/B.cs\\\",\\\"line\\\":7}]}]\"}]}";

    [Fact]
    public async Task Groups_are_counted_by_the_service_with_a_history_and_samples_from_the_lines()
    {
        var source = Source(body => body.Contains("make-series", StringComparison.Ordinal)
            ? SignatureTests.Results(SignatureTests.Row("x|1", "System.InvalidOperationException", "A.B.Run", 900, Noon.AddHours(-3), Noon.AddMinutes(-20), reach: Noon.AddDays(-30)))
            : Line(Noon.AddMinutes(-20)));

        var group = Assert.Single(await source.LoadGroupsAsync("binders-api"));

        Assert.Equal(900, group.Count);
        Assert.Equal(14, group.History!.LookbackDays);
        Assert.False(group.History.SeenBefore);
        Assert.Equal("A/B.cs", group.File);
        Assert.Single(group.Samples!);
    }

    [Fact]
    public async Task When_the_service_refuses_the_counting_query_the_groups_come_from_the_lines()
    {
        var source = Source(body => body.Contains("make-series", StringComparison.Ordinal)
            ? "{\"status\":400,\"message\":\"Unknown function make-series\"}"
            : Line(Noon.AddMinutes(-20)));

        var group = Assert.Single(await source.LoadGroupsAsync("binders-api"));

        Assert.Equal(1, group.Count);
        Assert.Null(group.History);
    }

    [Fact]
    public async Task New_signatures_are_read_for_every_application_with_how_far_the_logs_reach()
    {
        var source = Source(body => body.Contains("leftanti", StringComparison.Ordinal)
            ? SignatureTests.Results(SignatureTests.Row("x|1", "System.InvalidOperationException", "A.B.Run", 3, Noon.AddMinutes(-30), Noon.AddMinutes(-2), reach: Noon.AddDays(-6)))
            : "{\"results\":[]}");

        var found = Assert.Single(await ((IErrorSource)source).LoadNewSignaturesAsync(TimeSpan.FromHours(1)));

        Assert.Equal("binders-api", found.App);
        Assert.Equal(5, found.LookbackDays);
        Assert.Equal(3, found.Count);
    }
}
