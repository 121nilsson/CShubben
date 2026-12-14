using System.Net;
using System.Text;
using Cshubben.Core.Features.GitHub;
using Xunit;

namespace Cshubben.Core.Tests.GitHubTests;

public class RateLimitGateTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

    private static RateLimitInfo Used(DateTimeOffset reset) => new(5000, 0, reset, null);

    [Theory]
    [InlineData("https://api.github.com/repos/acme/api/actions/runs?per_page=30", "core")]
    [InlineData("https://api.github.com/graphql", "graphql")]
    [InlineData("https://api.github.com/search/issues?q=x", "search")]
    [InlineData("https://api.github.com/user", "core")]
    public void Each_url_counts_against_its_own_budget(string url, string resource)
    {
        Assert.Equal(resource, RateLimitGate.ResourceOf(url));
    }

    [Fact]
    public void Nothing_is_blocked_until_github_says_stop()
    {
        Assert.Null(new RateLimitGate().BlockedUntil(RateLimitGate.Core, Now));
    }

    [Fact]
    public void A_used_up_budget_pauses_its_own_kind_until_the_reset()
    {
        var gate = new RateLimitGate();
        var reset = Now + TimeSpan.FromMinutes(20);

        var until = gate.Limited(RateLimitGate.Core, Now, Used(reset), null);

        Assert.Equal(reset + TimeSpan.FromSeconds(1), until);
        Assert.Equal(until, gate.BlockedUntil(RateLimitGate.Core, Now + TimeSpan.FromMinutes(19)));
        Assert.Null(gate.BlockedUntil(RateLimitGate.GraphQl, Now));
        Assert.Null(gate.BlockedUntil(RateLimitGate.Core, until));
    }

    [Fact]
    public void A_retry_after_is_a_secondary_limit_and_pauses_everything()
    {
        var gate = new RateLimitGate();

        var until = gate.Limited(RateLimitGate.Core, Now, new RateLimitInfo(5000, 4000, Now + TimeSpan.FromMinutes(30), null), TimeSpan.FromSeconds(90));

        Assert.Equal(Now + TimeSpan.FromSeconds(90), until);
        Assert.Equal(until, gate.BlockedUntil(RateLimitGate.GraphQl, Now));
        Assert.Equal(until, gate.BlockedUntil(RateLimitGate.Search, Now));
    }

    [Fact]
    public void A_limit_without_any_time_pauses_everything_for_a_minute()
    {
        var gate = new RateLimitGate();

        Assert.Equal(Now + RateLimitGate.DefaultPause, gate.Limited(RateLimitGate.Search, Now, null, null));
        Assert.Equal(Now + RateLimitGate.DefaultPause, gate.Limited(RateLimitGate.Core, Now, Used(Now - TimeSpan.FromMinutes(1)), null));
        Assert.NotNull(gate.BlockedUntil(RateLimitGate.GraphQl, Now));
    }

    [Fact]
    public void A_pause_never_lasts_longer_than_a_budget_can()
    {
        var gate = new RateLimitGate();

        Assert.Equal(Now + RateLimitGate.LongestPause, gate.Limited(RateLimitGate.Core, Now, Used(Now + TimeSpan.FromDays(3)), null));
        Assert.Equal(Now + RateLimitGate.LongestPause, new RateLimitGate().Limited(RateLimitGate.Core, Now, null, TimeSpan.FromDays(1)));
    }

    [Fact]
    public void A_later_shorter_pause_does_not_cut_a_longer_one_short()
    {
        var gate = new RateLimitGate();
        var reset = Now + TimeSpan.FromMinutes(40);
        gate.Limited(RateLimitGate.Core, Now, Used(reset), null);

        var until = gate.Limited(RateLimitGate.Core, Now, null, TimeSpan.FromSeconds(30));

        Assert.Equal(reset + TimeSpan.FromSeconds(1), until);
    }

    // ---- budget for work nobody waits for

    [Theory]
    [InlineData(5000, 4000, false)]
    [InlineData(5000, 500, false)]
    [InlineData(5000, 499, true)]
    [InlineData(5000, 0, true)]
    [InlineData(60, 49, true)]
    [InlineData(60, 50, false)]
    public void Background_work_stops_when_a_tenth_or_fifty_requests_are_left(int limit, int remaining, bool low)
    {
        Assert.Equal(low, ApiBudget.Low(new RateLimitInfo(limit, remaining, Now + TimeSpan.FromMinutes(10), null), Now));
    }

    [Fact]
    public void Unknown_or_stale_numbers_do_not_stop_anything()
    {
        Assert.False(ApiBudget.Low(null, Now));
        Assert.False(ApiBudget.Low(new RateLimitInfo(5000, null, null, null), Now));
        Assert.False(ApiBudget.Low(new RateLimitInfo(5000, 3, Now - TimeSpan.FromSeconds(1), null), Now));
    }
}

public class ConditionalCacheTests
{
    private static System.Text.Json.JsonElement Json(string text) => Setup.Parse(text);

    [Fact]
    public void An_answer_is_remembered_with_its_etag()
    {
        var cache = new ConditionalCache();
        Assert.False(cache.TryGet("u", out _, out _));

        cache.Put("u", "\"a\"", Json("{\"n\":1}"), 7);

        Assert.True(cache.TryGet("u", out var etag, out var json));
        Assert.Equal("\"a\"", etag);
        Assert.Equal(1, json!.Value.GetProperty("n").GetInt32());
    }

    [Fact]
    public void An_answer_without_an_etag_cannot_be_asked_about_again_and_is_not_kept()
    {
        var cache = new ConditionalCache();

        cache.Put("u", " ", Json("{}"), 2);

        Assert.Equal(0, cache.Count);
    }

    [Fact]
    public void The_least_recently_used_answer_goes_first_when_there_are_too_many()
    {
        var cache = new ConditionalCache(maxEntries: 2);
        cache.Put("a", "1", null, 1);
        cache.Put("b", "2", null, 1);
        Assert.True(cache.TryGet("a", out _, out _)); // a is now the fresher one

        cache.Put("c", "3", null, 1);

        Assert.True(cache.TryGet("a", out _, out _));
        Assert.False(cache.TryGet("b", out _, out _));
        Assert.True(cache.TryGet("c", out _, out _));
    }

    [Fact]
    public void Size_is_bounded_too_and_an_answer_larger_than_the_bound_is_not_kept()
    {
        var cache = new ConditionalCache(maxEntries: 10, maxSize: 100);
        cache.Put("a", "1", null, 60);
        cache.Put("b", "2", null, 60);
        Assert.False(cache.TryGet("a", out _, out _));
        Assert.True(cache.TryGet("b", out _, out _));

        cache.Put("b", "3", null, 500);
        Assert.Equal(0, cache.Count);

        cache.Put("c", "4", null, 90);
        cache.Put("c", "5", null, 90);
        Assert.Equal(1, cache.Count);
        cache.Clear();
        Assert.Equal(0, cache.Count);
    }
}

/// <summary>The HTTP client asks "changed since?" for polled data and stops asking when GitHub says stop.</summary>
public class RestBudgetTests
{
    private const string Url = GitHubRest.ApiBase + "/repos/acme/api/deployments?per_page=40";
    private DateTimeOffset _now = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

    private GitHubRest Rest(FakeHandler handler) =>
        new(new HttpClient(handler), "test-token", (_, _) => Task.CompletedTask, () => _now);

    private static HttpResponseMessage Limited(HttpStatusCode status, int remaining, DateTimeOffset reset, string resource, int? retryAfter = null)
    {
        var response = new HttpResponseMessage(status)
        {
            Content = new StringContent("{\"message\":\"API rate limit exceeded\"}", Encoding.UTF8, "application/json"),
        };
        response.Headers.TryAddWithoutValidation("x-ratelimit-limit", "5000");
        response.Headers.TryAddWithoutValidation("x-ratelimit-remaining", remaining.ToString(System.Globalization.CultureInfo.InvariantCulture));
        response.Headers.TryAddWithoutValidation("x-ratelimit-reset", reset.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture));
        response.Headers.TryAddWithoutValidation("x-ratelimit-resource", resource);
        if (retryAfter is { } seconds) response.Headers.TryAddWithoutValidation("Retry-After", seconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return response;
    }

    [Fact]
    public async Task The_second_read_asks_changed_since_and_an_unchanged_answer_comes_from_memory()
    {
        var handler = new FakeHandler(r => r.IfNoneMatch is null
            ? FakeHandler.Ok("[{\"id\":1}]", "\"v1\"")
            : new HttpResponseMessage(HttpStatusCode.NotModified));
        var rest = Rest(handler);

        var first = await rest.GetCachedAsync(Url);
        var second = await rest.GetCachedAsync(Url);

        Assert.Null(handler.Requests[0].IfNoneMatch);
        Assert.Equal("\"v1\"", handler.Requests[1].IfNoneMatch);
        Assert.Equal(200, first.Status);
        Assert.True(second.NotModified);
        Assert.Equal(1, second.Json!.Value[0].GetProperty("id").GetInt32());
    }

    [Fact]
    public async Task A_changed_answer_replaces_the_remembered_one()
    {
        var version = 1;
        var handler = new FakeHandler(r => r.IfNoneMatch == "\"v" + version + "\""
            ? new HttpResponseMessage(HttpStatusCode.NotModified)
            : FakeHandler.Ok("{\"v\":" + version + "}", "\"v" + version + "\""));
        var rest = Rest(handler);
        await rest.GetCachedAsync(Url);

        version = 2;
        var changed = await rest.GetCachedAsync(Url);
        var again = await rest.GetCachedAsync(Url);

        Assert.Equal(2, changed.Json!.Value.GetProperty("v").GetInt32());
        Assert.True(again.NotModified);
        Assert.Equal(2, again.Json!.Value.GetProperty("v").GetInt32());
        Assert.Equal("\"v2\"", handler.Requests[2].IfNoneMatch);
    }

    [Fact]
    public async Task Another_token_does_not_get_what_the_first_one_saw()
    {
        var handler = new FakeHandler(_ => FakeHandler.Ok("{}", "\"v1\""));
        var rest = Rest(handler);
        await rest.GetCachedAsync(Url);

        rest.UseToken("other-token");
        await rest.GetCachedAsync(Url);

        Assert.Null(handler.Requests[1].IfNoneMatch);
    }

    [Fact]
    public async Task After_the_budget_is_used_up_nothing_more_is_sent_until_the_reset()
    {
        var reset = _now + TimeSpan.FromMinutes(25);
        var limited = true;
        var handler = new FakeHandler(_ => limited ? Limited(HttpStatusCode.Forbidden, 0, reset, "core") : FakeHandler.Ok("{}"));
        var rest = Rest(handler);

        var refused = await Assert.ThrowsAsync<GitHubApiException>(() => rest.GetAsync(Url));
        Assert.True(refused.IsRateLimited);
        Assert.Equal(reset + TimeSpan.FromSeconds(1), refused.RetryAt);
        Assert.Equal(refused.RetryAt, rest.PausedUntil());
        Assert.False(rest.BackgroundAllowed());

        _now += TimeSpan.FromMinutes(10);
        var held = await Assert.ThrowsAsync<GitHubApiException>(() => rest.GetCachedAsync(Url));
        Assert.True(held.IsRateLimited);
        Assert.Equal(refused.RetryAt, held.RetryAt);
        await Assert.ThrowsAsync<GitHubApiException>(() => rest.SendAsync(HttpMethod.Post, GitHubRest.ApiBase + "/repos/acme/api/issues", "{}", false));
        Assert.Single(handler.Requests);

        // GraphQL has its own budget and is still asked.
        limited = false;
        await rest.SendAsync(HttpMethod.Post, GitHubRest.ApiBase + "/graphql", "{}", true);
        Assert.Equal(2, handler.Requests.Count);

        _now = reset + TimeSpan.FromSeconds(2);
        await rest.GetAsync(Url);
        Assert.Equal(3, handler.Requests.Count);
        Assert.Null(rest.PausedUntil());
    }

    [Fact]
    public async Task A_secondary_limit_holds_every_kind_of_request_for_as_long_as_github_asked()
    {
        var handler = new FakeHandler(_ => Limited(HttpStatusCode.TooManyRequests, 4200, _now + TimeSpan.FromMinutes(30), "core", retryAfter: 45));
        var rest = Rest(handler);

        var refused = await Assert.ThrowsAsync<GitHubApiException>(() => rest.GetAsync(Url));

        Assert.Equal(_now + TimeSpan.FromSeconds(45), refused.RetryAt);
        Assert.Equal(refused.RetryAt, rest.PausedUntil(RateLimitGate.GraphQl));
        await Assert.ThrowsAsync<GitHubApiException>(() => rest.SendAsync(HttpMethod.Post, GitHubRest.ApiBase + "/graphql", "{}", true));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task An_ordinary_error_pauses_nothing()
    {
        var handler = new FakeHandler(_ => FakeHandler.Status(HttpStatusCode.NotFound));
        var rest = Rest(handler);

        var ex = await Assert.ThrowsAsync<GitHubApiException>(() => rest.GetAsync(Url));
        await Assert.ThrowsAsync<GitHubApiException>(() => rest.GetAsync(Url));

        Assert.False(ex.IsRateLimited);
        Assert.Null(ex.RetryAt);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task A_graphql_refusal_inside_a_200_pauses_graphql_and_says_until_when()
    {
        var reset = _now + TimeSpan.FromMinutes(12);
        var handler = new FakeHandler(_ =>
        {
            var response = Limited(HttpStatusCode.OK, 0, reset, "graphql");
            response.Content = new StringContent("{\"errors\":[{\"type\":\"RATE_LIMITED\",\"message\":\"API rate limit exceeded\"}]}", Encoding.UTF8, "application/json");
            return response;
        });
        var rest = Rest(handler);
        var graphQl = new GitHubGraphQl(rest);

        var refused = await Assert.ThrowsAsync<GitHubGraphQlException>(() => graphQl.QueryAsync("query { viewer { login } }"));

        Assert.True(refused.IsRateLimited);
        Assert.Equal(reset + TimeSpan.FromSeconds(1), refused.RetryAt);
        Assert.Equal(refused.RetryAt, GitHubFailureFacts.From(refused)!.ResetAt);
        await Assert.ThrowsAsync<GitHubApiException>(() => graphQl.QueryAsync("query { viewer { login } }"));
        Assert.Single(handler.Requests);
        Assert.Null(rest.PausedUntil(RateLimitGate.Core));
    }

    [Fact]
    public async Task Background_work_stands_back_when_little_is_left_of_the_hour()
    {
        var remaining = 4000;
        var handler = new FakeHandler(_ =>
        {
            var response = Limited(HttpStatusCode.OK, remaining, _now + TimeSpan.FromMinutes(30), "core");
            response.Content = new StringContent("{}", Encoding.UTF8, "application/json");
            return response;
        });
        var rest = Rest(handler);
        Assert.True(rest.BackgroundAllowed());

        await rest.GetAsync(Url);
        Assert.True(rest.BackgroundAllowed());

        remaining = 120;
        await rest.GetAsync(Url);
        Assert.False(rest.BackgroundAllowed());
        Assert.True(rest.BackgroundAllowed(RateLimitGate.GraphQl));
        Assert.Null(rest.PausedUntil());

        _now += TimeSpan.FromMinutes(31);
        Assert.True(rest.BackgroundAllowed());
    }
}
