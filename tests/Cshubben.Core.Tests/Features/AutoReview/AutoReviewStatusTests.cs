using Cshubben.Core.Composition;
using Cshubben.Core.Features.AutoReview;
using Cshubben.Core.Features.GitHub;
using Cshubben.Core.Features.Settings;
using Cshubben.Core.Logic;
using Cshubben.Core.Model;
using Xunit;

namespace Cshubben.Core.Tests.AutoReviewTests;

public class AutoReviewStatusTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset On = Now.AddDays(-2);
    private static readonly IReadOnlyList<AutoReviewRecord> NoRecords = Array.Empty<AutoReviewRecord>();

    private static AutoReviewSettings Settings(params string[] people) => new()
    {
        Enabled = true,
        Since = On,
        People = people.Select(p => new AutoReviewPerson(p, On)).ToList(),
    };

    private static PullRequest Pr(string id = "a", string author = "priya", bool draft = false) =>
        new(id, PrRole.ReviewRequested, "acme/api", 7, "Title " + id, "https://github.com/acme/api/pull/7", author, draft,
            Now.AddDays(-3), Now.AddHours(-1), 10, 2, 1, ReviewDecision.ReviewRequired, CiState.Success, MergeState.Mergeable, 0, 0, "branch");

    private static HubSnapshot Snapshot(PullRequest pr, DateTimeOffset? at, string? by = null) =>
        new("alex", Array.Empty<PullRequest>(), new[] { pr },
            new Dictionary<string, ReviewInfo> { [pr.Id] = new(pr.Id, at is not null, null, Now.AddHours(-2), ReviewDecision.None, null, at, by) },
            Array.Empty<FeedItem>(), Now);

    private static AutoReviewStatus? Status(
        PullRequest pr, HubSnapshot snapshot, AutoReviewSettings settings, IReadOnlyList<AutoReviewRecord>? records = null,
        AutoReviewProgress? running = null, string? blocked = null, AutoReviewTrigger? requested = null) =>
        AutoReviewStatusOf.For(pr, snapshot, settings, records ?? NoRecords, running, blocked, Now, Now.AddMinutes(-5), requested);

    private static AutoReviewTrigger Trigger(PullRequest pr, DateTimeOffset at) =>
        new(AutoReviewPlanner.RequestKey(pr.Id, at), AutoReviewTriggerKind.ReviewRequest, pr.Id, pr.Repo, pr.Number, pr.Title, pr.Url, "priya", at);

    [Fact]
    public void A_request_the_planner_would_answer_is_queued_and_says_so()
    {
        var pr = Pr();
        var snapshot = Snapshot(pr, Now.AddHours(-1));
        Assert.Single(AutoReviewPlanner.Plan(snapshot, Array.Empty<PrMention>(), Settings("priya"), NoRecords, Now, Now.AddMinutes(-5)));

        var status = Status(pr, snapshot, Settings("priya"))!;
        Assert.Equal(AutoReviewStatusKind.Queued, status.Kind);
        Assert.Equal(Tone.Accent, status.Tone);
        Assert.True(status.InList);
        Assert.Equal("priya", status.AskedBy);
        Assert.Contains("@priya asked 1 h ago", status.Sentence);
    }

    [Fact]
    public void The_running_review_wins()
    {
        var pr = Pr();
        var running = AutoReviewProgress.Start(Trigger(pr, Now.AddHours(-1)), Now.AddMinutes(-3)) with { Stage = AutoReviewStage.Reviewing };
        var status = Status(pr, Snapshot(pr, Now.AddHours(-1)), Settings("priya"), running: running)!;
        Assert.Equal(AutoReviewStatusKind.Running, status.Kind);
        Assert.Contains("Claude is reviewing, 3 min", status.Sentence);
    }

    [Fact]
    public void A_request_made_before_the_person_was_marked_tells_how_to_get_a_review_anyway()
    {
        // The case behind this rule: a favourite asked yesterday, and was marked today.
        var pr = Pr(author: "OlleIBinder", draft: true);
        var settings = Settings() with { People = new[] { new AutoReviewPerson("OlleIBinder", Now.AddMinutes(-10)) } };
        var status = Status(pr, Snapshot(pr, Now.AddDays(-1)), settings)!;
        Assert.Equal(AutoReviewStatusKind.AskedTooEarly, status.Kind);
        Assert.True(status.InList);
        Assert.Contains("before you let them ask", status.Sentence);
        Assert.Contains("\"@alex review, please\"", status.Sentence);
        Assert.Empty(AutoReviewPlanner.Plan(Snapshot(pr, Now.AddDays(-1)), Array.Empty<PrMention>(), settings, NoRecords, Now, Now));
    }

    [Fact]
    public void A_request_made_before_the_feature_was_switched_on_is_too_early_too()
    {
        var pr = Pr();
        var status = Status(pr, Snapshot(pr, On.AddHours(-1)), Settings("priya"))!;
        Assert.Equal(AutoReviewStatusKind.AskedTooEarly, status.Kind);
        Assert.Contains("before you switched automatic reviews on", status.Sentence);
    }

    [Fact]
    public void A_draft_waits_until_it_is_ready()
    {
        var pr = Pr(draft: true);
        var status = Status(pr, Snapshot(pr, Now.AddHours(-1)), Settings("priya"))!;
        Assert.Equal(AutoReviewStatusKind.WaitsForReady, status.Kind);
        Assert.Equal(Tone.Neutral, status.Tone);
    }

    [Fact]
    public void Off_and_not_marked_are_for_the_inspector_only()
    {
        var pr = Pr();
        var snapshot = Snapshot(pr, Now.AddHours(-1));
        var off = Status(pr, snapshot, Settings("priya") with { Enabled = false })!;
        Assert.Equal(AutoReviewStatusKind.Off, off.Kind);
        Assert.False(off.InList);

        var notMarked = Status(pr, snapshot, Settings("jonas"))!;
        Assert.Equal(AutoReviewStatusKind.NotMarked, notMarked.Kind);
        Assert.False(notMarked.InList);
        Assert.Equal("priya", notMarked.AskedBy);
    }

    [Fact]
    public void Blocked_and_the_daily_limit_are_warnings()
    {
        var pr = Pr();
        var snapshot = Snapshot(pr, Now.AddHours(-1));
        var blocked = Status(pr, snapshot, Settings("priya"), blocked: "Writes are off.")!;
        Assert.Equal(AutoReviewStatusKind.Blocked, blocked.Kind);
        Assert.Equal("Writes are off.", blocked.Sentence);
        Assert.Equal(Tone.Warning, blocked.Tone);

        var other = Pr("b");
        var used = Enumerable.Range(0, 2)
            .Select(i => AutoReviewRecord.Start(Trigger(other, Now.AddHours(-3).AddMinutes(i)), Now.AddHours(-2)) with { Key = "k" + i, State = AutoReviewState.Posted })
            .ToList();
        var limited = Status(pr, snapshot, Settings("priya") with { MaxPerDay = 2 }, used)!;
        Assert.Equal(AutoReviewStatusKind.LimitReached, limited.Kind);
    }

    [Fact]
    public void Records_say_what_happened()
    {
        var pr = Pr();
        var at = Now.AddHours(-1);
        var snapshot = Snapshot(pr, at);
        var start = AutoReviewRecord.Start(Trigger(pr, at), Now.AddMinutes(-30));

        var posted = Status(pr, snapshot, Settings("priya"), new[] { start with { State = AutoReviewState.Posted, Comments = 2, At = Now.AddMinutes(-20) } })!;
        Assert.Equal(AutoReviewStatusKind.Posted, posted.Kind);
        Assert.Contains("20 min ago, 2 comments for @priya.", posted.Sentence);

        var retrying = Status(pr, snapshot, Settings("priya"), new[] { start with { State = AutoReviewState.Failed, Detail = "No diff." } })!;
        Assert.Equal(AutoReviewStatusKind.Retrying, retrying.Kind);
        Assert.Equal("Not posted: No diff. It is tried once more at a coming refresh.", retrying.Sentence);

        var failed = Status(pr, snapshot, Settings("priya"), new[] { start with { State = AutoReviewState.Failed, Detail = "No diff", Attempts = 2 } })!;
        Assert.Equal(AutoReviewStatusKind.Failed, failed.Kind);
        Assert.Equal("Not posted: No diff.", failed.Sentence);

        var cut = Status(pr, snapshot, Settings("priya"), new[] { start })!;
        Assert.Equal(AutoReviewStatusKind.CutShort, cut.Kind);
        Assert.Equal(Tone.Warning, cut.Tone);
    }

    [Fact]
    public void A_new_request_after_a_finished_review_is_judged_on_its_own()
    {
        var pr = Pr();
        var first = AutoReviewRecord.Start(Trigger(pr, Now.AddDays(-1)), Now.AddDays(-1)) with { State = AutoReviewState.Posted };
        var status = Status(pr, Snapshot(pr, Now.AddHours(-1)), Settings("priya"), new[] { first })!;
        Assert.Equal(AutoReviewStatusKind.Queued, status.Kind);
    }

    [Fact]
    public void Nothing_is_said_without_a_request_or_record_and_never_about_the_viewers_own_pull_request()
    {
        var pr = Pr();
        Assert.Null(Status(pr, Snapshot(pr, null), Settings("priya")));
        var own = Pr(author: "alex");
        Assert.Null(Status(own, Snapshot(own, Now.AddHours(-1)), Settings("priya")));
        var bot = Pr(author: "renovate[bot]");
        Assert.Null(Status(bot, Snapshot(bot, Now.AddHours(-1)), Settings("priya")));
    }

    private static AutoReviewTrigger Pressed(PullRequest pr, DateTimeOffset at) =>
        new(AutoReviewPlanner.ManualKey(pr.Id, at), AutoReviewTriggerKind.Manual, pr.Id, pr.Repo, pr.Number, pr.Title, pr.Url, "alex", at);

    [Fact]
    public void A_press_on_auto_review_now_is_queued_whatever_the_rules_for_requests_say()
    {
        // Feature off, nobody marked, a draft that nobody asked about personally: the press still counts.
        var pr = Pr(draft: true);
        var status = Status(pr, Snapshot(pr, null), Settings() with { Enabled = false }, requested: Pressed(pr, Now.AddMinutes(-2)))!;
        Assert.Equal(AutoReviewStatusKind.Queued, status.Kind);
        Assert.Contains("You asked for it 2 min ago", status.Sentence);

        var blocked = Status(pr, Snapshot(pr, null), Settings(), requested: Pressed(pr, Now), blocked: "Writes are off.")!;
        Assert.Equal(AutoReviewStatusKind.Blocked, blocked.Kind);

        // A press on another pull request says nothing about this one.
        Assert.Null(Status(pr, Snapshot(pr, null), Settings(), requested: Pressed(Pr("b"), Now)));
    }

    [Fact]
    public void The_button_is_offered_when_pressing_would_add_something()
    {
        var pr = Pr();
        var snapshot = Snapshot(pr, Now.AddHours(-1));
        Assert.Equal("Auto-review now", AutoReviewStatusOf.NowLabel(null, pr, "alex"));
        Assert.Equal("Auto-review now", AutoReviewStatusOf.NowLabel(Status(pr, snapshot, Settings("jonas")), pr, "alex"));
        Assert.Null(AutoReviewStatusOf.NowLabel(Status(pr, snapshot, Settings("priya")), pr, "alex"));

        var posted = AutoReviewRecord.Start(Trigger(pr, Now.AddHours(-1)), Now.AddMinutes(-30)) with { State = AutoReviewState.Posted };
        Assert.Equal("Auto-review again", AutoReviewStatusOf.NowLabel(Status(pr, snapshot, Settings("priya"), new[] { posted }), pr, "alex"));

        Assert.Null(AutoReviewStatusOf.NowLabel(null, Pr(author: "Alex"), "alex"));
        Assert.Null(AutoReviewStatusOf.NowLabel(null, pr, ""));
    }
}
