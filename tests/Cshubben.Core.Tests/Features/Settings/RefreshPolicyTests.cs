using Cshubben.Core.Features.Settings;
using Xunit;

namespace Cshubben.Core.Tests.Features.Settings;

public class RefreshPolicyTests
{
    [Fact]
    public void In_front_it_uses_the_chosen_interval() =>
        Assert.Equal(60, RefreshPolicy.IntervalSeconds(60, windowActive: true, notificationsOn: true));

    [Fact]
    public void In_the_background_it_keeps_refreshing_for_notifications_but_slower() =>
        Assert.Equal(RefreshPolicy.BackgroundSeconds, RefreshPolicy.IntervalSeconds(60, windowActive: false, notificationsOn: true));

    [Fact]
    public void A_chosen_interval_longer_than_the_background_floor_is_kept() =>
        Assert.Equal(300, RefreshPolicy.IntervalSeconds(300, windowActive: false, notificationsOn: true));

    [Fact]
    public void Without_notifications_the_background_is_slower_still() =>
        Assert.Equal(RefreshPolicy.IdleSeconds, RefreshPolicy.IntervalSeconds(60, windowActive: false, notificationsOn: false));

    [Fact]
    public void Coming_back_to_stale_data_is_due_at_once()
    {
        Assert.False(RefreshPolicy.IsDue(90, 60, windowActive: false, notificationsOn: true));
        Assert.True(RefreshPolicy.IsDue(90, 60, windowActive: true, notificationsOn: true));
    }
}
