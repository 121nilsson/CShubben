using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Cshubben.Core.Features.Errors;

/// <summary>What to read from the Azure Monitor workspace. The caller builds it from the settings.</summary>
/// <param name="Workspace">Name or id of the Log Analytics workspace.</param>
/// <param name="ResourceGroup">Resource group of the workspace.</param>
/// <param name="IncludeWarnings">Also read warnings, not only errors.</param>
/// <param name="KnownApps">Applications to show even when they had no errors.</param>
public sealed record AzureLogsQuery(string Workspace, string ResourceGroup, bool IncludeWarnings, IReadOnlyList<string> KnownApps);

/// <summary>
/// KQL for Application Insights data in a Log Analytics workspace, and the reading of the rows that come back.
/// Pure, so the queries and the parsing are tested without a network. The application name is <c>AppRoleName</c>;
/// errors are <c>AppExceptions</c> plus <c>AppTraces</c> at severity Error (3) or higher (Warning is 2).
/// </summary>
public static partial class AzureKql
{
    public const string ToolName = "monitor_workspace_log_query";

    public static string Quote(string value) =>
        "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal).Replace("\r", "\\r", StringComparison.Ordinal) + "\"";

    private static string Time(DateTimeOffset at) =>
        "datetime(" + at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture) + ")";

    private static int MinSeverity(bool includeWarnings) => includeWarnings ? 2 : 3;

    /// <summary>Error counts per application and bucket for the whole window, one query for all applications.</summary>
    public static string ErrorCounts(ErrorWindow window, bool includeWarnings) =>
        "union (AppTraces | where SeverityLevel >= " + MinSeverity(includeWarnings).ToString(CultureInfo.InvariantCulture)
        + " | project TimeGenerated, AppRoleName), (AppExceptions | project TimeGenerated, AppRoleName)"
        + " | where TimeGenerated >= " + Time(window.Start) + " and TimeGenerated < " + Time(window.End)
        + " and isnotempty(AppRoleName)"
        + " | summarize n = count() by AppRoleName, bucket = bin(TimeGenerated, "
        + ((long)window.Step.TotalSeconds).ToString(CultureInfo.InvariantCulture) + "s)";

    /// <summary>
    /// How many hours back the tool must look to reach the start of <paramref name="window"/>, with an hour to spare. The tool only
    /// looks as far back as it is told to (25 hours by default), so anything older needs this.
    /// </summary>
    public static int LookbackHours(DateTimeOffset now, ErrorWindow window) =>
        Math.Max(1, (int)Math.Ceiling((now - window.Start).TotalHours)) + 1;

    /// <summary>How many log rows of any kind exist in the window, to tell "no errors" from "no logs".</summary>
    public static string LogCount(ErrorWindow window) =>
        "AppTraces | where TimeGenerated >= " + Time(window.Start) + " and TimeGenerated < " + Time(window.End)
        + " | summarize n = count()";

    /// <summary>The number in the first row of a <c>summarize n = count()</c> answer; 0 when there is no row.</summary>
    public static long ParseCount(string text)
    {
        var rows = Rows(text);
        return rows.Count > 0 && TryNumber(rows[0], "n", out var n) ? (long)n : 0;
    }

    /// <summary>The newest error rows of one application, with the exception's stack as JSON for <see cref="ParseLines"/>.</summary>
    public static string ErrorLines(ErrorWindow window, string app, bool includeWarnings, int limit) =>
        "union"
        + " (AppExceptions | where AppRoleName == " + Quote(app)
        + " | project TimeGenerated, Pod = AppRoleInstance, Level = \"Error\", ExceptionType, Message = OuterMessage, Stack = tostring(Details), OperationId),"
        + " (AppTraces | where AppRoleName == " + Quote(app) + " and SeverityLevel >= " + MinSeverity(includeWarnings).ToString(CultureInfo.InvariantCulture)
        + " | project TimeGenerated, Pod = AppRoleInstance, Level = iff(SeverityLevel >= 3, \"Error\", \"Warning\"), ExceptionType = \"\", Message, Stack = \"\", OperationId)"
        + " | where TimeGenerated >= " + Time(window.Start) + " and TimeGenerated < " + Time(window.End)
        + " | extend UnixMs = datetime_diff('millisecond', TimeGenerated, datetime(1970-01-01))"
        + " | top " + Math.Clamp(limit, 1, 1000).ToString(CultureInfo.InvariantCulture) + " by TimeGenerated desc";

    /// <summary>
    /// Every trace of one application, of any severity, plus its exceptions, between two moments, oldest first; of one instance when
    /// <paramref name="pod"/> is given. Exceptions come without their stack: the error that is being analysed is given in full elsewhere.
    /// </summary>
    public static string AroundLines(DateTimeOffset from, DateTimeOffset to, string app, string? pod, int limit)
    {
        var instance = string.IsNullOrEmpty(pod) ? "" : " and AppRoleInstance == " + Quote(pod);
        return "union"
            + " (AppExceptions | where AppRoleName == " + Quote(app) + instance
            + " | project TimeGenerated, Pod = AppRoleInstance, Level = \"Error\", ExceptionType, Message = OuterMessage, Stack = \"\", OperationId),"
            + " (AppTraces | where AppRoleName == " + Quote(app) + instance
            + " | project TimeGenerated, Pod = AppRoleInstance,"
            + " Level = case(SeverityLevel >= 4, \"Critical\", SeverityLevel == 3, \"Error\", SeverityLevel == 2, \"Warning\", SeverityLevel == 1, \"Information\", \"Verbose\"),"
            + " ExceptionType = \"\", Message, Stack = \"\", OperationId)"
            + " | where TimeGenerated >= " + Time(from) + " and TimeGenerated < " + Time(to)
            + " | extend UnixMs = datetime_diff('millisecond', TimeGenerated, datetime(1970-01-01))"
            + " | top " + Math.Clamp(limit, 1, 1000).ToString(CultureInfo.InvariantCulture) + " by TimeGenerated asc";
    }

    /// <summary>The rows of a tool answer: <c>{"results":[...]}</c> or a bare array.</summary>
    public static IReadOnlyList<JsonElement> Rows(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            var array = root.ValueKind == JsonValueKind.Array
                ? root
                : root.ValueKind == JsonValueKind.Object && root.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Array
                    ? results
                    : default;
            if (array.ValueKind != JsonValueKind.Array)
            {
                // The service reports failures as {"status":4xx,"message":...}.
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("status", out var status)
                    && status.ValueKind == JsonValueKind.Number && status.GetInt32() >= 400)
                    throw new LogsHttpException(status.GetInt32(), root.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? LokiParser.Shorten(m.GetString()) : null);
                throw new LogsException(Unreadable);
            }

            return array.EnumerateArray().Select(e => e.Clone()).ToList();
        }
        catch (JsonException)
        {
            throw new LogsException(Unreadable);
        }
    }

    private const string Unreadable = "The log service returned an answer that could not be read.";

    /// <summary>Dense counts per application from the rows of <see cref="ErrorCounts"/>.</summary>
    public static IReadOnlyList<ErrorSeries> ParseCounts(string text, ErrorWindow window)
    {
        var perApp = new Dictionary<string, int[]>(StringComparer.Ordinal);
        foreach (var row in Rows(text))
        {
            var app = Str(row, "AppRoleName");
            if (string.IsNullOrWhiteSpace(app)) continue;
            if (!TryTime(Str(row, "bucket"), out var at)) continue;
            var index = window.IndexOf(at);
            if (index < 0) continue;
            if (!TryNumber(row, "n", out var n) || n <= 0) continue;

            if (!perApp.TryGetValue(app, out var counts))
            {
                counts = new int[window.Buckets];
                perApp[app] = counts;
            }

            counts[index] += (int)Math.Min(n, int.MaxValue);
        }

        return perApp
            .OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => new ErrorSeries(p.Key, p.Value))
            .ToList();
    }

    /// <summary>Log lines in the shape <see cref="ErrorFingerprints"/> reads, oldest first.</summary>
    public static IReadOnlyList<LogEntry> ParseLines(string text, string app)
    {
        var entries = new List<LogEntry>();
        foreach (var row in Rows(text))
        {
            if (!TryRowTime(row, out var at)) continue;
            var message = Compose(Str(row, "ExceptionType"), Str(row, "Message"), Str(row, "Stack"));
            entries.Add(new LogEntry(at, app, Str(row, "Pod") ?? "", Str(row, "Level") ?? "Error", message, OperationOf(row)));
        }

        return entries.OrderBy(e => e.At).ToList();
    }

    /// <summary>
    /// The text of one error as a .NET log would print it: the message, then the exception line and one "at" line per stack frame.
    /// Application Insights keeps the stack as JSON (<c>[{"parsedStack":[{"method":..,"fileName":..,"line":..}]}]</c>).
    /// </summary>
    public static string Compose(string? exceptionType, string? message, string? stackJson)
    {
        var text = new StringBuilder();
        var outer = (message ?? "").Trim();
        if (string.IsNullOrEmpty(exceptionType)) return outer;

        if (outer.Length > 0) text.Append(outer).Append('\n');
        text.Append(exceptionType).Append(": ").Append(outer);

        if (!string.IsNullOrWhiteSpace(stackJson))
        {
            try
            {
                using var document = JsonDocument.Parse(stackJson);
                var details = document.RootElement;
                var first = details.ValueKind == JsonValueKind.Array && details.GetArrayLength() > 0 ? details[0] : details;
                if (first.ValueKind == JsonValueKind.Object
                    && first.TryGetProperty("parsedStack", out var frames)
                    && frames.ValueKind == JsonValueKind.Array)
                {
                    foreach (var frame in frames.EnumerateArray())
                    {
                        var method = Str(frame, "method");
                        if (string.IsNullOrWhiteSpace(method)) continue;
                        text.Append("\n   at ").Append(method);
                        var file = Str(frame, "fileName");
                        if (!string.IsNullOrWhiteSpace(file) && TryNumber(frame, "line", out var line) && line > 0)
                            text.Append(" in ").Append(file).Append(":line ").Append(((long)line).ToString(CultureInfo.InvariantCulture));
                    }
                }
            }
            catch (JsonException)
            {
                // A stack that cannot be read leaves the message and exception type, which still group fine.
            }
        }

        return text.ToString();
    }

    /// <summary>
    /// The time of a row: <c>UnixMs</c> when the query added it (the tool may print <c>TimeGenerated</c> without the milliseconds,
    /// which puts every step of a request at the same second), else <c>TimeGenerated</c>.
    /// </summary>
    private static bool TryRowTime(JsonElement row, out DateTimeOffset at)
    {
        if (TryNumber(row, "UnixMs", out var unixMs) && unixMs > 0 && unixMs < 253_402_300_000_000)
        {
            at = DateTimeOffset.FromUnixTimeMilliseconds((long)unixMs);
            return true;
        }

        return TryTime(Str(row, "TimeGenerated"), out at);
    }

    /// <summary>The operation id of a row, when it has a usable one.</summary>
    private static string? OperationOf(JsonElement row) =>
        Str(row, "OperationId") is { Length: > 0 } id && OperationIds.IsValid(id) ? id : null;

    private static string? Str(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
            ? value.ValueKind == JsonValueKind.String ? value.GetString() : value.ValueKind == JsonValueKind.Null ? null : value.ToString()
            : null;

    private static bool TryNumber(JsonElement element, string name, out double number)
    {
        number = 0;
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value)) return false;
        if (value.ValueKind == JsonValueKind.Number) return value.TryGetDouble(out number);
        return value.ValueKind == JsonValueKind.String
               && double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number);
    }

    private static bool TryTime(string? text, out DateTimeOffset at) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out at);
}

/// <summary>Reads errors from Azure Monitor (Log Analytics) through the MCP server that fronts it.</summary>
public sealed class AzureLogsErrorSource : IErrorSource
{
    private readonly McpClient _client;
    private readonly AzureLogsQuery _query;
    private readonly Func<DateTimeOffset> _clock;

    public AzureLogsErrorSource(McpClient client, AzureLogsQuery query, Func<DateTimeOffset>? clock = null)
    {
        _client = client;
        _query = query;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public bool IsDemo => false;

    /// <summary>The most rows read for the error groups of one application.</summary>
    public const int GroupRowLimit = 400;

    public int LineLimit => GroupRowLimit;

    public async Task<ErrorsSnapshot> LoadAsync(CancellationToken cancellationToken = default)
    {
        var now = _clock();
        var window = ErrorWindow.Default(now);
        var text = await RunAsync("AppTraces", AzureKql.ErrorCounts(window, _query.IncludeWarnings), 5000, cancellationToken).ConfigureAwait(false);
        return ErrorsOverview.Build(window, AzureKql.ParseCounts(text, window), _query.KnownApps, now);
    }

    /// <summary>
    /// The groups are counted by the service (<see cref="AzureKql.Signatures"/>: the whole window and the days before it); the newest
    /// lines only give the samples. When the counting query fails or answers nothing while there are lines, the groups come from the
    /// lines as before, without a history.
    /// </summary>
    public async Task<IReadOnlyList<ErrorGroup>> LoadGroupsAsync(string app, CancellationToken cancellationToken = default)
    {
        var now = _clock();
        var window = ErrorWindow.Default(now);
        var text = await RunAsync("AppExceptions", AzureKql.ErrorLines(window, app, _query.IncludeWarnings, GroupRowLimit), GroupRowLimit, cancellationToken).ConfigureAwait(false);
        var lines = AzureKql.ParseLines(text, app);

        try
        {
            var hours = AzureKql.LookbackHours(now, window with { Start = window.Start - TimeSpan.FromDays(AzureKql.HistoryDays) });
            var counted = await RunAsync(
                "AppExceptions",
                AzureKql.Signatures(window, app, _query.IncludeWarnings, AzureKql.HistoryDays, AzureKql.SignatureRows),
                AzureKql.SignatureRows,
                cancellationToken,
                hours).ConfigureAwait(false);
            var rows = AzureKql.ParseSignatures(counted, window, app);
            if (rows.Count > 0 || lines.Count == 0)
                return SignatureGrouping.Build(rows, lines, window, AzureKql.LookbackDays(AzureKql.ParseReach(counted), window.Start));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The workspace or the tool refused the counting query: the newest lines still give groups.
        }

        return ErrorGrouping.Group(lines, window);
    }

    public async Task<OperationTrace?> LoadOperationAsync(string operationId, DateTimeOffset around, CancellationToken cancellationToken = default)
    {
        if (!OperationIds.IsValid(operationId)) return null;
        var hours = AzureKql.LookbackHours(_clock(), new ErrorWindow(around - AzureKql.OperationReach, AzureKql.OperationReach, 1));
        var text = await RunAsync("AppRequests", AzureKql.Operation(operationId, around), AzureKql.OperationRows, cancellationToken, hours).ConfigureAwait(false);
        return AzureKql.ParseOperation(text, operationId);
    }

    public async Task<IReadOnlyList<NewSignature>> LoadNewSignaturesAsync(TimeSpan recent, CancellationToken cancellationToken = default)
    {
        var now = _clock();
        var since = now - recent;
        var hours = AzureKql.LookbackHours(now, new ErrorWindow(since - TimeSpan.FromDays(AzureKql.HistoryDays), recent, 1));
        var text = await RunAsync(
            "AppExceptions",
            AzureKql.NewSignatures(since, _query.IncludeWarnings, AzureKql.HistoryDays, AzureKql.NewSignatureRows),
            AzureKql.NewSignatureRows,
            cancellationToken,
            hours).ConfigureAwait(false);
        return SignatureGrouping.New(AzureKql.ParseSignatures(text, null), AzureKql.LookbackDays(AzureKql.ParseReach(text), since));
    }

    public async Task<LastWeekLogs> LoadLastWeekAsync(ErrorWindow current, CancellationToken cancellationToken = default)
    {
        var window = WeeklyBaseline.WindowFor(current);

        // The tool only looks back as many hours as it is told to (25 by default), so ask for the week and a bit.
        var hours = AzureKql.LookbackHours(_clock(), window);
        var any = await RunAsync("AppTraces", AzureKql.LogCount(window), 1, cancellationToken, hours).ConfigureAwait(false);
        if (AzureKql.ParseCount(any) <= 0) return new LastWeekLogs(Array.Empty<ErrorSeries>(), false);

        var text = await RunAsync("AppTraces", AzureKql.ErrorCounts(window, _query.IncludeWarnings), 5000, cancellationToken, hours).ConfigureAwait(false);
        return new LastWeekLogs(AzureKql.ParseCounts(text, window), true);
    }

    public async Task<IReadOnlyList<LogEntry>> LoadAroundAsync(
        string app, string pod, DateTimeOffset from, DateTimeOffset to, int limit, CancellationToken cancellationToken = default)
    {
        var hours = AzureKql.LookbackHours(_clock(), new ErrorWindow(from, to - from, 1));
        var text = await RunAsync("AppTraces", AzureKql.AroundLines(from, to, app, pod, limit), limit, cancellationToken, hours).ConfigureAwait(false);
        return AzureKql.ParseLines(text, app);
    }

    public async Task<PerformanceReport> LoadPerformanceAsync(string app, CancellationToken cancellationToken = default)
    {
        var window = ErrorWindow.Default(_clock());
        var problems = new List<string>();
        Exception? first = null;

        // One after the other: each is a separate query through the same connection, and a missing table must not hide the other two.
        async Task<IReadOnlyList<T>> PartAsync<T>(string label, string table, string kql, Func<string, IReadOnlyList<T>> parse, int hours = 25)
        {
            try
            {
                return parse(await RunAsync(table, kql, AzureKql.PerformanceRows, cancellationToken, hours).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                first ??= ex;
                problems.Add(label + ": " + ex.Message);
                return Array.Empty<T>();
            }
        }

        var calls = await PartAsync("calls", "AppDependencies", AzureKql.SlowCalls(window, app, AzureKql.PerformanceRows), AzureKql.ParseSlowCalls).ConfigureAwait(false);
        var requests = await PartAsync("requests", "AppRequests", AzureKql.SlowRequests(window, app, AzureKql.PerformanceRows), AzureKql.ParseSlowRequests).ConfigureAwait(false);
        var repeats = await PartAsync("repeated calls", "AppDependencies", AzureKql.RepeatedCalls(window, app, AzureKql.PerformanceRows), AzureKql.ParseRepeatedCalls).ConfigureAwait(false);

        // When nothing could be read, the page shows the real failure (sign in again, no access) rather than an empty list.
        if (problems.Count == 3 && first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();

        // Slower than a week ago: two more queries over eight days. A workspace that keeps less only loses this part.
        var weekHours = AzureKql.LookbackHours(_clock(), window with { Start = window.Start - AzureKql.RegressionShift });
        var slowerCalls = await PartAsync("slower calls", "AppDependencies", AzureKql.CallRegressions(window, app, AzureKql.PerformanceRows), AzureKql.ParseRegressions, weekHours).ConfigureAwait(false);
        var slowerRequests = await PartAsync("slower endpoints", "AppRequests", AzureKql.RequestRegressions(window, app, AzureKql.PerformanceRows), AzureKql.ParseRegressions, weekHours).ConfigureAwait(false);
        var slower = slowerCalls.Concat(slowerRequests).OrderByDescending(r => r.AddedMs).ToList();
        return new PerformanceReport(true, calls, requests, repeats, problems, slower);
    }

    /// <summary>A cheap check for the Test connection button: counts the traces of the last hour.</summary>
    public async Task<string> TestAsync(CancellationToken cancellationToken = default)
    {
        var text = await RunAsync("AppTraces", "AppTraces | where TimeGenerated > ago(1h) | summarize n = count()", 5, cancellationToken, 1).ConfigureAwait(false);
        var rows = AzureKql.Rows(text);
        var count = rows.Count > 0 && rows[0].TryGetProperty("n", out var n)
            ? n.ValueKind == JsonValueKind.Number ? n.GetInt64().ToString(CultureInfo.InvariantCulture) : n.ToString()
            : "0";
        return "Connected to the workspace " + _query.Workspace + ": " + count + " traces in the last hour.";
    }

    private Task<string> RunAsync(string table, string kql, int limit, CancellationToken cancellationToken, int hours = 25) =>
        _client.CallToolAsync(
            AzureKql.ToolName,
            new Dictionary<string, object>
            {
                ["workspace"] = _query.Workspace,
                ["resource-group"] = _query.ResourceGroup,
                ["table"] = table,
                ["query"] = kql,
                ["hours"] = hours,
                ["limit"] = limit,
            },
            cancellationToken);
}
