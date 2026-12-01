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

    // The call text with string and number literals replaced by "?", so the same query with other values is one row.
    private const string Normalised =
        "replace_regex(replace_regex(substring(tostring(Data), 0, 400), @\"'[^']*'\", \"?\"), @\"\\b\\d+\\b\", \"?\")";

    private static string Scope(string table, ErrorWindow window, string app) =>
        table + " | where TimeGenerated >= " + Time(window.Start) + " and TimeGenerated < " + Time(window.End)
        + " and AppRoleName == " + Quote(app);

    private static string RowCap(int limit) => Math.Clamp(limit, 1, 100).ToString(CultureInfo.InvariantCulture);

    /// <summary>Outgoing calls (database, HTTP) grouped by kind, the ones that cost the most time first.</summary>
    public static string SlowCalls(ErrorWindow window, string app, int limit) =>
        Scope("AppDependencies", window, app)
        + " | extend Text = " + Normalised
        + " | summarize Count = count(), P50 = percentile(DurationMs, 50), P95 = percentile(DurationMs, 95), Total = sum(DurationMs), Requests = dcount(OperationId)"
        + " by Type, Target, Text"
        + " | where P95 >= " + SlowCallMs.ToString(CultureInfo.InvariantCulture) + " or Total >= " + HeavyTotalMs.ToString(CultureInfo.InvariantCulture)
        + " | top " + RowCap(limit) + " by Total desc";

    /// <summary>Endpoints with a slow tail, the slowest first.</summary>
    public static string SlowRequests(ErrorWindow window, string app, int limit) =>
        Scope("AppRequests", window, app)
        + " | summarize Count = count(), P50 = percentile(DurationMs, 50), P95 = percentile(DurationMs, 95), Total = sum(DurationMs) by Name"
        + " | where Count >= 5 and P95 >= " + SlowRequestMs.ToString(CultureInfo.InvariantCulture)
        + " | top " + RowCap(limit) + " by P95 desc";

    /// <summary>The same call made <see cref="RepeatThreshold"/> times or more in one request, the ones that cost the most time first.</summary>
    public static string RepeatedCalls(ErrorWindow window, string app, int limit) =>
        Scope("AppDependencies", window, app)
        + " | extend Text = " + Normalised
        + " | summarize Calls = count(), Ms = sum(DurationMs) by OperationId, OperationName, Type, Target, Text"
        + " | where Calls >= " + RepeatThreshold.ToString(CultureInfo.InvariantCulture)
        + " | summarize Requests = count(), AvgCalls = avg(Calls), MaxCalls = max(Calls), AvgMs = avg(Ms), Total = sum(Ms) by OperationName, Type, Target, Text"
        + " | top " + RowCap(limit) + " by Total desc";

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
            list.Add(new SlowRequest(name.Trim(), Whole(row, "Count"), Num(row, "P50"), Num(row, "P95"), Num(row, "Total")));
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
                Str(row, "OperationName") ?? "", Str(row, "Type") ?? "", Str(row, "Target") ?? "", query.Trim(),
                Whole(row, "Requests"), Num(row, "AvgCalls"), Whole(row, "MaxCalls"), Num(row, "AvgMs")));
        }

        return list;
    }

    private static double Num(JsonElement row, string name) => TryNumber(row, name, out var n) ? n : 0;

    private static int Whole(JsonElement row, string name) => (int)Math.Min(int.MaxValue, Math.Max(0, Num(row, name)));
}
