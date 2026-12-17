using System.Globalization;

namespace Cshubben.Core.Features.AutoReview;

/// <summary>The automatic reviews of one day, newest first.</summary>
/// <param name="Label">"Today", "Yesterday" or "Monday 14 December".</param>
public sealed record AutoReviewDay(string Label, DateOnly Date, IReadOnlyList<AutoReviewRecord> Records);

/// <summary>What the automatic reviews of the last days came to.</summary>
public sealed record AutoReviewSummary(int Posted, int Comments, int NotPosted, int Skipped)
{
    public int Total => Posted + NotPosted + Skipped;
}

/// <summary>The log of automatic reviews: every record, grouped by the local day it was last written, and a short summary.</summary>
public static class AutoReviewLog
{
    /// <summary>The records by local day, newest day and newest record first.</summary>
    public static IReadOnlyList<AutoReviewDay> ByDay(IEnumerable<AutoReviewRecord> records, DateTimeOffset now, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(records);
        ArgumentNullException.ThrowIfNull(zone);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        return records
            .GroupBy(r => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(r.At, zone).DateTime))
            .OrderByDescending(g => g.Key)
            .Select(g => new AutoReviewDay(DayLabel(g.Key, today), g.Key, g.OrderByDescending(r => r.At).ToList()))
            .ToList();
    }

    /// <summary>"Today", "Yesterday", "Monday 14 December", and the year too when it is not this year's.</summary>
    public static string DayLabel(DateOnly day, DateOnly today)
    {
        if (day == today) return "Today";
        if (day == today.AddDays(-1)) return "Yesterday";
        var format = day.Year == today.Year ? "dddd d MMMM" : "dddd d MMMM yyyy";
        return day.ToString(format, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// What was posted, not posted and skipped in the last <paramref name="days"/> days. A review that is running or was cut short and will
    /// be tried again is not counted: it has no outcome yet.
    /// </summary>
    public static AutoReviewSummary Summary(IEnumerable<AutoReviewRecord> records, DateTimeOffset now, int days = 7)
    {
        ArgumentNullException.ThrowIfNull(records);
        var recent = records.Where(r => now - r.At < TimeSpan.FromDays(days)).ToList();
        var posted = recent.Where(r => r.State == AutoReviewState.Posted).ToList();
        return new AutoReviewSummary(
            posted.Count,
            posted.Sum(r => Math.Max(0, r.Comments)),
            recent.Count(r => r.State == AutoReviewState.Failed),
            recent.Count(r => r.State == AutoReviewState.Skipped));
    }

    /// <summary>"Last 7 days: 4 posted with 9 comments, 1 not posted", or "Nothing in the last 7 days".</summary>
    public static string SummaryText(AutoReviewSummary summary, int days = 7)
    {
        var span = "the last " + days.ToString(CultureInfo.InvariantCulture) + " days";
        if (summary.Total == 0) return "Nothing in " + span + ".";
        var parts = new List<string>();
        if (summary.Posted > 0)
            parts.Add(summary.Posted.ToString(CultureInfo.InvariantCulture) + " posted with " + Count(summary.Comments, "comment"));
        if (summary.NotPosted > 0) parts.Add(summary.NotPosted.ToString(CultureInfo.InvariantCulture) + " not posted");
        if (summary.Skipped > 0) parts.Add(summary.Skipped.ToString(CultureInfo.InvariantCulture) + " skipped");
        return "Last " + days.ToString(CultureInfo.InvariantCulture) + " days: " + string.Join(", ", parts) + ".";
    }

    /// <summary>The short commit id a review was made against, or empty.</summary>
    public static string ShortSha(string? sha) =>
        string.IsNullOrWhiteSpace(sha) ? "" : sha.Trim().Length <= 7 ? sha.Trim() : sha.Trim()[..7];

    private static string Count(int n, string word) =>
        (n == 0 ? "no" : n.ToString(CultureInfo.InvariantCulture)) + " " + word + (n == 1 ? "" : "s");
}
