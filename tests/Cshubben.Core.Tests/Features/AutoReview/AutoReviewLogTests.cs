using Cshubben.Core.Features.AutoReview;
using Xunit;

namespace Cshubben.Core.Tests.AutoReviewTests;

public class AutoReviewLogTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);

    private static AutoReviewRecord Record(string key, DateTimeOffset at, AutoReviewState state = AutoReviewState.Posted, int comments = 0) =>
        new(key, "p" + key, "acme/api", 1, "T", "https://github.com/acme/api/pull/1", "priya", state, comments, "", "", 1, at.AddMinutes(-5), at);

    [Fact]
    public void Records_are_grouped_by_local_day_newest_first()
    {
        // 23:30 UTC on the 14th is already the 15th in Stockholm (UTC+1 in December).
        var zone = TimeZoneInfo.CreateCustomTimeZone("plus1", TimeSpan.FromHours(1), "plus1", "plus1");
        var records = new[]
        {
            Record("a", Now.AddHours(-1)),
            Record("b", new DateTimeOffset(2026, 12, 14, 23, 30, 0, TimeSpan.Zero)),
            Record("c", Now.AddHours(-3)),
            Record("d", new DateTimeOffset(2026, 12, 10, 9, 0, 0, TimeSpan.Zero)),
        };

        var days = AutoReviewLog.ByDay(records, Now, zone);
        Assert.Equal(new[] { "Today", "Yesterday", "Thursday 10 December" }, days.Select(d => d.Label));
        Assert.Equal(new[] { "a", "c" }, days[0].Records.Select(r => r.Key));
        Assert.Equal("b", Assert.Single(days[1].Records).Key);
    }

    [Fact]
    public void A_day_in_another_year_carries_the_year()
    {
        Assert.Equal("Monday 15 December 2025", AutoReviewLog.DayLabel(new DateOnly(2025, 12, 15), new DateOnly(2026, 12, 16)));
    }

    [Fact]
    public void The_summary_counts_outcomes_of_the_last_week_only()
    {
        var records = new[]
        {
            Record("a", Now.AddDays(-1), AutoReviewState.Posted, 3),
            Record("b", Now.AddDays(-2), AutoReviewState.Posted, 1),
            Record("c", Now.AddDays(-3), AutoReviewState.Failed),
            Record("d", Now.AddHours(-1), AutoReviewState.Started),
            Record("e", Now.AddDays(-8), AutoReviewState.Posted, 5),
        };

        var summary = AutoReviewLog.Summary(records, Now);
        Assert.Equal(new AutoReviewSummary(2, 4, 1, 0), summary);
        Assert.Equal("Last 7 days: 2 posted with 4 comments, 1 not posted.", AutoReviewLog.SummaryText(summary));
        Assert.Equal("Last 7 days: 1 posted with no comments.", AutoReviewLog.SummaryText(new AutoReviewSummary(1, 0, 0, 0)));
        Assert.Equal("Nothing in the last 7 days.", AutoReviewLog.SummaryText(new AutoReviewSummary(0, 0, 0, 0)));
    }

    [Fact]
    public void Short_sha_is_seven_characters()
    {
        Assert.Equal("abc1234", AutoReviewLog.ShortSha("abc1234def5678"));
        Assert.Equal("", AutoReviewLog.ShortSha(null));
        Assert.Equal("abc", AutoReviewLog.ShortSha(" abc "));
    }
}
