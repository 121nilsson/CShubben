using System.Globalization;
using System.Text.Json;

namespace Cshubben.Core.Features.Errors;

// Slow calls: the dependency and request tables of Application Insights in the same workspace as the errors.
public static partial class AzureKql
{
    /// <summary>A kind of call is listed when its slowest 5 % take at least this long (milliseconds)...</summary>
    public const double SlowCallMs = 100;

    /// <summary>...or when all calls of that kind together took at least this long (milliseconds).</summary>
    public const double HeavyTotalMs = 30_000;

    /// <summary>An endpoint is listed when its slowest 5 % of requests take at least this long (milliseconds).</summary>
    public const double SlowRequestMs = 500;

    /// <summary>Calls of one kind inside one request from which it counts as repeated.</summary>
    public const int RepeatThreshold = 10;

    /// <summary>The most rows of each list.</summary>
    public const int PerformanceRows = 15;

    // The call text with GUIDs, ports, string literals and numbers replaced, so the same call with other values is one row.
    // (The Type column of a workspace table is the table name; the kind of call is DependencyType.)
    private const string Normalised = """
        replace_regex(replace_regex(replace_regex(replace_regex(replace_regex(substring(tostring(Data), 0, 400),
        @"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}", "{id}"),
        @"(//[^/:]+):\d+", @"\1"),
        @"'[^']*'", "?"),
        @"\b\d+\b", "?"),
        @"\s+", " ")
        """;

    private static string Scope(string table, ErrorWindow window, string app) =>
        table + " | where TimeGenerated >= " + Time(window.Start) + " and TimeGenerated < " + Time(window.End)
        + " and AppRoleName == " + Quote(app);

    private static string RowCap(int limit) => Math.Clamp(limit, 1, 100).ToString(CultureInfo.InvariantCulture);

    /// <summary>Outgoing calls (database, HTTP) grouped by kind, the ones that cost the most time first.</summary>
    public static string SlowCalls(ErrorWindow window, string app, int limit) =>
        Scope("AppDependencies", window, app)
        + " | extend Text = " + Normalised.ReplaceLineEndings("")
        + " | summarize Count = count(), P50 = percentile(DurationMs, 50), P95 = percentile(DurationMs, 95), Total = sum(DurationMs), Requests = dcount(OperationId)"
        + " by Type = DependencyType, Target, Text"
        + " | where P95 >= " + SlowCallMs.ToString(CultureInfo.InvariantCulture) + " or Total >= " + HeavyTotalMs.ToString(CultureInfo.InvariantCulture)
        + " | top " + RowCap(limit) + " by Total desc";

    /// <summary>
    /// Endpoints with a slow tail, the slowest first, with the time their requests spent in outgoing calls. A call belongs to a request
    /// when its <c>ParentId</c> is the request's <c>Id</c>, so only the calls the request made itself are counted; calls that run in
    /// parallel can add up to more than the request took.
    /// </summary>
    public static string SlowRequests(ErrorWindow window, string app, int limit) =>
        Scope("AppRequests", window, app)
        + " | project Id, Name, DurationMs"
        + " | join kind=leftouter (" + Scope("AppDependencies", window, app) + " | summarize DepMs = sum(DurationMs) by ParentId) on $left.Id == $right.ParentId"
        + " | summarize Count = count(), P50 = percentile(DurationMs, 50), P95 = percentile(DurationMs, 95), Total = sum(DurationMs), DepMs = sum(DepMs) by Name"
        + " | where Count >= 5 and P95 >= " + SlowRequestMs.ToString(CultureInfo.InvariantCulture)
        + " | top " + RowCap(limit) + " by P95 desc";

    /// <summary>
    /// The same call made <see cref="RepeatThreshold"/> times or more in one request, the ones that cost the most time first.
    /// The request is named from <c>AppRequests</c>, because dependencies of a background job (Service Bus) have no operation name.
    /// One name per operation (the first request), or an operation with two requests would be counted twice.
    /// </summary>
    public static string RepeatedCalls(ErrorWindow window, string app, int limit) =>
        Scope("AppDependencies", window, app)
        + " | extend Text = " + Normalised.ReplaceLineEndings("")
        + " | summarize Calls = count(), Ms = sum(DurationMs) by OperationId, OperationName, Type = DependencyType, Target, Text"
        + " | where Calls >= " + RepeatThreshold.ToString(CultureInfo.InvariantCulture)
        + " | join kind=leftouter (" + Scope("AppRequests", window, app) + " | summarize arg_min(TimeGenerated, Name) by OperationId | project OperationId, RequestName = Name) on OperationId"
        + " | extend Request = coalesce(RequestName, OperationName)"
        + " | summarize Requests = count(), AvgCalls = avg(Calls), MaxCalls = max(Calls), AvgMs = avg(Ms), Total = sum(Ms) by Request, Type, Target, Text"
        + " | top " + RowCap(limit) + " by Total desc";

    /// <summary>What "a week ago" is for <see cref="CallRegressions"/> and <see cref="RequestRegressions"/>: the same hours, so the time of day and week match.</summary>
    public static readonly TimeSpan RegressionShift = TimeSpan.FromDays(7);

    /// <summary>Fewest calls in each period for a comparison to count (fewer is noise).</summary>
    public const int RegressionMinCount = 20;

    /// <summary>The p95 must have grown by at least this factor...</summary>
    public const double RegressionFactor = 1.25;

    /// <summary>...and by at least this many milliseconds (calls), or <see cref="RegressionMinRequestMs"/> (endpoints).</summary>
    public const double RegressionMinCallMs = 50;

    public const double RegressionMinRequestMs = 100;

    private static string WeekAgo(string table, ErrorWindow window, string app) =>
        table + " | where TimeGenerated >= " + Time(window.Start - RegressionShift) + " and TimeGenerated < " + Time(window.End - RegressionShift)
        + " and AppRoleName == " + Quote(app);

    /// <summary>
    /// Calls (normalised text) whose p95 grew compared with the same 24 hours a week ago, ranked by the time the slowdown added. Only
    /// calls made in both periods are compared: a new call is not a regression.
    /// </summary>
    public static string CallRegressions(ErrorWindow window, string app, int limit)
    {
        string Side(string scope, string suffix) =>
            scope + " | extend Text = " + Normalised.ReplaceLineEndings("")
            + " | summarize Count" + suffix + " = count(), Avg" + suffix + " = avg(DurationMs), P95" + suffix + " = percentile(DurationMs, 95) by Type = DependencyType, Target, Name = Text";
        return "let now = " + Side(Scope("AppDependencies", window, app), "Now") + ";"
            + " let before = " + Side(WeekAgo("AppDependencies", window, app), "Before") + ";"
            + Compare("call", RegressionMinCallMs, limit);
    }

    /// <summary>Endpoints whose p95 grew compared with the same 24 hours a week ago, as <see cref="CallRegressions"/>.</summary>
    public static string RequestRegressions(ErrorWindow window, string app, int limit)
    {
        string Side(string scope, string suffix) =>
            scope + " | summarize Count" + suffix + " = count(), Avg" + suffix + " = avg(DurationMs), P95" + suffix + " = percentile(DurationMs, 95) by Name"
            + " | extend Type = \"\", Target = \"\"";
        return "let now = " + Side(Scope("AppRequests", window, app), "Now") + ";"
            + " let before = " + Side(WeekAgo("AppRequests", window, app), "Before") + ";"
            + Compare("endpoint", RegressionMinRequestMs, limit);
    }

    private static string Compare(string kind, double minMs, int limit) =>
        " now | join kind=inner before on Type, Target, Name"
        + " | extend AddedMs = (AvgNow - AvgBefore) * CountNow, Kind = \"" + kind + "\""
        + " | where CountNow >= " + RegressionMinCount.ToString(CultureInfo.InvariantCulture) + " and CountBefore >= " + RegressionMinCount.ToString(CultureInfo.InvariantCulture)
        + " and P95Now >= " + RegressionFactor.ToString(CultureInfo.InvariantCulture) + " * P95Before"
        + " and P95Now - P95Before >= " + minMs.ToString(CultureInfo.InvariantCulture) + " and AddedMs > 0"
        + " | top " + RowCap(limit) + " by AddedMs desc"
        + " | project Kind, Type, Target, Name, CountNow, CountBefore, AvgNow, AvgBefore, P95Now, P95Before, AddedMs";

    public static IReadOnlyList<SlowRegression> ParseRegressions(string text)
    {
        var list = new List<SlowRegression>();
        foreach (var row in Rows(text))
        {
            var name = Str(row, "Name");
            if (string.IsNullOrWhiteSpace(name)) continue;
            list.Add(new SlowRegression(
                Str(row, "Kind") ?? "call", Str(row, "Type") ?? "", Str(row, "Target") ?? "", name.Trim(),
                Whole(row, "CountNow"), Whole(row, "CountBefore"), Num(row, "AvgNow"), Num(row, "AvgBefore"), Num(row, "P95Now"), Num(row, "P95Before"), Num(row, "AddedMs")));
        }

        return list;
    }

    public static IReadOnlyList<SlowCall> ParseSlowCalls(string text)
    {
        var list = new List<SlowCall>();
        foreach (var row in Rows(text))
        {
            var query = Str(row, "Text");
            if (string.IsNullOrWhiteSpace(query)) continue;
            list.Add(new SlowCall(
                Str(row, "Type") ?? "", Str(row, "Target") ?? "", query.Trim(),
                Whole(row, "Count"), Num(row, "P50"), Num(row, "P95"), Num(row, "Total"), Whole(row, "Requests")));
        }

        return list;
    }

    public static IReadOnlyList<SlowRequest> ParseSlowRequests(string text)
    {
        var list = new List<SlowRequest>();
        foreach (var row in Rows(text))
        {
            var name = Str(row, "Name");
            if (string.IsNullOrWhiteSpace(name)) continue;
            list.Add(new SlowRequest(name.Trim(), Whole(row, "Count"), Num(row, "P50"), Num(row, "P95"), Num(row, "Total"), Num(row, "DepMs")));
        }

        return list;
    }

    public static IReadOnlyList<RepeatedCall> ParseRepeatedCalls(string text)
    {
        var list = new List<RepeatedCall>();
        foreach (var row in Rows(text))
        {
            var query = Str(row, "Text");
            if (string.IsNullOrWhiteSpace(query)) continue;
            list.Add(new RepeatedCall(
                Str(row, "Request") ?? "", Str(row, "Type") ?? "", Str(row, "Target") ?? "", query.Trim(),
                Whole(row, "Requests"), Num(row, "AvgCalls"), Whole(row, "MaxCalls"), Num(row, "AvgMs")));
        }

        return list;
    }

    private static double Num(JsonElement row, string name) => TryNumber(row, name, out var n) ? n : 0;

    private static int Whole(JsonElement row, string name) => (int)Math.Min(int.MaxValue, Math.Max(0, Num(row, name)));
}
