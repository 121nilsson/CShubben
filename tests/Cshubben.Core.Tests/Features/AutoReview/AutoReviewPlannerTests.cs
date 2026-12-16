using Cshubben.Core.Composition;
using Cshubben.Core.Features.AutoReview;
using Cshubben.Core.Features.GitHub;
using Cshubben.Core.Features.Settings;
using Cshubben.Core.Model;
using Xunit;

namespace Cshubben.Core.Tests.AutoReviewTests;

public class AutoReviewPlannerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset On = Now.AddDays(-2);
    private static readonly IReadOnlyList<PrMention> NoMentions = Array.Empty<PrMention>();
    private static readonly IReadOnlyList<AutoReviewRecord> NoRecords = Array.Empty<AutoReviewRecord>();

    private static AutoReviewSettings Settings(params string[] people) => new()
    {
        Enabled = true,
        Since = On,
        People = people.Select(p => new AutoReviewPerson(p, On)).ToList(),
    };

    private static PullRequest Pr(string id, string author = "priya", bool draft = false, int number = 7) =>
        new(id, PrRole.ReviewRequested, "acme/api", number, "Title " + id, "https://github.com/acme/api/pull/" + number, author, draft,
            Now.AddDays(-3), Now.AddHours(-1), 10, 2, 1, ReviewDecision.ReviewRequired, CiState.Success, MergeState.Mergeable, 0, 0, "branch");

    private static HubSnapshot Snapshot(params (PullRequest Pr, DateTimeOffset? At, string? By)[] reviews) =>
        new("alex", Array.Empty<PullRequest>(), reviews.Select(r => r.Pr).ToList(),
            reviews.ToDictionary(r => r.Pr.Id, r => new ReviewInfo(r.Pr.Id, r.At is not null, null, Now.AddHours(-2), ReviewDecision.None, null, r.At, r.By)),
            Array.Empty<FeedItem>(), Now);

    private static PrMention Mention(string prId, string author, params MentionComment[] comments) =>
        new(prId, "acme/web", 31, "Web " + prId, "https://github.com/acme/web/pull/31", author, false, comments);

    private static MentionComment Comment(string id, string author, string body, double hoursAgo = 1) =>
        new(id, author, body, Now.AddHours(-hoursAgo), "https://github.com/acme/web/pull/31#issuecomment-" + id);

    private static IReadOnlyList<AutoReviewTrigger> Plan(
        HubSnapshot snapshot, AutoReviewSettings settings, IReadOnlyList<PrMention>? mentions = null, IReadOnlyList<AutoReviewRecord>? records = null) =>
        AutoReviewPlanner.Plan(snapshot, mentions ?? NoMentions, settings, records ?? NoRecords, Now, Now.AddMinutes(-5));

    private static AutoReviewRecord Record(AutoReviewTrigger t, AutoReviewState state, int attempts = 1, double minutesAgo = 10) =>
        AutoReviewRecord.Start(t, Now.AddMinutes(-minutesAgo)) with { State = state, Attempts = attempts };

    [Fact]
    public void A_review_request_from_a_marked_favourite_gets_a_review()
    {
        var asked = Now.AddHours(-1);
        var t = Assert.Single(Plan(Snapshot((Pr("a"), asked, "Priya")), Settings("priya")));
        Assert.Equal(AutoReviewTriggerKind.ReviewRequest, t.Kind);
        Assert.Equal("request:a:" + asked.UtcTicks, t.Key);
        Assert.Equal("priya", t.AskedBy);
        Assert.Equal("acme/api", t.Repo);
        Assert.Equal(7, t.Number);
        Assert.Equal(1, t.Attempt);
    }

    [Fact]
    public void Nothing_happens_while_the_feature_is_off_or_nobody_is_marked()
    {
        var snapshot = Snapshot((Pr("a"), Now.AddHours(-1), "priya"));
        Assert.Empty(Plan(snapshot, Settings("priya") with { Enabled = false }));
        Assert.Empty(Plan(snapshot, Settings()));
    }

    [Fact]
    public void The_person_who_asked_must_be_marked_not_the_author()
    {
        // jonas (not marked) asked on priya's pull request: no. priya (marked) asked on tom's: yes.
        Assert.Empty(Plan(Snapshot((Pr("a", author: "priya"), Now.AddHours(-1), "jonas")), Settings("priya")));
        Assert.Single(Plan(Snapshot((Pr("b", author: "tom"), Now.AddHours(-1), "priya")), Settings("priya")));
    }

    [Fact]
    public void An_unknown_requester_falls_back_to_the_author()
    {
        Assert.Single(Plan(Snapshot((Pr("a", author: "priya"), Now.AddHours(-1), null)), Settings("priya")));
        Assert.Empty(Plan(Snapshot((Pr("a", author: "tom"), Now.AddHours(-1), null)), Settings("priya")));
    }

    [Fact]
    public void A_team_request_a_draft_a_bot_and_the_viewer_never_start_a_review()
    {
        Assert.Empty(Plan(Snapshot((Pr("team"), null, null)), Settings("priya")));
        Assert.Empty(Plan(Snapshot((Pr("draft", draft: true), Now.AddHours(-1), "priya")), Settings("priya")));
        Assert.Empty(Plan(Snapshot((Pr("bot", author: "renovate[bot]"), Now.AddHours(-1), "renovate[bot]")), Settings("renovate[bot]")));
        Assert.Empty(Plan(Snapshot((Pr("me"), Now.AddHours(-1), "alex")), Settings("alex")));
    }

    [Fact]
    public void What_was_asked_before_the_feature_was_on_or_the_person_was_marked_is_left_alone()
    {
        var snapshot = Snapshot((Pr("a"), Now.AddHours(-3), "priya"));
        Assert.Single(Plan(snapshot, Settings("priya")));
        Assert.Empty(Plan(snapshot, Settings("priya") with { Since = Now.AddHours(-1) }));
        Assert.Empty(Plan(snapshot, Settings() with { People = new[] { new AutoReviewPerson("priya", Now.AddHours(-1)) } }));
    }

    [Fact]
    public void Without_a_since_in_the_settings_the_fallback_is_used()
    {
        var settings = Settings("priya") with { Since = null };
        Assert.Empty(Plan(Snapshot((Pr("old"), Now.AddHours(-1), "priya")), settings));
        Assert.Single(Plan(Snapshot((Pr("new"), Now.AddMinutes(-1), "priya")), settings));
    }

    [Fact]
    public void A_comment_that_mentions_the_viewer_and_asks_gets_a_review()
    {
        var mentions = new[] { Mention("w", "tom", Comment("c1", "priya", "@alex review, please")) };
        var t = Assert.Single(Plan(Snapshot(), Settings("priya"), mentions));
        Assert.Equal(AutoReviewTriggerKind.Comment, t.Kind);
        Assert.Equal("comment:c1", t.Key);
        Assert.Equal("w", t.PrId);
        Assert.Equal("acme/web", t.Repo);
    }

    [Fact]
    public void A_comment_that_does_not_ask_or_is_from_someone_else_does_not()
    {
        Assert.Empty(Plan(Snapshot(), Settings("priya"), new[] { Mention("w", "tom", Comment("c1", "priya", "@alex thanks for the hint")) }));
        Assert.Empty(Plan(Snapshot(), Settings("priya"), new[] { Mention("w", "tom", Comment("c1", "jonas", "@alex review please")) }));
        Assert.Empty(Plan(Snapshot(), Settings("priya"), new[] { Mention("w", "tom", Comment("c1", "priya", "@alex review please", hoursAgo: 72)) }));
    }

    [Fact]
    public void The_viewers_own_pull_request_is_never_reviewed_because_someone_else_asked()
    {
        var comment = Comment("c1", "priya", "@alex review please");
        Assert.Empty(Plan(Snapshot(), Settings("priya"), new[] { Mention("w", "Alex", comment) }));
        Assert.Empty(Plan(Snapshot(), Settings("priya"), new[] { Mention("w", "Alex", comment) with { IsDraft = true } }));
    }

    [Fact]
    public void The_viewer_can_ask_for_themself_in_a_comment_on_any_pull_request()
    {
        // Nobody is marked, the author is not a favourite, and it works on the viewer's own pull request and on a draft.
        var own = Comment("c1", "Alex", "@alex review please");
        var t = Assert.Single(Plan(Snapshot(), Settings(), new[] { Mention("w", "tom", own) }));
        Assert.Equal(("comment:c1", AutoReviewTriggerKind.Comment, "Alex"), (t.Key, t.Kind, t.AskedBy));
        Assert.Single(Plan(Snapshot(), Settings(), new[] { Mention("w", "alex", own) }));
        Assert.Single(Plan(Snapshot(), Settings(), new[] { Mention("w", "tom", own) with { IsDraft = true } }));
    }

    [Fact]
    public void The_viewers_own_comment_must_ask_and_must_be_newer_than_the_switch()
    {
        Assert.Empty(Plan(Snapshot(), Settings(), new[] { Mention("w", "tom", Comment("c1", "alex", "@alex note to self: check the retry loop")) }));
        Assert.Empty(Plan(Snapshot(), Settings(), new[] { Mention("w", "tom", Comment("c1", "alex", "review please")) }));
        Assert.Empty(Plan(Snapshot(), Settings(), new[] { Mention("w", "tom", Comment("c1", "alex", "@alex review please", hoursAgo: 72)) }));
        Assert.Empty(Plan(Snapshot(), Settings() with { Enabled = false }, new[] { Mention("w", "tom", Comment("c1", "alex", "@alex review please")) }));
    }

    [Fact]
    public void Being_set_as_reviewer_by_oneself_starts_nothing()
    {
        Assert.Empty(Plan(Snapshot((Pr("a", author: "priya"), Now.AddHours(-1), "alex")), Settings("priya")));
    }

    [Fact]
    public void A_comment_that_asks_on_a_draft_gets_a_review()
    {
        var mentions = new[] { Mention("w", "tom", Comment("c1", "priya", "@alex review please")) with { IsDraft = true } };
        var t = Assert.Single(Plan(Snapshot(), Settings("priya"), mentions));
        Assert.Equal(AutoReviewTriggerKind.Comment, t.Kind);
        Assert.Equal("comment:c1", t.Key);
    }

    [Fact]
    public void One_review_per_pull_request_the_newest_request_wins()
    {
        var snapshot = Snapshot((Pr("a"), Now.AddHours(-3), "priya"));
        var mentions = new[]
        {
            new PrMention("a", "acme/api", 7, "Title a", "https://github.com/acme/api/pull/7", "tom", false,
                new[] { Comment("c1", "priya", "@alex please review", hoursAgo: 2), Comment("c2", "priya", "@alex PTAL", hoursAgo: 1) }),
        };
        var t = Assert.Single(Plan(snapshot, Settings("priya"), mentions));
        Assert.Equal("comment:c2", t.Key);
    }

    [Fact]
    public void A_posted_or_skipped_request_is_never_answered_again()
    {
        var snapshot = Snapshot((Pr("a"), Now.AddHours(-1), "priya"));
        var t = Plan(snapshot, Settings("priya")).Single();
        Assert.Empty(Plan(snapshot, Settings("priya"), records: new[] { Record(t, AutoReviewState.Posted) }));
        Assert.Empty(Plan(snapshot, Settings("priya"), records: new[] { Record(t, AutoReviewState.Skipped) }));
    }

    [Fact]
    public void A_posted_review_also_answers_earlier_requests_on_the_same_pull_request()
    {
        var snapshot = Snapshot((Pr("a"), Now.AddHours(-3), "priya"));
        var mentions = new[]
        {
            new PrMention("a", "acme/api", 7, "Title a", "https://github.com/acme/api/pull/7", "tom", false,
                new[] { Comment("c1", "priya", "@alex please review", hoursAgo: 2) }),
        };
        var comment = Plan(snapshot, Settings("priya"), mentions).Single();
        Assert.Equal("comment:c1", comment.Key);

        // The comment's review was posted 10 minutes ago: the older review request must not start a second one.
        Assert.Empty(Plan(snapshot, Settings("priya"), mentions, new[] { Record(comment, AutoReviewState.Posted) }));

        // A request made after that review is a new one.
        var later = Snapshot((Pr("a"), Now.AddMinutes(-2), "priya"));
        Assert.Single(Plan(later, Settings("priya"), mentions, new[] { Record(comment, AutoReviewState.Posted) }));
    }

    [Fact]
    public void A_failed_request_is_tried_once_more_and_then_left()
    {
        var snapshot = Snapshot((Pr("a"), Now.AddHours(-1), "priya"));
        var t = Plan(snapshot, Settings("priya")).Single();

        var retry = Assert.Single(Plan(snapshot, Settings("priya"), records: new[] { Record(t, AutoReviewState.Failed, attempts: 1) }));
        Assert.Equal(2, retry.Attempt);
        Assert.Empty(Plan(snapshot, Settings("priya"), records: new[] { Record(t, AutoReviewState.Failed, attempts: AutoReviewPlanner.MaxAttempts) }));
    }

    [Fact]
    public void A_review_that_is_running_is_not_started_again_but_a_dead_one_is()
    {
        var snapshot = Snapshot((Pr("a"), Now.AddHours(-1), "priya"));
        var t = Plan(snapshot, Settings("priya")).Single();

        Assert.Empty(Plan(snapshot, Settings("priya"), records: new[] { Record(t, AutoReviewState.Started, minutesAgo: 5) }));
        var again = Assert.Single(Plan(snapshot, Settings("priya"), records: new[] { Record(t, AutoReviewState.Started, minutesAgo: 45) }));
        Assert.Equal(2, again.Attempt);
    }

    [Fact]
    public void The_daily_limit_holds_the_rest_back_oldest_first()
    {
        var snapshot = Snapshot(
            (Pr("a", number: 1), Now.AddHours(-3), "priya"),
            (Pr("b", number: 2), Now.AddHours(-2), "priya"),
            (Pr("c", number: 3), Now.AddHours(-1), "priya"));
        var settings = Settings("priya") with { MaxPerDay = 2 };

        Assert.Equal(new[] { "a", "b" }, Plan(snapshot, settings).Select(t => t.PrId));

        var done = Plan(snapshot, settings).Select(t => Record(t, AutoReviewState.Posted)).ToList();
        Assert.Empty(Plan(snapshot, settings, records: done));

        // Yesterday's reviews no longer count.
        var old = done.Select(r => r with { At = Now.AddHours(-30) }).ToList();
        Assert.Equal(new[] { "c" }, Plan(snapshot, settings, records: old).Select(t => t.PrId));
    }

    [Fact]
    public void The_card_says_why_nothing_can_be_posted()
    {
        Assert.Null(AutoReviewPlanner.Blocked(Settings("priya") with { Enabled = false }, false, false));
        Assert.Contains("writes to GitHub are off", AutoReviewPlanner.Blocked(Settings("priya"), false, true));
        Assert.Contains("Claude Code is not installed", AutoReviewPlanner.Blocked(Settings("priya"), true, false));
        Assert.Null(AutoReviewPlanner.Blocked(Settings("priya"), true, true));
        // Nobody marked is fine: the user can still ask for themself.
        Assert.Null(AutoReviewPlanner.Blocked(Settings(), true, true));
    }
}
