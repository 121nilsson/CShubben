namespace Cshubben.Core.Features.Errors;

/// <summary>One kind of outgoing call (a database query, an HTTP call) that was slow or took much time in total. The text is normalised: literals are replaced with "?".</summary>
/// <param name="Type">Dependency type, for example "SQL", "Azure DocumentDB" or "HTTP".</param>
/// <param name="Target">What it was sent to, for example a database server and name.</param>
/// <param name="Requests">In how many different requests (operations) it was made.</param>
public sealed record SlowCall(string Type, string Target, string Text, int Count, double P50Ms, double P95Ms, double TotalMs, int Requests);

/// <summary>One endpoint whose slowest requests take long. <paramref name="DepMs"/> is the time its requests spent in outgoing calls they made themselves.</summary>
public sealed record SlowRequest(string Name, int Count, double P50Ms, double P95Ms, double TotalMs, double DepMs = 0);

/// <summary>
/// The same call made many times inside one request: the signature of a query in a loop (N+1) or of a missing batch.
/// </summary>
/// <param name="Request">The request (operation) that makes the calls.</param>
/// <param name="Requests">How many requests made at least <see cref="AzureKql.RepeatThreshold"/> of them.</param>
/// <param name="AvgCalls">Calls per such request, on average.</param>
/// <param name="MaxCalls">Calls in the worst request.</param>
/// <param name="AvgMs">Time spent in these calls per such request, on average.</param>
public sealed record RepeatedCall(string Request, string Type, string Target, string Text, int Requests, double AvgCalls, int MaxCalls, double AvgMs);

/// <summary>
/// A call or an endpoint that is slower than in the same 24 hours a week ago. <paramref name="AddedMs"/> is the time the slowdown cost:
/// (average now - average then) × calls now.
/// </summary>
/// <param name="Kind">"call" (a dependency) or "endpoint" (a request).</param>
/// <param name="Name">The normalised call text, or the endpoint name.</param>
public sealed record SlowRegression(
    string Kind,
    string Type,
    string Target,
    string Name,
    int CountNow,
    int CountBefore,
    double AvgNowMs,
    double AvgBeforeMs,
    double P95NowMs,
    double P95BeforeMs,
    double AddedMs);

/// <summary>What the logs say about slowness in one application over the last 24 hours.</summary>
/// <param name="Supported">False when the log source has no timing data (only Application Insights through Azure Monitor has).</param>
/// <param name="Problems">Parts that could not be read, so a missing table does not hide the rest.</param>
public sealed record PerformanceReport(
    bool Supported,
    IReadOnlyList<SlowCall> Calls,
    IReadOnlyList<SlowRequest> Requests,
    IReadOnlyList<RepeatedCall> Repeats,
    IReadOnlyList<string> Problems,
    IReadOnlyList<SlowRegression>? Regressions = null)
{
    /// <summary>What got slower than a week ago, most time added first; empty when not read.</summary>
    public IReadOnlyList<SlowRegression> Slower => Regressions ?? Array.Empty<SlowRegression>();

    public static readonly PerformanceReport NotSupported = new(
        false, Array.Empty<SlowCall>(), Array.Empty<SlowRequest>(), Array.Empty<RepeatedCall>(), Array.Empty<string>());

    public bool IsEmpty => Calls.Count == 0 && Requests.Count == 0 && Repeats.Count == 0 && Slower.Count == 0;
}
