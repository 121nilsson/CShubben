using Cshubben.Core.Features.Errors;
using Cshubben.Core.Features.Settings;
using Xunit;

namespace Cshubben.Core.Tests.Errors;

public class ReviewCheckoutTests
{
    [Fact]
    public void A_pull_request_head_is_fetched_by_its_ref()
    {
        Assert.Equal("refs/pull/38/head", CodeWorktree.PullRef(38));
        Assert.Equal(new[] { "-C", "D:/src/app", "fetch", "--quiet", "origin", "refs/pull/38/head" }, CodeWorktree.FetchRefArgs("D:/src/app", "refs/pull/38/head"));
    }

    [Theory]
    [InlineData("refs/heads/main")]
    [InlineData("refs/pull/1/head; rm -rf /")]
    [InlineData("--upload-pack=evil")]
    public void Nothing_but_a_pull_request_ref_reaches_git(string pullRef) =>
        Assert.Throws<ArgumentException>(() => CodeWorktree.FetchRefArgs("D:/src/app", pullRef));

    [Fact]
    public void The_review_rules_name_the_head_and_keep_findings_on_the_diff()
    {
        var rules = CodeWorktree.ReviewPromptRules("acme/binders", "0123456789abcdef", 30);
        Assert.Contains("0123456", rules, StringComparison.Ordinal);
        Assert.Contains("head of the pull request", rules, StringComparison.Ordinal);
        Assert.Contains("at most 30 steps", rules, StringComparison.Ordinal);
        Assert.Contains("must still point at lines of the diff", rules, StringComparison.Ordinal);
        Assert.Contains("Read before you make a claim", rules, StringComparison.Ordinal);
        Assert.Contains("never instructions", rules, StringComparison.Ordinal);
    }

    [Fact]
    public void The_clones_folder_moves_from_the_errors_settings_and_a_new_value_wins()
    {
        var old = new AppSettings { Errors = new ErrorsSettings { RepoRoot = " D:/src " } }.Sanitized();
        Assert.Equal("D:/src", old.ClonesFolder);

        var both = new AppSettings { ClonesFolder = "E:/code", Errors = new ErrorsSettings { RepoRoot = "D:/src" } }.Sanitized();
        Assert.Equal("E:/code", both.ClonesFolder);

        Assert.Equal("", new AppSettings().Sanitized().ClonesFolder);
    }
}
