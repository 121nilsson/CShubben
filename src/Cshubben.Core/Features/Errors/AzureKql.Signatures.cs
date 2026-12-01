using System.Globalization;
using System.Text.Json;

namespace Cshubben.Core.Features.Errors;

/// <summary>
/// Error signatures counted by Log Analytics instead of in the app: every error of the window counts, not only the newest lines, and the
/// days before the window tell whether a signature is new. The signature of an exception is Application Insights' own <c>ProblemId</c>
/// (exception type and failing method); a trace without an exception is keyed by its message template (<c>OriginalFormat</c>, which
/// ILogger sends) or, without one, by its text with numbers and ids replaced. The app merges signatures with the same fingerprint
/// (<see cref="SignatureGrouping"/>), so the groups look the same as before.
/// </summary>
public static partial class AzureKql
{
    /// <summary>How many days before the window are searched for earlier sightings.</summary>
    public const int HistoryDays = 14;

    /// <summary>The most signatures read for one application; signatures not seen before come first, so a cut never hides a new one.</summary>
    public const int SignatureRows = 80;

    /// <summary>The most new signatures read for all applications in one background check.</summary>
    public const int NewSignatureRows = 30;

    /// <summary>Prefix of a signature made from a trace's text (no template): too unstable to raise a toast for.</summary>
    public const string TextSignature = "m|";

    private static string SignedErrors(string? app, bool includeWarnings)
    {
        var filter = app is null ? " | where isnotempty(AppRoleName)" : " | where AppRoleName == " + Quote(app);
        return "union"
            + " (AppExceptions" + filter
            + " | project TimeGenerated, App = AppRoleName, Pod = AppRoleInstance, Level = \"Error\", ExceptionType, Message = OuterMessage, Stack = tostring(Details), OperationId,"
            + " Signature = strcat(\"x|\", iff(isempty(ProblemId), strcat(ExceptionType, \"|\", OuterMethod), ProblemId))),"
            + " (AppTraces" + filter + " and SeverityLevel >= " + MinSeverity(includeWarnings).ToString(CultureInfo.InvariantCulture)
            + " | extend Template = coalesce(tostring(Properties.OriginalFormat), tostring(Properties['{OriginalFormat}']))"
            + " | project TimeGenerated, App = AppRoleName, Pod = AppRoleInstance, Level = iff(SeverityLevel >= 3, \"Error\", \"Warning\"), ExceptionType = \"\", Message, Stack = \"\", OperationId,"
            + " Signature = iff(isnotempty(Template), strcat(\"t|\", Template),"
            + " strcat(\"" + TextSignature + "\", substring(replace_regex(replace_regex(Message, @'[0-9a-fA-F]{8}(-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}', '<id>'), @'[0-9]+', '<n>'), 0, 200))))";
    }

    /// <summary>
    /// The signatures of one application in the window: count, first and last time, pods, the newest row in full, the counts per bucket,
    /// and when the signature was seen in the <paramref name="historyDays"/> before the window. <c>Reach</c> is the oldest error of the
    /// application in those days (null when there is none), so the app knows how far back the logs really go.
    /// </summary>
    public static string Signatures(ErrorWindow window, string app, bool includeWarnings, int historyDays, int limit)
    {
        var earlierStart = window.Start - TimeSpan.FromDays(historyDays);
        var step = ((long)window.Step.TotalSeconds).ToString(CultureInfo.InvariantCulture);
        return "let errors = " + SignedErrors(app, includeWarnings) + ";"
            + " let recent = materialize(errors | where TimeGenerated >= " + Time(window.Start) + " and TimeGenerated < " + Time(window.End) + ");"
            + " let earlier = errors | where TimeGenerated >= " + Time(earlierStart) + " and TimeGenerated < " + Time(window.Start) + ";"
            + " let reach = toscalar(earlier | summarize min(TimeGenerated));"
            + " recent"
            + " | summarize Count = count(), FirstSeen = min(TimeGenerated), LastSeen = max(TimeGenerated), Pods = make_set(Pod, 20),"
            + " arg_max(TimeGenerated, App, Level, ExceptionType, Message, Stack, OperationId) by Signature"
            + " | join kind=leftouter (recent | make-series Buckets = count() default = 0 on TimeGenerated from " + Time(window.Start)
            + " to " + Time(window.End) + " step " + step + "s by Signature) on Signature"
            + " | join kind=leftouter (earlier | summarize FirstBefore = min(TimeGenerated), LastBefore = max(TimeGenerated) by Signature) on Signature"
            + " | extend Reach = reach, Seen = isnotnull(LastBefore)"
            + " | order by Seen asc, Count desc"
            + " | take " + Math.Clamp(limit, 1, 1000).ToString(CultureInfo.InvariantCulture)
            + " | project App, Signature, Count, FirstSeen, LastSeen, Pods, Level, ExceptionType, Message, Stack, OperationId, Buckets, FirstBefore, LastBefore, Reach";
    }

    /// <summary>
    /// Signatures of every application first seen since <paramref name="since"/> that were not seen in the <paramref name="historyDays"/>
    /// before it: a new kind of error, found before it is frequent enough to make a spike. Text signatures are left out (see
    /// <see cref="TextSignature"/>). <c>Reach</c> is the oldest error in those days, as in <see cref="Signatures"/>.
    /// </summary>
    public static string NewSignatures(DateTimeOffset since, bool includeWarnings, int historyDays, int limit)
    {
        var earlierStart = since - TimeSpan.FromDays(historyDays);
        return "let errors = " + SignedErrors(null, includeWarnings) + ";"
            + " let earlier = errors | where TimeGenerated >= " + Time(earlierStart) + " and TimeGenerated < " + Time(since) + ";"
            + " let reach = toscalar(earlier | summarize min(TimeGenerated));"
            + " errors | where TimeGenerated >= " + Time(since) + " and Signature !startswith \"" + TextSignature + "\""
            + " | summarize Count = count(), FirstSeen = min(TimeGenerated), LastSeen = max(TimeGenerated),"
            + " arg_max(TimeGenerated, Pod, Level, ExceptionType, Message, Stack, OperationId) by App, Signature"
            + " | join kind=leftanti (earlier | distinct App, Signature) on App, Signature"
            + " | extend Reach = reach"
            + " | order by FirstSeen desc"
            + " | take " + Math.Clamp(limit, 1, 1000).ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The rows of <see cref="Signatures"/> or <see cref="NewSignatures"/>. <paramref name="window"/> sizes the counts per bucket
    /// (null: none); <paramref name="app"/> names the application when the rows are of one.
    /// </summary>
    public static IReadOnlyList<SignatureRow> ParseSignatures(string text, ErrorWindow? window, string? app = null)
    {
        var rows = new List<SignatureRow>();
        foreach (var row in Rows(text))
        {
            var signature = Str(row, "Signature");
            if (string.IsNullOrEmpty(signature)) continue;
            if (!TryTime(Str(row, "FirstSeen"), out var first) || !TryTime(Str(row, "LastSeen"), out var last)) continue;
            var rowApp = app ?? Str(row, "App");
            if (string.IsNullOrWhiteSpace(rowApp)) continue;

            var count = TryNumber(row, "Count", out var n) && n > 0 ? (int)Math.Min(n, int.MaxValue) : 1;
            var pods = Strings(row, "Pods");
            var pod = Str(row, "Pod") ?? (pods.Count > 0 ? pods[0] : "");
            var message = Compose(Str(row, "ExceptionType"), Str(row, "Message"), Str(row, "Stack"));
            var sample = new LogEntry(last, rowApp, pod, Str(row, "Level") ?? "Error", message, OperationOf(row));
            var counts = window is null ? Array.Empty<int>() : Numbers(row, "Buckets", window.Buckets);
            rows.Add(new SignatureRow(rowApp, signature, count, first, last, pods, sample, counts, OptionalTime(row, "FirstBefore"), OptionalTime(row, "LastBefore")));
        }

        return rows;
    }

    /// <summary>The <c>Reach</c> of the first row: the oldest error before the window, or null when there was none (or no rows).</summary>
    public static DateTimeOffset? ParseReach(string text)
    {
        var rows = Rows(text);
        return rows.Count > 0 ? OptionalTime(rows[0], "Reach") : null;
    }

    /// <summary>
    /// How many whole days before <paramref name="start"/> the logs reach, at most <paramref name="historyDays"/>; 0 when they do not
    /// reach back a full day (or there was nothing), then "seen before" cannot be told.
    /// </summary>
    public static int LookbackDays(DateTimeOffset? reach, DateTimeOffset start, int historyDays = HistoryDays)
    {
        if (reach is not { } r || r >= start) return 0;
        return Math.Min(historyDays, (int)Math.Floor((start - r).TotalDays));
    }

    private static DateTimeOffset? OptionalTime(JsonElement row, string name) =>
        TryTime(Str(row, name), out var at) ? at : null;

    /// <summary>A dynamic array column: a JSON array, or the same as a string.</summary>
    private static JsonElement? ArrayOf(JsonElement row, string name)
    {
        if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Array) return value;
        if (value.ValueKind != JsonValueKind.String) return null;
        try
        {
            using var document = JsonDocument.Parse(value.GetString() ?? "");
            return document.RootElement.ValueKind == JsonValueKind.Array ? document.RootElement.Clone() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static IReadOnlyList<string> Strings(JsonElement row, string name) =>
        ArrayOf(row, name) is { } array
            ? array.EnumerateArray()
                .Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() ?? "" : e.ToString())
                .Where(s => s.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(s => s, StringComparer.Ordinal)
                .ToList()
            : Array.Empty<string>();

    private static int[] Numbers(JsonElement row, string name, int length)
    {
        var numbers = new int[length];
        if (ArrayOf(row, name) is not { } array) return numbers;
        var i = 0;
        foreach (var e in array.EnumerateArray())
        {
            if (i >= length) break;
            if (e.ValueKind == JsonValueKind.Number && e.TryGetDouble(out var d) && d > 0) numbers[i] = (int)Math.Min(d, int.MaxValue);
            i++;
        }

        return numbers;
    }
}
