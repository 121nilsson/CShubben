using Cshubben.Core.Features.AutoReview;
using Xunit;

namespace Cshubben.Core.Tests.AutoReviewTests;

public class AutoReviewStoreAndTextTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);

    private static AutoReviewTrigger Trigger(string key, int number = 7) =>
        new(key, AutoReviewTriggerKind.ReviewRequest, "PR_" + number, "acme/api", number, "Fix the retry", "https://github.com/acme/api/pull/" + number, "priya", Now.AddHours(-1));

    private static string TempFile() => Path.Combine(Path.GetTempPath(), "cshubben-tests", Guid.NewGuid().ToString("N"), "auto-reviews.json");

    [Fact]
    public void A_record_is_kept_between_runs_and_replaced_by_key()
    {
        var path = TempFile();
        try
        {
            var store = new AutoReviewStore(path);
            var started = AutoReviewRecord.Start(Trigger("request:a:1"), Now);
            store.Put(started);
            store.Put(started with { State = AutoReviewState.Posted, Comments = 3, HeadSha = "abc1234", At = Now.AddMinutes(4) });
            store.Put(AutoReviewRecord.Start(Trigger("request:b:1", 8), Now.AddMinutes(5)));

            var reopened = new AutoReviewStore(path);
            Assert.Equal(2, reopened.All().Count);
            var a = reopened.Find("request:a:1")!;
            Assert.Equal(AutoReviewState.Posted, a.State);
            Assert.Equal(3, a.Comments);
            Assert.Equal("priya", a.AskedBy);
            Assert.Equal(Now.AddHours(-1), a.AskedAt);
            Assert.Equal("request:b:1", reopened.Recent(1).Single().Key);
            Assert.Null(reopened.Find("request:c:1"));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }

    [Fact]
    public void Only_the_newest_records_are_kept()
    {
        var store = new AutoReviewStore(null);
        for (var i = 0; i < AutoReviewStore.MaxRecords + 5; i++)
            store.Put(AutoReviewRecord.Start(Trigger("request:" + i + ":1", i + 1), Now.AddMinutes(i)));

        Assert.Equal(AutoReviewStore.MaxRecords, store.All().Count);
        Assert.Null(store.Find("request:0:1"));
        Assert.NotNull(store.Find("request:" + (AutoReviewStore.MaxRecords + 4) + ":1"));
    }

    [Fact]
    public void A_damaged_file_is_an_empty_store_not_a_crash()
    {
        var path = TempFile();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "{ not json");
            var store = new AutoReviewStore(path);
            Assert.Empty(store.All());
            store.Put(AutoReviewRecord.Start(Trigger("request:a:1"), Now));
            Assert.Single(new AutoReviewStore(path).All());
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }

    [Fact]
    public void The_review_says_it_is_automatic_who_asked_and_that_it_is_unread()
    {
        var body = AutoReviewText.Body("Adds a retry with backoff. The main risk is the unbounded loop.", 3, "priya", "alex");
        Assert.StartsWith("**Review done: 3 comments on the diff.**\n\nAdds a retry with backoff.", body);
        Assert.EndsWith("*Automated review by Claude, asked for by @priya. @alex has not read it yet.*", body);
    }

    [Fact]
    public void A_review_the_owner_started_themself_says_so()
    {
        var body = AutoReviewText.Body("Fine.", 1, "Alex", "alex");
        Assert.EndsWith("*Automated review by Claude, started by @alex, who has not read it yet.*", body);
    }

    [Fact]
    public void A_review_without_comments_says_so_and_names_what_claude_did_not_see()
    {
        var body = AutoReviewText.Body("", 0, "priya", "alex", "Claude did not see 2 files (lock files, generated code, binaries or too large).");
        Assert.StartsWith("**Review done: no comments on the diff.**", body);
        Assert.Contains("Claude did not see 2 files", body);
        Assert.Contains("Automated review by Claude", body);
    }

    [Fact]
    public void The_first_line_says_the_review_is_done_and_how_many_comments_it_has()
    {
        Assert.Equal("**Review done: 1 comment on the diff.**", AutoReviewText.Headline(1, 0));
        Assert.Equal("**Review done: 4 comments on the diff.**", AutoReviewText.Headline(4, 0));
        Assert.StartsWith("**Review done: no comments on the diff.**", AutoReviewText.Headline(0, 0));
        Assert.StartsWith("**Review done: 2 comments, written below", AutoReviewText.Headline(0, 2));
    }

    [Fact]
    public void Comments_github_would_not_place_are_written_into_the_review()
    {
        var body = AutoReviewText.Body("Summary.", 0, "priya", "alex", null, new[] { "**Bug: Off by one**\n\nThe loop skips the last item.\n\n`src/A.cs:12`", " " });
        Assert.StartsWith("**Review done: 1 comment, written below", body);
        Assert.Contains("**Bug: Off by one**", body);
        Assert.True(body.IndexOf("Summary.", StringComparison.Ordinal) < body.IndexOf("Off by one", StringComparison.Ordinal));
        Assert.True(body.IndexOf("Off by one", StringComparison.Ordinal) < body.IndexOf("Automated review", StringComparison.Ordinal));
    }

    [Fact]
    public void The_user_is_told_in_one_line_what_happened()
    {
        Assert.Equal("3 comments for @priya", AutoReviewText.PostedDetail(3, "priya"));
        Assert.Equal("1 comment for @priya", AutoReviewText.PostedDetail(1, "priya"));
        Assert.Equal("no comments for @priya", AutoReviewText.PostedDetail(0, "priya"));
        Assert.Equal("not posted for @priya: Claude timed out", AutoReviewText.FailedDetail("priya", "Claude timed out"));

        var record = AutoReviewRecord.Start(Trigger("k"), Now);
        Assert.Equal("Did not finish", AutoReviewText.Outcome(record));
        Assert.Equal("Posted, 2 comments", AutoReviewText.Outcome(record with { State = AutoReviewState.Posted, Comments = 2 }));
        Assert.Equal("Not posted: no diff", AutoReviewText.Outcome(record with { State = AutoReviewState.Failed, Detail = "no diff" }));
        Assert.Equal("Skipped: closed", AutoReviewText.Outcome(record with { State = AutoReviewState.Skipped, Detail = "closed" }));
    }

    [Fact]
    public void A_running_review_says_what_it_is_doing_and_for_how_long()
    {
        var trigger = Trigger("k");
        var running = AutoReviewProgress.Start(trigger, Now);
        Assert.Equal((trigger.Key, trigger.PrId, trigger.Url, trigger.AskedBy), (running.Key, running.PrId, running.Url, running.AskedBy));
        Assert.Equal(AutoReviewStage.Reading, running.Stage);

        var what = trigger.Repo + " #" + trigger.Number;
        Assert.Equal("Reviewing " + what, AutoReviewText.RunningShort(running));
        Assert.Equal("Reading the pull request · just started", AutoReviewText.RunningLine(running, Now.AddSeconds(59)));
        Assert.Equal("Claude is reviewing · 1 min", AutoReviewText.RunningLine(running with { Stage = AutoReviewStage.Reviewing }, Now.AddSeconds(60)));
        Assert.Equal("Checking the findings · 12 min", AutoReviewText.RunningLine(running with { Stage = AutoReviewStage.Checking }, Now.AddMinutes(12.9)));
        Assert.Equal("Posting the review · 14 min", AutoReviewText.RunningLine(running with { Stage = AutoReviewStage.Posting }, Now.AddMinutes(14)));
        Assert.Equal(
            "Automatic review of " + what + " for @" + trigger.AskedBy + ". Claude is reviewing, 3 min.",
            AutoReviewText.RunningSentence(running with { Stage = AutoReviewStage.Reviewing }, Now.AddMinutes(3)));
    }

    [Fact]
    public void A_clock_that_went_backwards_does_not_give_a_negative_time()
    {
        var running = AutoReviewProgress.Start(Trigger("k"), Now);
        Assert.Equal("just started", AutoReviewText.Elapsed(running.StartedAt, Now.AddMinutes(-5)));
    }
}
