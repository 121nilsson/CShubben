using System.Globalization;
using System.Text;
using Cshubben.Core.Shared;

namespace Cshubben.Core.Features.Errors;

/// <summary>Which lists of a <see cref="PerformanceReport"/> to print.</summary>
public enum PerformanceSection
{
    All,
    Queries,
    Requests,
    Repeats,
}

/// <summary>
/// A <see cref="PerformanceReport"/> as plain text, for the copied summary and for Claude's lookup tool. Call text is redacted and cut,
/// so a literal that slipped through normalisation never leaves the app.
/// </summary>
public static class PerformanceText
{
    private const int MaxQueryChars = 300;

    public static string Duration(double ms) =>
        ms < 1000 ? ms.ToString("0", CultureInfo.InvariantCulture) + " ms"
        : ms < 60_000 ? (ms / 1000).ToString("0.0", CultureInfo.InvariantCulture) + " s"
        : (ms / 60_000).ToString("0.0", CultureInfo.InvariantCulture) + " min";

    private static string N(double n) => n.ToString("N0", CultureInfo.InvariantCulture);

    /// <summary>"1 call", "12 calls".</summary>
    public static string Count(double n, string noun) => N(n) + " " + noun + (Math.Round(n) == 1 ? "" : "s");

    /// <summary>One line that says what a call is: "SQL · server/db".</summary>
    public static string Kind(string type, string target) =>
        string.IsNullOrWhiteSpace(target) ? (type.Length == 0 ? "call" : type) : (type.Length == 0 ? target : type + " · " + target);

    public static string Query(string text) => ToolArgs.Cut(LogRedactor.Redact(text).Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal), MaxQueryChars);

    public static string Report(PerformanceReport report, string app, PerformanceSection section = PerformanceSection.All, int limit = AzureKql.PerformanceRows)
    {
        var rows = Math.Clamp(limit, 1, 100);
        var sb = new StringBuilder();
        sb.Append("Slow calls of ").Append(app).Append(", last 24 hours (Application Insights). Literals in query text are replaced with \"?\".\n");

        if (!report.Supported)
        {
            return sb.Append("The log source has no timing data: only Azure Monitor with Application Insights has.\n").ToString();
        }

        var any = false;
        if (section is PerformanceSection.All or PerformanceSection.Queries && report.Calls.Count > 0)
        {
            any |= report.Calls.Count > 0;
            if (report.Calls.Count > 0)
            {
                sb.Append("\nSlow or heavy calls (database queries and other dependencies), most total time first:\n");
                foreach (var c in report.Calls.Take(rows))
                {
                    sb.Append("- ").Append(Kind(c.Type, c.Target)).Append(": ").Append(Count(c.Count, "call")).Append(" in ").Append(Count(c.Requests, "request"))
                        .Append(", p50 ").Append(Duration(c.P50Ms)).Append(", p95 ").Append(Duration(c.P95Ms))
                        .Append(", ").Append(Duration(c.TotalMs)).Append(" in total\n    ").Append(Query(c.Text)).Append('\n');
                }
            }
        }

        if (section is PerformanceSection.All or PerformanceSection.Requests && report.Requests.Count > 0)
        {
            any |= report.Requests.Count > 0;
            if (report.Requests.Count > 0)
            {
                sb.Append("\nEndpoints with a slow tail (p95 of at least ").Append(Duration(AzureKql.SlowRequestMs)).Append("), slowest first:\n");
                foreach (var r in report.Requests.Take(rows))
                {
                    sb.Append("- ").Append(ToolArgs.Cut(r.Name, 160)).Append(": ").Append(Count(r.Count, "request")).Append(", p50 ").Append(Duration(r.P50Ms))
                        .Append(", p95 ").Append(Duration(r.P95Ms)).Append(", ").Append(Duration(r.TotalMs)).Append(" in total\n");
                }
            }
        }

        if (section is PerformanceSection.All or PerformanceSection.Repeats && report.Repeats.Count > 0)
        {
            any |= report.Repeats.Count > 0;
            if (report.Repeats.Count > 0)
            {
                sb.Append("\nThe same call made ").Append(AzureKql.RepeatThreshold).Append(" times or more inside one request (a loop or a missing batch), most total time first:\n");
                foreach (var r in report.Repeats.Take(rows))
                {
                    sb.Append("- ").Append(ToolArgs.Cut(r.Request, 120)).Append(" makes ").Append(Kind(r.Type, r.Target)).Append(" about ")
                        .Append(N(Math.Round(r.AvgCalls))).Append(" times per request (worst ").Append(N(r.MaxCalls)).Append("), ")
                        .Append(Duration(r.AvgMs)).Append(" per request, in ").Append(Count(r.Requests, "request")).Append("\n    ")
                        .Append(Query(r.Text)).Append('\n');
                }
            }
        }

        if (!any) sb.Append("\nNothing slow found: no call with a p95 of ").Append(Duration(AzureKql.SlowCallMs)).Append(" or more, no endpoint with a p95 of ")
            .Append(Duration(AzureKql.SlowRequestMs)).Append(" or more and no repeated calls, or the application sends no dependency telemetry.\n");

        foreach (var problem in report.Problems) sb.Append("\nCould not read: ").Append(ToolArgs.Cut(problem, 200)).Append('\n');
        return sb.ToString();
    }
}
