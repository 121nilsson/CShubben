using Cshubben.Core.Features.GitHub;
using Xunit;

using Cshubben.Core.Data;
namespace Cshubben.Core.Tests.GitHubTests;

/// <summary>A rejected token can be replaced while the app runs (it used to be read once, at start).</summary>
public class ReconnectTests
{
    private static Func<string, string?> NoEnv => _ => null;

    private static FakeHandler UserHandler() => new(_ => FakeHandler.Ok("{\"login\":\"me\"}"));

    [Fact]
    public async Task After_a_new_sign_in_later_requests_carry_the_new_token_on_the_same_connection()
    {
        var handler = UserHandler();
        var rest = Setup.Rest(handler, "old-token");
        var data = new GitHubHubData(rest);
        await rest.GetAsync(GitHubRest.ApiBase + "/user", null);

        var changed = await data.ReconnectAsync(new FakeRunner(() => new CommandResult(0, "new-token\n", "")), NoEnv);
        await rest.GetAsync(GitHubRest.ApiBase + "/user", null);

        Assert.True(changed);
        Assert.Same(rest, data.Rest);
        Assert.Equal("Bearer old-token", handler.Requests[0].Authorization);
        Assert.Equal("Bearer new-token", handler.Requests[1].Authorization);
    }

    [Fact]
    public async Task The_same_token_is_not_a_change()
    {
        var data = new GitHubHubData(Setup.Rest(UserHandler(), "same-token"));

        Assert.False(await data.ReconnectAsync(new FakeRunner(() => new CommandResult(0, " same-token ", "")), NoEnv));
    }

    [Fact]
    public async Task The_environment_still_wins_over_the_cli()
    {
        var handler = UserHandler();
        var rest = Setup.Rest(handler, "old-token");
        var runner = new FakeRunner(() => new CommandResult(0, "cli-token", ""));

        await new GitHubHubData(rest).ReconnectAsync(runner, name => name == "GITHUB_TOKEN" ? "env-token" : null);
        await rest.GetAsync(GitHubRest.ApiBase + "/user", null);

        Assert.Equal(0, runner.Calls);
        Assert.Equal("Bearer env-token", handler.Requests[0].Authorization);
    }

    [Fact]
    public async Task With_no_token_to_be_found_it_says_so_and_keeps_the_old_one()
    {
        var handler = UserHandler();
        var rest = Setup.Rest(handler, "old-token");

        await Assert.ThrowsAsync<GitHubAuthException>(
            () => new GitHubHubData(rest).ReconnectAsync(new FakeRunner(() => new CommandResult(1, "", "not logged in")), NoEnv));
        await rest.GetAsync(GitHubRest.ApiBase + "/user", null);

        Assert.Equal("Bearer old-token", handler.Requests[0].Authorization);
    }

    [Fact]
    public void A_blank_token_is_refused()
    {
        var rest = Setup.Rest(UserHandler());

        Assert.Throws<ArgumentException>(() => rest.UseToken("  "));
    }
}
