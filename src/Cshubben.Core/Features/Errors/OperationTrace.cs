using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cshubben.Core.Shared;

namespace Cshubben.Core.Features.Errors;

/// <summary>One thing that happened inside a request: the request itself, a call it made, an exception or a log line.</summary>
/// <param name="Kind">"request", "dependency", "exception" or "trace".</param>
/// <param name="Name">The endpoint, the call, the exception type or the log level.</param>
/// <param name="Detail">The URL, the call text, the exception message or the log message.</param>
public sealed record OperationStep(
    DateTimeOffset At,
    string Kind,
    string App,
    string Name,
    double? DurationMs,
    bool? Success,
    string Result,
    string Target,
    string Detail);

/// <summary>Everything Application Insights recorded for one operation (one request and what it caused), oldest first.</summary>
public sealed record OperationTrace(string OperationId, IReadOnlyList<OperationStep> Steps)
{
    public bool IsEmpty => Steps.Count == 0;
}

/// <summary>Operation ids as Application Insights writes them (W3C trace ids: 32 hex characters; older ones are shorter).</summary>
public static class OperationIds
{
    private static readonly Regex Valid = new("^[A-Za-z0-9._|\\-]{8,64}$", RegexOptions.CultureInvariant);

    public static bool IsValid(string? id) => !string.IsNullOrEmpty(id) && Valid.IsMatch(id);
}

public static partial class AzureKql
{
    /// <summary>The most steps read for one operation.</summary>
    public const int OperationRows = 300;

    /// <summary>How far from the error the operation is looked for (a request is short; the time filter keeps the query cheap).</summary>
    public static readonly TimeSpan OperationReach = TimeSpan.FromHours(1);

    /// <summary>
    /// Every request, call, exception and log line of one operation, in every application of the workspace, oldest first.
    /// <paramref name="operationId"/> must pass <see cref="OperationIds.IsValid"/>.
    /// </summary>
    public static string Operation(string operationId, DateTimeOffset around, int limit = OperationRows)
    {
        if (!OperationIds.IsValid(operationId)) throw new ArgumentException("Not an operation id.", nameof(operationId));
        var filter = " | where TimeGenerated >= " + Time(around - OperationReach) + " and TimeGenerated < " + Time(around + OperationReach)
            + " and OperationId == " + Quote(operationId);
        return "union"
            + " (AppRequests" + filter
            + " | project TimeGenerated, Kind = \"request\", App = AppRoleName, Name, DurationMs, Success, Result = ResultCode, Target = \"\", Detail = Url),"
            + " (AppDependencies" + filter
            + " | project TimeGenerated, Kind = \"dependency\", App = AppRoleName, Name, DurationMs, Success, Result = ResultCode, Target, Detail = substring(tostring(Data), 0, 300)),"
            + " (AppExceptions" + filter
            + " | project TimeGenerated, Kind = \"exception\", App = AppRoleName, Name = ExceptionType, DurationMs = real(null), Success = false, Result = \"\", Target = \"\", Detail = OuterMessage),"
            + " (AppTraces" + filter
            + " | project TimeGenerated, Kind = \"trace\", App = AppRoleName,"
            + " Name = case(SeverityLevel >= 4, \"Critical\", SeverityLevel == 3, \"Error\", SeverityLevel == 2, \"Warning\", SeverityLevel == 1, \"Information\", \"Verbose\"),"
            + " DurationMs = real(null), Success = bool(null), Result = \"\", Target = \"\", Detail = substring(Message, 0, 500))"
            + " | extend UnixMs = datetime_diff('millisecond', TimeGenerated, datetime(1970-01-01))"
            + " | top " + Math.Clamp(limit, 1, 1000).ToString(CultureInfo.InvariantCulture) + " by TimeGenerated asc";
    }

    public static OperationTrace ParseOperation(string text, string operationId)
    {
        var steps = new List<OperationStep>();
        foreach (var row in Rows(text))
        {
            if (!TryRowTime(row, out var at)) continue;
            double? duration = TryNumber(row, "DurationMs", out var ms) ? ms : null;
            bool? success = row.TryGetProperty("Success", out var s)
                ? s.ValueKind switch
                {
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    JsonValueKind.String when bool.TryParse(s.GetString(), out var b) => b,
                    _ => null,
                }
                : null;
            steps.Add(new OperationStep(
                at, Str(row, "Kind") ?? "", Str(row, "App") ?? "", Str(row, "Name") ?? "", duration, success,
                Str(row, "Result") ?? "", Str(row, "Target") ?? "", Str(row, "Detail") ?? ""));
        }

        return new OperationTrace(operationId, steps.OrderBy(x => x.At).ToList());
    }
}

/// <summary>An operation as lines of text, for the page and for Claude. Log text is redacted and cut.</summary>
public static class OperationText
{
    private const int MaxDetail = 200;

    /// <summary>"+1.2 s" from the first step.</summary>
    public static string Offset(OperationStep step, DateTimeOffset start)
    {
        var ms = Math.Max(0, (step.At - start).TotalMilliseconds);
        return "+" + PerformanceText.Duration(ms);
    }

    /// <summary>"request GET /api/x · binders-api · 1.8 s · 500 · failed".</summary>
    public static string Line(OperationStep step)
    {
        var parts = new List<string> { step.Kind + " " + ToolArgs.Cut(step.Name, 120) };
        if (step.App.Length > 0) parts.Add(step.App);
        if (step.Target.Length > 0 && step.Kind == "dependency") parts.Add(ToolArgs.Cut(step.Target, 80));
        if (step.DurationMs is { } ms) parts.Add(PerformanceText.Duration(ms));
        if (step.Result.Length > 0) parts.Add(step.Result);
        if (step.Success == false && step.Kind is "request" or "dependency") parts.Add("failed");
        return string.Join(" · ", parts);
    }

    public static string Detail(OperationStep step) =>
        ToolArgs.Cut(LogRedactor.Redact(step.Detail).Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal).Trim(), MaxDetail);

    /// <summary>The whole operation as text, at most <paramref name="max"/> steps.</summary>
    public static string Describe(OperationTrace trace, int max = 80)
    {
        ArgumentNullException.ThrowIfNull(trace);
        var sb = new StringBuilder();
        sb.Append("Operation ").Append(trace.OperationId).Append(": ");
        if (trace.IsEmpty) return sb.Append("nothing recorded within an hour of the error (or the workspace keeps no request telemetry).\n").ToString();

        var start = trace.Steps[0].At;
        var apps = trace.Steps.Select(s => s.App).Where(a => a.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        sb.Append(trace.Steps.Count.ToString(CultureInfo.InvariantCulture)).Append(" steps from ").Append(start.UtcDateTime.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture))
            .Append(" UTC across ").Append(string.Join(", ", apps)).Append(".\n");
        foreach (var step in trace.Steps.Take(max))
        {
            sb.Append(Offset(step, start)).Append(' ').Append(Line(step));
            var detail = Detail(step);
            if (detail.Length > 0) sb.Append("\n    ").Append(detail);
            sb.Append('\n');
        }

        if (trace.Steps.Count > max) sb.Append("(and ").Append((trace.Steps.Count - max).ToString(CultureInfo.InvariantCulture)).Append(" more steps)\n");
        return sb.ToString();
    }
}
