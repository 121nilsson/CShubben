using Cshubben.Core.Composition;
using Cshubben.Core.Features.Notes;
using Cshubben.Core.Features.Notifications;
using Cshubben.Core.Features.Start;
using Cshubben.Core.Logic;
using Cshubben.Core.Model;
using Cshubben.Core.Tests.Features.Notifications;
using Xunit;

namespace Cshubben.Core.Tests.Features.Start;

public class FlightLaneTests
{
    [Fact]
    public void Each_pull_request_lands_in_the_stage_that_matches_its_state()
    {
        Assert.Equal(FlightStage.Draft, FlightLane.StageOf(N.Pr(draft: true, ci: CiState.Failure)));
        Assert.Equal(FlightStage.Blocked, FlightLane.StageOf(N.Pr(ci: CiState.Failure)));
        Assert.Equal(FlightStage.Blocked, FlightLane.StageOf(N.Pr(merge: MergeState.Conflicting, review: ReviewDecision.Approved, ci: CiState.Success)));
        Assert.Equal(FlightStage.Ready, FlightLane.StageOf(N.Pr(review: ReviewDecision.Approved, ci: CiState.Success)));
        Assert.Equal(FlightStage.Changes, FlightLane.StageOf(N.Pr(review: ReviewDecision.ChangesRequested, ci: CiState.Success)));
        Assert.Equal(FlightStage.Changes, FlightLane.StageOf(N.Pr(ci: CiState.Success) with { UnresolvedThreads = 2 }));
        Assert.Equal(FlightStage.Review, FlightLane.StageOf(N.Pr(ci: CiState.Pending)));
    }

    [Fact]
    public void All_five_stages_are_always_there_in_road_order_and_empty_ones_are_quiet()
    {
        var lane = FlightLane.Build([N.Pr("a", ci: CiState.Failure)]);

        Assert.Equal([FlightStage.Draft, FlightStage.Review, FlightStage.Changes, FlightStage.Blocked, FlightStage.Ready], lane.Select(c => c.Stage));
        Assert.Equal(Tone.Danger, lane.Single(c => c.Stage == FlightStage.Blocked).Tone);
        Assert.All(lane.Where(c => c.Stage != FlightStage.Blocked), c => Assert.Equal(Tone.Neutral, c.Tone));
    }

    [Fact]
    public void Within_a_stage_the_one_that_waited_longest_comes_first()
    {
        var lane = FlightLane.Build([N.Pr("new", updatedMinutes: -10), N.Pr("old", updatedMinutes: -600)]);

        Assert.Equal(["old", "new"], lane.Single(c => c.Stage == FlightStage.Review).Prs.Select(p => p.Id));
    }
}

public class StartBriefTests
{
    private static NeedsSignals Signals(bool mainRed = false, bool spike = false, bool deployFailed = false, WatchedLinear? linear = null) =>
        new([new WatchedRepoState("acme/api", mainRed, "7", "CI", deployFailed ? [new WatchedDeployFailure("production", "9")] : [])],
            spike ? [new WatchedErrorSpike("billing", "billing:1", "lots")] : [],
            linear);

    [Fact]
    public void Date_line_is_weekday_day_and_month_in_english() =>
        Assert.Equal("Wednesday 2 December", StartBrief.DateLine(new DateTimeOffset(2026, 12, 2, 8, 41, 0, TimeSpan.FromHours(1))));

    [Fact]
    public void Empty_queue_says_all_is_quiet_and_does_not_claim_main_is_green_without_a_check()
    {
        var text = StartBrief.Headline([], NeedsSignals.None);

        Assert.Equal("Nothing needs you right now. A good time for deep work.", text);
    }

    [Fact]
    public void Green_main_is_mentioned_once_a_check_has_seen_it()
    {
        Assert.StartsWith("Main is green.", StartBrief.Headline([], Signals()));
    }

    [Fact]
    public void Urgent_shared_problems_lead_and_the_summary_keeps_to_three_facts()
    {
        var signals = Signals(mainRed: true, spike: true);
        var snap = N.Snap([N.Pr("a", ci: CiState.Failure)], [N.Review("r1"), N.Review("r2", 10)]);
        var queue = NeedsYouQueue.Build(snap, signals, N.T0);

        Assert.Equal("Main is red in acme/api. Errors are spiking in billing. 2 reviews wait on you.", StartBrief.Headline(queue, signals));
    }

    [Fact]
    public void Your_own_blocked_and_mergeable_work_is_counted()
    {
        var snap = N.Snap([N.Pr("a", ci: CiState.Failure), N.Pr("b", review: ReviewDecision.Approved, ci: CiState.Success)]);

        Assert.Equal("1 of your pull requests is blocked. 1 is ready to merge.", StartBrief.Headline(NeedsYouQueue.Build(snap, null, N.T0), null));
    }

    [Fact]
    public void Green_main_alone_still_says_how_much_needs_you()
    {
        var snap = N.Snap([N.Pr("a", ci: CiState.Success) with { UnresolvedThreads = 1 }]);

        Assert.Equal("Main is green. 1 thing needs you.", StartBrief.Headline(NeedsYouQueue.Build(snap, Signals(), N.T0), Signals()));
    }

    [Fact]
    public void Review_backlog_rows_count_towards_the_reviews_waiting()
    {
        var reviews = Enumerable.Range(1, 5).Select(i => N.Review("r" + i, i)).ToList();
        var queue = NeedsYouQueue.Build(N.Snap(null, reviews), null, N.T0);

        Assert.Contains("5 reviews wait on you.", StartBrief.Headline(queue, null));
    }

    [Fact]
    public void Health_is_quiet_and_says_not_checked_before_the_background_check_runs()
    {
        var tiles = StartBrief.Health(null);

        Assert.Equal(["Main", "Errors", "Linear"], tiles.Select(t => t.Label));
        Assert.Equal("Not checked yet", tiles[0].Value);
        Assert.All(tiles, t => Assert.Equal(Tone.Neutral, t.Tone));
    }

    [Fact]
    public void Health_spends_colour_only_on_trouble()
    {
        var linear = new WatchedLinear([], [new WatchedOutOfSync("k", "API-1", "x", "u")]);
        var tiles = StartBrief.Health(Signals(mainRed: true, spike: true, linear: linear));

        Assert.Equal([Tone.Danger, Tone.Danger, Tone.Warning], tiles.Select(t => t.Tone));
        Assert.Equal("1 red", tiles[0].Value);
        Assert.Equal("billing", tiles[1].Hint);

        var calm = StartBrief.Health(Signals(linear: new WatchedLinear([], [])));
        Assert.All(calm, t => Assert.Equal(Tone.Neutral, t.Tone));
        Assert.Equal("Green", calm[0].Value);
    }

    [Fact]
    public void A_failed_deploy_on_a_green_main_is_a_warning()
    {
        var main = StartBrief.Health(Signals(deployFailed: true))[0];

        Assert.Equal(("Green", Tone.Warning), (main.Value, main.Tone));
    }
}

public class QuickCaptureTests
{
    [Fact]
    public void Whitespace_is_not_a_note() =>
        Assert.Null(QuickCapture.ToNote("  \n ", CaptureKind.Note, N.T0));

    [Fact]
    public void First_line_is_the_title_and_the_whole_text_is_the_body()
    {
        var note = QuickCapture.ToNote("  Cache tenants per request\nsecond line ", CaptureKind.Note, N.T0)!;

        Assert.Equal("Cache tenants per request", note.Title);
        Assert.Equal("Cache tenants per request\nsecond line", note.Body);
        Assert.Empty(note.Tags);
        Assert.Equal(N.T0, note.CreatedAt);
    }

    [Fact]
    public void Long_titles_are_cut_with_an_ellipsis()
    {
        var note = QuickCapture.ToNote(new string('x', 100), CaptureKind.Note, N.T0)!;

        Assert.Equal(QuickCapture.MaxTitle, note.Title.Length);
        Assert.EndsWith("…", note.Title);
    }

    [Fact]
    public void An_idea_is_tagged_and_references_become_links()
    {
        var note = QuickCapture.ToNote("Follow up on acme/api#12 and ENG-42.", CaptureKind.Idea, N.T0)!;

        Assert.Equal([QuickCapture.IdeaTag], note.Tags);
        Assert.Equal([("acme/api#12", NoteLinkKind.Pr), ("ENG-42", NoteLinkKind.Issue)], note.Links.Select(l => (l.Target, l.Kind)));
    }
}
