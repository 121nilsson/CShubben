using Cshubben.Core.Features.Notifications;
using Xunit;

namespace Cshubben.Core.Tests.Features.Notifications;

public class NotificationHistoryTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

    private static ToastMessage Toast(string title, string? url = "https://github.com/acme/api/pull/1", NotificationKind? kind = NotificationKind.CiFailed) =>
        new(title, "body of " + title, url, false, 1, kind);

    private static string TempFile() => Path.Combine(Path.GetTempPath(), "cshubben-history-" + Guid.NewGuid().ToString("N"), "notification-history.json");

    [Fact]
    public void Notifications_are_listed_newest_first_and_survive_a_restart()
    {
        var path = TempFile();
        try
        {
            var store = new NotificationHistoryStore(path);
            store.Add(Toast("first"), Now.AddMinutes(-30));
            store.Add(Toast("second", "cshubben://errors/binders-api", NotificationKind.ErrorSpike), Now.AddMinutes(-5));

            var again = new NotificationHistoryStore(path).Recent();

            Assert.Equal(new[] { "second", "first" }, again.Select(e => e.Title).ToArray());
            Assert.Equal("cshubben://errors/binders-api", again[0].Url);
            Assert.Equal(NotificationKind.ErrorSpike, again[0].Kind);
            Assert.Equal("body of second", again[0].Body);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [Fact]
    public void Unread_counts_what_came_after_the_last_look_and_marking_seen_clears_it()
    {
        var store = new NotificationHistoryStore(null);
        store.Add(Toast("a"), Now.AddMinutes(-60));
        store.Add(Toast("b"), Now.AddMinutes(-30));
        Assert.Equal(2, store.UnreadCount());

        store.MarkAllSeen(Now.AddMinutes(-45));
        Assert.Equal(1, store.UnreadCount());
        Assert.Equal(Now.AddMinutes(-45), store.SeenAt());

        store.Add(Toast("c"), Now);
        Assert.Equal(2, store.UnreadCount());

        store.MarkAllSeen(Now.AddMinutes(1));
        Assert.Equal(0, store.UnreadCount());
    }

    [Fact]
    public void Only_the_newest_two_hundred_are_kept()
    {
        var store = new NotificationHistoryStore(null);
        for (var i = 0; i < NotificationHistoryStore.MaxEntries + 5; i++) store.Add(Toast("n" + i), Now.AddMinutes(i));

        var all = store.Recent();

        Assert.Equal(NotificationHistoryStore.MaxEntries, all.Count);
        Assert.Equal("n204", all[0].Title);
        Assert.DoesNotContain(all, e => e.Title == "n0");
    }

    [Fact]
    public void Clear_empties_the_list_and_counts_nothing_as_unread()
    {
        var store = new NotificationHistoryStore(null);
        store.Add(Toast("a"), Now);

        store.Clear(Now.AddMinutes(1));

        Assert.Empty(store.Recent());
        Assert.Equal(0, store.UnreadCount());
    }

    [Theory]
    [InlineData("")]
    [InlineData("{ nope")]
    [InlineData("null")]
    [InlineData("[1]")]
    public void A_damaged_file_gives_an_empty_history_instead_of_failing(string content)
    {
        var path = TempFile();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);

            var store = new NotificationHistoryStore(path);

            Assert.Empty(store.Recent());
            Assert.Equal(0, store.UnreadCount());
            store.Add(Toast("a"), Now);
            Assert.Single(new NotificationHistoryStore(path).Recent());
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [Fact]
    public void Days_are_labelled_today_yesterday_or_by_date_in_the_users_time_zone()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("t", TimeSpan.FromHours(2), "t", "t");

        Assert.Equal("Today", NotificationHistoryStore.DayLabel(Now.AddHours(-3), Now, zone));
        Assert.Equal("Yesterday", NotificationHistoryStore.DayLabel(Now.AddDays(-1), Now, zone));
        Assert.Equal("27 November 2026", NotificationHistoryStore.DayLabel(Now.AddDays(-3), Now, zone));
        // 23:30 UTC the day before is already 01:30 today at +2.
        Assert.Equal("Today", NotificationHistoryStore.DayLabel(new DateTimeOffset(2026, 11, 29, 23, 30, 0, TimeSpan.Zero), Now, zone));
    }
}
