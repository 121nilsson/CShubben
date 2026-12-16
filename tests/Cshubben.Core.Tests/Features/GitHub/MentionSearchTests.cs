using Cshubben.Core.Features.GitHub;
using Cshubben.Core.Model;
using Xunit;

namespace Cshubben.Core.Tests.GitHubTests;

public class MentionSearchTests
{
    private static readonly DateTimeOffset Since = new(2026, 12, 16, 9, 30, 5, TimeSpan.FromHours(1));

    [Fact]
    public void The_search_asks_for_open_pull_requests_that_mention_the_viewer_and_changed_since()
    {
        Assert.Equal(
            "is:pr is:open archived:false mentions:121nilsson updated:>=2026-12-16T08:30:05Z sort:updated-desc",
            MentionSearch.SearchText("121nilsson", Since));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("two words")]
    [InlineData("a b:c")]
    [InlineData("renovate[bot]")]
    public void A_login_that_is_not_a_plain_login_never_reaches_the_search(string? viewer)
    {
        Assert.Contains(" mentions:@me ", MentionSearch.SearchText(viewer, Since));
    }

    [Fact]
    public void The_page_size_stays_in_range()
    {
        Assert.Equal(50, MentionSearch.Variables("alex", Since, 500)["n"]);
        Assert.Equal(1, MentionSearch.Variables("alex", Since, 0)["n"]);
        Assert.Equal(MentionSearch.DefaultPageSize, MentionSearch.Variables("alex", Since)["n"]);
    }

    [Fact]
    public void Pull_requests_come_back_with_the_whole_text_of_their_comments()
    {
        var data = Setup.Parse("""
            { "search": { "nodes": [
              { "id": "PR_1", "number": 31, "title": "Cache listing", "url": "https://github.com/acme/web/pull/31", "isDraft": false,
                "author": { "login": "tom" }, "repository": { "nameWithOwner": "acme/web" },
                "comments": { "nodes": [
                  { "id": "IC_1", "url": "https://github.com/acme/web/pull/31#issuecomment-1", "createdAt": "2026-12-16T10:00:00Z",
                    "author": { "login": "priya" }, "body": "First line.\n\n@alex could you review the eviction part?" },
                  { "id": "", "createdAt": "2026-12-16T10:00:00Z", "author": { "login": "x" }, "body": "no id" },
                  { "id": "IC_2", "createdAt": "2026-12-16T10:00:00Z", "author": null, "body": "deleted user" },
                  { "id": "IC_3", "author": { "login": "x" }, "body": "no time" }
                ] } },
              { "id": "PR_2", "number": 5, "title": "Draft", "url": "u", "isDraft": true, "author": null,
                "repository": { "nameWithOwner": "acme/api" }, "comments": { "nodes": [] } },
              { "number": 9, "repository": { "nameWithOwner": "acme/api" } },
              { }
            ] } }
            """);

        var result = MentionSearch.Parse(data);
        Assert.Equal(2, result.Count);

        var first = result[0];
        Assert.Equal(("PR_1", "acme/web", 31, "Cache listing", "tom", false), (first.PrId, first.Repo, first.Number, first.Title, first.Author, first.IsDraft));
        var comment = Assert.Single(first.Comments);
        Assert.Equal("IC_1", comment.Id);
        Assert.Equal("priya", comment.Author);
        Assert.Contains("@alex could you review the eviction part?", comment.Body);
        Assert.Equal(new DateTimeOffset(2026, 12, 16, 10, 0, 0, TimeSpan.Zero), comment.At);

        Assert.True(result[1].IsDraft);
        Assert.Equal("", result[1].Author);
        Assert.Empty(result[1].Comments);
    }

    [Fact]
    public void An_empty_answer_is_an_empty_list()
    {
        Assert.Empty(MentionSearch.Parse(Setup.Parse("{}")));
        Assert.Empty(MentionSearch.Parse(Setup.Parse("""{ "search": { "nodes": [] } }""")));
    }

    [Fact]
    public void A_pending_personal_request_carries_when_it_was_made_and_by_whom()
    {
        var info = ReviewInfoMapper.FromNode(Setup.Parse("""
            { "id": "P",
              "reviewRequests": { "nodes": [ { "requestedReviewer": { "__typename": "User", "login": "alex" } } ] },
              "timelineItems": { "nodes": [
                { "createdAt": "2026-12-10T08:00:00Z", "actor": { "login": "tom" }, "requestedReviewer": { "__typename": "User", "login": "Alex" } },
                { "createdAt": "2026-12-15T08:00:00Z", "actor": { "login": "priya" }, "requestedReviewer": { "__typename": "User", "login": "alex" } },
                { "createdAt": "2026-12-16T08:00:00Z", "actor": { "login": "jonas" }, "requestedReviewer": { "__typename": "User", "login": "someone-else" } },
                { "createdAt": "2026-12-16T09:00:00Z", "actor": { "login": "jonas" }, "requestedReviewer": { "__typename": "Team", "name": "platform" } }
              ] },
              "latestReviews": { "nodes": [] }, "commits": { "nodes": [] } }
            """), "alex")!;

        Assert.True(info.RequestedDirectly);
        Assert.Equal(new DateTimeOffset(2026, 12, 15, 8, 0, 0, TimeSpan.Zero), info.RequestedAt);
        Assert.Equal("priya", info.RequestedBy);
    }

    [Fact]
    public void A_request_that_is_no_longer_pending_has_no_time()
    {
        // Asked in person once (the event is still in the timeline), but the pending request now is the team's.
        var info = ReviewInfoMapper.FromNode(Setup.Parse("""
            { "id": "P",
              "reviewRequests": { "nodes": [ { "requestedReviewer": { "__typename": "Team", "name": "platform" } } ] },
              "timelineItems": { "nodes": [
                { "createdAt": "2026-12-15T08:00:00Z", "actor": { "login": "priya" }, "requestedReviewer": { "__typename": "User", "login": "alex" } }
              ] },
              "latestReviews": { "nodes": [] }, "commits": { "nodes": [] } }
            """), "alex")!;

        Assert.True(info.RequestedDirectly);
        Assert.Null(info.RequestedAt);
        Assert.Null(info.RequestedBy);
    }

    [Fact]
    public void A_pending_request_without_an_event_has_no_time_either()
    {
        var info = ReviewInfoMapper.FromNode(Setup.Parse(Fixtures.ReviewInfoNode), "alex")!;
        Assert.True(info.RequestedDirectly);
        Assert.Null(info.RequestedAt);
        Assert.Equal(ReviewDecision.ChangesRequested, info.MyDecision);
    }
}
