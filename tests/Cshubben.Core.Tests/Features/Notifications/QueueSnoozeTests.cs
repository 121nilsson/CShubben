using Cshubben.Core.Composition;
using Cshubben.Core.Features.Claude;
using Cshubben.Core.Logic;
using Xunit;

namespace Cshubben.Core.Tests.Features.Notifications;

public class QueueSnoozeTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 14, 30, 0, TimeSpan.Zero);

    private static NeedItem Item(string key, NeedKind kind = NeedKind.PullRequest, string title = "t", string reason = "r") =>
        new(key, kind, title, reason, Tone.Warning, 50);

    private static string TempFile() => Path.Combine(Path.GetTempPath(), "cshubben-snooze-" + Guid.NewGuid().ToString("N"), "queue-snoozes.json");

    [Fact]
    public void A_snoozed_item_is_hidden_until_its_time_and_then_comes_back()
    {
        var store = new QueueSnoozeStore(null);
        store.Snooze("pr:a", Now.AddHours(10), Now);

        var items = new[] { Item("pr:a"), Item("pr:b") };

        Assert.Equal(new[] { "pr:b" }, store.Filter(items, Now).Select(i => i.Key).ToArray());
        Assert.Equal(new[] { "pr:a", "pr:b" }, store.Filter(items, Now.AddHours(11)).Select(i => i.Key).ToArray());
        Assert.True(store.IsSnoozed("pr:a", Now));
        Assert.False(store.IsSnoozed("pr:a", Now.AddHours(10)));
    }

    [Fact]
    public void Clear_brings_everything_back()
    {
        var store = new QueueSnoozeStore(null);
        store.Snooze("a", Now.AddDays(1), Now);
        store.Snooze("b", Now.AddDays(2), Now);

        store.Clear();

        Assert.Equal(2, store.Filter(new[] { Item("a"), Item("b") }, Now).Count);
    }

    [Fact]
    public void Snoozes_survive_a_restart_and_a_damaged_file_is_ignored()
    {
        var path = TempFile();
        try
        {
            new QueueSnoozeStore(path).Snooze("pr:a", Now.AddHours(5), Now);
            Assert.True(new QueueSnoozeStore(path).IsSnoozed("pr:a", Now));

            File.WriteAllText(path, "{ nope");
            Assert.False(new QueueSnoozeStore(path).IsSnoozed("pr:a", Now));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [Fact]
    public void Entries_that_have_passed_are_dropped_when_a_new_one_is_added_and_the_file_stays_small()
    {
        var path = TempFile();
        try
        {
            var store = new QueueSnoozeStore(path);
            store.Snooze("old", Now.AddHours(1), Now);
            var later = Now.AddDays(3);
            store.Snooze("new", later.AddDays(1), later);

            var text = File.ReadAllText(path);
            Assert.DoesNotContain("old", text);
            Assert.Contains("new", text);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [Fact]
    public void Tomorrow_morning_is_eight_local_time_the_next_day()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("t", TimeSpan.FromHours(1), "t", "t");

        var at = QueueSnoozeStore.TomorrowMorning(Now, zone);

        Assert.Equal(new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.FromHours(1)), at);
        // 23:30 UTC is already 00:30 on the 2nd in this zone, so tomorrow morning is the 3rd.
        Assert.Equal(new DateTimeOffset(2026, 12, 3, 8, 0, 0, TimeSpan.FromHours(1)), QueueSnoozeStore.TomorrowMorning(new DateTimeOffset(2026, 12, 1, 23, 30, 0, TimeSpan.Zero), zone));
    }

    [Fact]
    public void The_briefing_gets_the_non_pull_request_items_only_and_at_most_ten()
    {
        var queue = new[]
        {
            Item("pr:a", NeedKind.PullRequest, "acme/api#1 Fix"),
            Item("main:x", NeedKind.MainRed, "Main is red: acme/api", "main is red: CI"),
            Item("spike:y", NeedKind.ErrorSpike, "Errors spiking: binders-api", "181 / h now"),
            Item("review:z", NeedKind.Review),
        }.Concat(Enumerable.Range(0, 20).Select(i => Item("linear:" + i, NeedKind.LinearSync, "Linear out of sync: API-" + i))).ToList();

        var lines = NeedsYouBriefing.Lines(queue);

        Assert.Equal(NeedsYouBriefing.MaxLines, lines.Count);
        Assert.Equal("- [Main red] Main is red: acme/api | main is red: CI", lines[0]);
        Assert.Equal("- [Errors] Errors spiking: binders-api | 181 / h now", lines[1]);
        Assert.DoesNotContain(lines, l => l.Contains("acme/api#1") || l.Contains("[Review]"));
    }

    [Fact]
    public void The_briefing_prompt_lists_the_outside_signals_only_when_there_are_some()
    {
        var snap = N.Snap();

        var without = Prompts.Briefing(snap);
        var with = Prompts.Briefing(snap, new[] { "- [Errors] Errors spiking: binders-api | 181 / h now" });

        Assert.DoesNotContain("Outside pull requests", without.UserPrompt);
        Assert.Contains("Outside pull requests", with.UserPrompt);
        Assert.Contains("Errors spiking: binders-api", with.UserPrompt);
        Assert.Contains("error spike", with.SystemPrompt);
    }
}
