using Cshubben.Core.Composition;
using Cshubben.Core.Features.Notifications;
using Cshubben.Core.Logic;
using Cshubben.Core.Model;
using Xunit;

namespace Cshubben.Core.Tests.Features.Notifications;

public class NeedsYouQueueTests
{
    private static readonly DateTimeOffset Now = N.T0;

    private static HubSnapshot Snap(IEnumerable<PullRequest>? authored = null, IEnumerable<PullRequest>? reviews = null, params ReviewInfo[] infos) =>
        N.Snap(authored, reviews, null, infos.ToDictionary(i => i.PrId));

    private static PullRequest Fresh(string id, ReviewDecision review = ReviewDecision.None, CiState ci = CiState.Pending, MergeState merge = MergeState.Mergeable,
        PrRole role = PrRole.Authored, bool draft = false, int updatedMinutes = 0, int number = 1) =>
        N.Pr(id, "acme/api", number, role, review, ci, merge, 0, draft, updatedMinutes);

    private static NeedsSignals Signals(bool mainRed = false, bool deployFailed = false, bool spike = false, bool outOfSync = false)
    {
        var repos = new List<WatchedRepoState>
        {
            new("acme/api", mainRed, "7", "main is red: CI", deployFailed ? new[] { new WatchedDeployFailure("production", "9") } : Array.Empty<WatchedDeployFailure>()),
        };
        var spikes = spike ? new[] { new WatchedErrorSpike("binders-api", "binders-api:1", "181 / h now, 7.5× the usual rate") } : Array.Empty<WatchedErrorSpike>();
        var linear = outOfSync ? new WatchedLinear(Array.Empty<WatchedIssue>(), new[] { new WatchedOutOfSync("k", "API-12", "PR merged, issue still open", "u") }) : null;
        return new NeedsSignals(repos, spikes, linear);
    }

    [Fact]
    public void Nothing_to_do_gives_an_empty_queue()
    {
        var queue = NeedsYouQueue.Build(Snap(new[] { Fresh("a", ReviewDecision.None, CiState.Pending) }), NeedsSignals.None, Now);

        Assert.Empty(queue);
    }

    [Fact]
    public void Broken_shared_things_come_before_your_own_work()
    {
        var snap = Snap(new[] { Fresh("fail", ci: CiState.Failure) }, new[] { Fresh("rev", ReviewDecision.None, role: PrRole.ReviewRequested) });

        var queue = NeedsYouQueue.Build(snap, Signals(mainRed: true, deployFailed: true, spike: true, outOfSync: true), Now);

        Assert.Equal(
            new[] { NeedKind.MainRed, NeedKind.ErrorSpike, NeedKind.DeployFailed, NeedKind.PullRequest, NeedKind.Review, NeedKind.LinearSync },
            queue.Select(i => i.Kind).ToArray());
    }

    [Fact]
    public void Own_pull_requests_rank_blocked_then_merge_then_feedback()
    {
        var snap = Snap(new[]
        {
            Fresh("merge", ReviewDecision.Approved, CiState.Success),
            Fresh("changes", ReviewDecision.ChangesRequested, CiState.Success),
            Fresh("ci", ReviewDecision.None, CiState.Failure),
            Fresh("conflict", ReviewDecision.None, CiState.Success, MergeState.Conflicting),
        });

        var ids = NeedsYouQueue.Build(snap, null, Now).Select(i => i.PrId).ToList();

        Assert.Equal(new[] { "ci", "conflict" }.OrderBy(x => x).ToList(), ids.Take(2).OrderBy(x => x).ToList());
        Assert.Equal("merge", ids[2]);
        Assert.Equal("changes", ids[3]);
    }

    [Fact]
    public void Something_that_waited_longer_goes_first_among_equals_up_to_ten_points()
    {
        var old = Fresh("old", ReviewDecision.None, CiState.Failure, updatedMinutes: -60 * 24 * 5);
        var young = Fresh("young", ReviewDecision.None, CiState.Failure, updatedMinutes: -60);
        var ancient = Fresh("ancient", ReviewDecision.None, CiState.Failure, updatedMinutes: -60 * 24 * 400);

        var queue = NeedsYouQueue.Build(Snap(new[] { young, old, ancient }), null, Now);

        Assert.Equal(new[] { "ancient", "old", "young" }, queue.Select(i => i.PrId).ToArray());
        Assert.Equal(NeedsYouQueue.OwnBlockedScore + NeedsYouQueue.MaxAgeBonus, queue[0].Score);
        Assert.Equal(NeedsYouQueue.OwnBlockedScore + 5, queue[1].Score);
        Assert.Equal(NeedsYouQueue.OwnBlockedScore, queue[2].Score);
    }

    [Fact]
    public void A_re_review_and_a_direct_request_outrank_a_plain_review_request_and_drafts_are_left_out()
    {
        var reReview = Fresh("re", role: PrRole.ReviewRequested);
        var direct = Fresh("direct", role: PrRole.ReviewRequested);
        var team = Fresh("team", role: PrRole.ReviewRequested);
        var draft = Fresh("draft", role: PrRole.ReviewRequested, draft: true);
        var infos = new[]
        {
            new ReviewInfo("re", true, Now.AddDays(-1), Now, ReviewDecision.Approved),
            new ReviewInfo("direct", true, null, Now, ReviewDecision.None),
            new ReviewInfo("team", false, null, Now, ReviewDecision.None),
            new ReviewInfo("draft", true, null, Now, ReviewDecision.None),
        };

        var ids = NeedsYouQueue.Build(Snap(null, new[] { team, draft, direct, reReview }, infos), null, Now).Select(i => i.PrId).ToArray();

        Assert.Equal(new[] { "re", "direct", "team" }, ids);
    }

    [Fact]
    public void A_main_that_is_not_red_and_no_failures_add_nothing_and_keys_are_unique()
    {
        var queue = NeedsYouQueue.Build(Snap(), Signals(), Now);
        Assert.Empty(queue);

        var many = NeedsYouQueue.Build(Snap(new[] { Fresh("a", ci: CiState.Failure), Fresh("b", ci: CiState.Failure) }), Signals(mainRed: true, deployFailed: true), Now);
        Assert.Equal(many.Count, many.Select(i => i.Key).Distinct().Count());
    }

    [Fact]
    public void Items_carry_what_the_page_needs_to_open_them()
    {
        var queue = NeedsYouQueue.Build(Snap(new[] { Fresh("a", ci: CiState.Failure, number: 12) }), Signals(mainRed: true, spike: true), Now);

        Assert.Equal("acme/api", queue.First(i => i.Kind == NeedKind.MainRed).Repo);
        Assert.Equal("binders-api", queue.First(i => i.Kind == NeedKind.ErrorSpike).App);
        var pr = queue.First(i => i.Kind == NeedKind.PullRequest);
        Assert.Equal("a", pr.PrId);
        Assert.StartsWith("acme/api#12 ", pr.Title);
    }

    [Theory]
    [InlineData(-3, 0)]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(9, 9)]
    [InlineData(500, 10)]
    public void The_age_bonus_is_a_point_a_day_between_zero_and_ten(int days, int expected) =>
        Assert.Equal(expected, NeedsYouQueue.AgeBonus(Now.AddDays(-days), Now));

    // ---- long review queues, bots, wording

    private static PullRequest Req(string id, string author = "alice", int updatedMinutes = 0) =>
        N.Pr(id, "acme/api", 1, PrRole.ReviewRequested, ReviewDecision.None, CiState.Success, MergeState.Mergeable, 0, false, updatedMinutes, author);

    [Fact]
    public void Only_three_review_requests_are_listed_and_the_rest_are_one_summary_row()
    {
        var reviews = Enumerable.Range(1, 10).Select(i => Req("r" + i)).ToList();

        var queue = NeedsYouQueue.Build(Snap(null, reviews), null, Now);

        Assert.Equal(NeedsYouQueue.MaxReviews, queue.Count(i => i.Kind == NeedKind.Review));
        var backlog = Assert.Single(queue, i => i.Kind == NeedKind.ReviewBacklog);
        Assert.Equal("7 more review requests", backlog.Title);
        Assert.Null(backlog.PrId);
    }

    [Fact]
    public void A_short_review_queue_has_no_summary_row()
    {
        var queue = NeedsYouQueue.Build(Snap(null, new[] { Req("a"), Req("b") }), null, Now);

        Assert.DoesNotContain(queue, i => i.Kind == NeedKind.ReviewBacklog);
        Assert.Equal(2, queue.Count);
    }

    [Fact]
    public void Bots_rank_below_people_and_end_up_in_the_summary_row_first()
    {
        var reviews = new[]
        {
            Req("bot1", "dependabot[bot]"), Req("bot2", "renovate"), Req("p1", "alice"), Req("p2", "bob"), Req("p3", "carol"), Req("p4", "dave"),
        };

        var queue = NeedsYouQueue.Build(Snap(null, reviews), null, Now);

        Assert.DoesNotContain(queue, i => i.PrId is "bot1" or "bot2");
        var backlog = Assert.Single(queue, i => i.Kind == NeedKind.ReviewBacklog);
        Assert.Equal("3 more review requests", backlog.Title);
        Assert.Contains("2 are from bots", backlog.Reason);
    }

    [Theory]
    [InlineData("dependabot[bot]", true)]
    [InlineData("Dependabot", true)]
    [InlineData("renovate-bot", true)]
    [InlineData("github-actions[bot]", true)]
    [InlineData("alice", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Bots_are_told_from_people(string? author, bool expected) => Assert.Equal(expected, NeedsYouQueue.IsBot(author));

    [Fact]
    public void A_pull_request_ready_to_merge_ranks_above_a_review_request()
    {
        var queue = NeedsYouQueue.Build(Snap(new[] { Fresh("m", ReviewDecision.Approved, CiState.Success) }, new[] { Req("r") }), null, Now);

        Assert.Equal(new[] { "m", "r" }, queue.Select(i => i.PrId).ToArray());
    }

    [Fact]
    public void The_reason_is_the_short_label_and_how_long_it_has_waited()
    {
        var fresh = NeedsYouQueue.Build(Snap(new[] { Fresh("a", ci: CiState.Failure, updatedMinutes: -60) }), null, Now).Single();
        var old = NeedsYouQueue.Build(Snap(new[] { Fresh("a", ci: CiState.Failure, updatedMinutes: -60 * 24 * 12) }), null, Now).Single();

        Assert.Equal("Fix failing CI", fresh.Reason);
        Assert.Equal("Fix failing CI · last activity 12 days ago", old.Reason);
    }
}
