using Cshubben.Core.Features.Notifications;
using Xunit;

namespace Cshubben.Core.Tests.Features.Notifications;

public class WatchScheduleTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
    private static readonly WatchWants All = new(true, true, true);
    private static readonly WatchLast Never = new(DateTimeOffset.MinValue, DateTimeOffset.MinValue, DateTimeOffset.MinValue);

    [Fact]
    public void Everything_wanted_is_due_at_the_first_check()
    {
        Assert.Equal(All, WatchSchedule.Due(Now, Never, All, gitHubReachable: true, hasSnapshot: true));
    }

    [Fact]
    public void While_github_is_unreachable_errors_and_linear_are_still_watched_and_only_drift_waits()
    {
        var due = WatchSchedule.Due(Now, Never, All, gitHubReachable: false, hasSnapshot: true);

        Assert.False(due.Drift);
        Assert.True(due.Errors);
        Assert.True(due.Linear);
    }

    [Fact]
    public void Before_any_snapshot_exists_errors_are_watched_but_linear_has_nothing_to_compare_with()
    {
        var due = WatchSchedule.Due(Now, Never, All, gitHubReachable: false, hasSnapshot: false);

        Assert.Equal(new WatchWants(false, true, false), due);
    }

    [Fact]
    public void Each_check_waits_for_its_own_interval()
    {
        var last = new WatchLast(
            Now - WatchSchedule.DriftEvery + TimeSpan.FromSeconds(1),
            Now - WatchSchedule.ErrorsEvery,
            Now - WatchSchedule.LinearEvery + TimeSpan.FromSeconds(1));

        Assert.Equal(new WatchWants(false, true, false), WatchSchedule.Due(Now, last, All, true, true));
    }

    [Fact]
    public void A_check_the_settings_do_not_ask_for_is_never_due()
    {
        Assert.Equal(new WatchWants(false, false, false), WatchSchedule.Due(Now, Never, new WatchWants(false, false, false), true, true));
        Assert.Equal(new WatchWants(false, true, false), WatchSchedule.Due(Now, Never, new WatchWants(false, true, false), true, true));
    }
}
