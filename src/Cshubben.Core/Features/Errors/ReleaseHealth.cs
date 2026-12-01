using System.Globalization;

namespace Cshubben.Core.Features.Errors;

public enum ReleaseVerdict
{
    /// <summary>Too little time before or after the deployment to tell.</summary>
    TooEarly,

    /// <summary>At most half the errors per hour, with enough errors before to say so.</summary>
    Better,

    Same,

    /// <summary>Clearly more errors per hour than before (more than chance would give).</summary>
    Worse,
}

/// <summary>Errors per hour just before and just after one deployment, and how many kinds of error it brought.</summary>
/// <param name="NewErrors">Error groups that are new or back by their history and first seen between this deployment and the next.</param>
public sealed record ReleaseRow(
    DeployedVersion Deploy,
    double BeforePerHour,
    double AfterPerHour,
    TimeSpan Before,
    TimeSpan After,
    int NewErrors,
    ReleaseVerdict Verdict);

/// <summary>
/// "Did this deployment make things worse": the error counts of the application (already read for the chart) in the two hours before
/// and after each deployment of the window, cut at the deployments next to it. Pure, so every rule is tested.
/// </summary>
public static class ReleaseHealth
{
    /// <summary>How long before and after a deployment is compared, at most.</summary>
    public static readonly TimeSpan Span = TimeSpan.FromHours(2);

    /// <summary>Less time than this after (or before) a deployment is too early to judge.</summary>
    public static readonly TimeSpan MinAfter = TimeSpan.FromMinutes(20);

    public const int MaxRows = 6;

    public static IReadOnlyList<ReleaseRow> Build(
        IReadOnlyList<int> counts, ErrorWindow window, IReadOnlyList<DeployedVersion> deploys, IReadOnlyList<ErrorGroup>? groups, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(counts);
        ArgumentNullException.ThrowIfNull(deploys);
        var end = now < window.End ? now : window.End;
        var ordered = deploys.OrderBy(d => d.DeployedAt).ToList();
        var rows = new List<ReleaseRow>();
        for (var i = 0; i < ordered.Count; i++)
        {
            var d = ordered[i];
            if (d.DeployedAt < window.Start || d.DeployedAt >= end) continue;
            var previous = i > 0 ? ordered[i - 1].DeployedAt : DateTimeOffset.MinValue;
            var next = i + 1 < ordered.Count ? ordered[i + 1].DeployedAt : DateTimeOffset.MaxValue;

            var beforeFrom = Max(window.Start, Max(previous, d.DeployedAt - Span));
            var afterTo = Min(end, Min(next, d.DeployedAt + Span));
            var (beforeSum, beforeSpan) = Sum(counts, window, beforeFrom, d.DeployedAt);
            var (afterSum, afterSpan) = Sum(counts, window, d.DeployedAt, afterTo);
            var beforeRate = PerHour(beforeSum, beforeSpan);
            var afterRate = PerHour(afterSum, afterSpan);

            var newErrors = (groups ?? Array.Empty<ErrorGroup>()).Count(g =>
                g.Kind != ErrorKind.Expected
                && g.History is { Known: true } h
                && (h.LastBefore is null || g.FirstSeen - h.LastBefore.Value >= GroupStatuses.QuietBeforeReturn)
                && g.FirstSeen >= d.DeployedAt && g.FirstSeen < Min(next, end));

            rows.Add(new ReleaseRow(d, beforeRate, afterRate, beforeSpan, afterSpan, newErrors, Judge(beforeSum, beforeSpan, afterSum, afterSpan)));
        }

        return rows.OrderByDescending(r => r.Deploy.DeployedAt).Take(MaxRows).ToList();
    }

    /// <summary>
    /// Worse when the errors after are at least twice what the rate before predicts, at least 3, and above chance (three standard deviations of a
    /// Poisson count); better when the rate halved with at least 6 errors before. Too early with less than <see cref="MinAfter"/> on either side.
    /// </summary>
    public static ReleaseVerdict Judge(int beforeSum, TimeSpan before, int afterSum, TimeSpan after)
    {
        if (after < MinAfter || before < MinAfter) return ReleaseVerdict.TooEarly;
        var expected = beforeSum * (after.TotalHours / before.TotalHours);
        if (afterSum >= Math.Max(3, 2 * expected) && afterSum > expected + 3 * Math.Sqrt(Math.Max(expected, 1))) return ReleaseVerdict.Worse;
        if (beforeSum >= 6 && afterSum <= expected / 2) return ReleaseVerdict.Better;
        return ReleaseVerdict.Same;
    }

    /// <summary>"2.1 → 18 errors / h".</summary>
    public static string Rates(ReleaseRow row) => Rate(row.BeforePerHour) + " → " + Rate(row.AfterPerHour) + " errors / h";

    public static string Label(ReleaseVerdict verdict) => verdict switch
    {
        ReleaseVerdict.Worse => "Worse",
        ReleaseVerdict.Better => "Better",
        ReleaseVerdict.TooEarly => "Too early to tell",
        _ => "No change",
    };

    /// <summary>One line per deployment for Claude: "errors 2.1 / h in the 2 h before, 18 / h after (worse), 1 new kind of error".</summary>
    public static string Describe(ReleaseRow row) =>
        "errors " + Rate(row.BeforePerHour) + " / h in the " + ErrorsText.Span(row.Before) + " before, " + Rate(row.AfterPerHour) + " / h in the "
        + ErrorsText.Span(row.After) + " after (" + Label(row.Verdict).ToLowerInvariant() + ")"
        + (row.NewErrors > 0 ? ", " + row.NewErrors.ToString(CultureInfo.InvariantCulture) + (row.NewErrors == 1 ? " new kind of error" : " new kinds of error") : "");

    private static string Rate(double perHour) =>
        perHour < 10 ? perHour.ToString("0.#", CultureInfo.InvariantCulture) : Math.Round(perHour).ToString("0", CultureInfo.InvariantCulture);

    private static (int Sum, TimeSpan Span) Sum(IReadOnlyList<int> counts, ErrorWindow window, DateTimeOffset from, DateTimeOffset to)
    {
        if (to <= from) return (0, TimeSpan.Zero);
        var sum = 0;
        var buckets = 0;
        for (var i = 0; i < Math.Min(counts.Count, window.Buckets); i++)
        {
            var start = window.Start + TimeSpan.FromTicks(window.Step.Ticks * i);
            if (start < from || start >= to) continue;
            sum += counts[i];
            buckets++;
        }

        return (sum, TimeSpan.FromTicks(window.Step.Ticks * buckets));
    }

    private static double PerHour(int sum, TimeSpan span) => span <= TimeSpan.Zero ? 0 : sum / span.TotalHours;

    private static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;
}
