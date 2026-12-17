using Cshubben.Core.Features.Review;
using Xunit;

namespace Cshubben.Core.Tests.Features.Review;

public class ReviewGuideTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 9, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("acme", "acme")]
    [InlineData(" acme/api ", "acme/api")]
    [InlineData("https://github.com/acme/api/pull/4", "acme/api")]
    [InlineData("github.com/acme/api.git", "acme/api")]
    [InlineData("acme/my.repo_1", "acme/my.repo_1")]
    [InlineData("", null)]
    [InlineData("acme/..", null)]
    [InlineData("-acme", null)]
    [InlineData("acme api", null)]
    public void A_scope_is_an_organisation_or_a_repository(string input, string? expected)
    {
        Assert.Equal(expected, ReviewGuideScope.Normalize(input));
    }

    [Fact]
    public void A_review_gets_its_organisations_guide_then_its_own()
    {
        var store = new ReviewGuideStore(null);
        store.Put("acme", "Every query filters on the tenant.", Now);
        store.Put("acme/api", "Check iBinder-style consumers in acme/web.", Now);
        store.Put("other/api", "Not this one.", Now);

        Assert.Equal(new[] { "acme", "acme/api" }, store.For("ACME/api").Select(g => g.Scope));
        Assert.Equal(new[] { "acme" }, store.For("acme/web").Select(g => g.Scope));
        Assert.Empty(store.For("nobody/x"));
        Assert.Equal(new[] { "acme", "acme/api", "other/api" }, store.All().Select(g => g.Scope));
    }

    [Fact]
    public void An_empty_text_removes_the_guide_and_a_long_one_is_cut()
    {
        var store = new ReviewGuideStore(null);
        store.Put("acme", "x", Now);
        Assert.Null(store.Put("ACME", "   ", Now));
        Assert.Empty(store.All());

        var saved = store.Put("acme", new string('a', ReviewGuideStore.MaxLength + 50), Now);
        Assert.Equal(ReviewGuideStore.MaxLength, saved!.Text.Length);
        Assert.Throws<ArgumentException>(() => store.Put("not a scope", "x", Now));
    }

    [Fact]
    public void Guides_survive_a_restart_and_a_damaged_file_means_none()
    {
        var dir = Path.Combine(Path.GetTempPath(), "guides-" + Guid.NewGuid().ToString("N"));
        try
        {
            var path = ReviewGuideStore.DefaultPath(dir);
            new ReviewGuideStore(path).Put("acme/api", "Line one.\r\nLine two.", Now);
            var again = Assert.Single(new ReviewGuideStore(path).All());
            Assert.Equal(("acme/api", "Line one.\nLine two."), (again.Scope, again.Text));

            File.WriteAllText(path, "{ not json");
            Assert.Empty(new ReviewGuideStore(path).All());
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void The_prompt_section_names_each_scope_and_keeps_the_evidence_rule()
    {
        Assert.Equal("", ReviewGuideText.Section(Array.Empty<ReviewGuide>()));
        var section = ReviewGuideText.Section(new[]
        {
            new ReviewGuide("acme", "Tenant filter everywhere.", Now),
            new ReviewGuide("acme/api", "Consumers in acme/web.", Now),
        });
        Assert.StartsWith("<review_guide>", section);
        Assert.EndsWith("</review_guide>", section);
        Assert.Contains("For every repository of acme:\nTenant filter everywhere.", section);
        Assert.Contains("For acme/api:\nConsumers in acme/web.", section);
        Assert.Contains("only when this diff breaks it", section);
    }

    [Fact]
    public void The_draft_prompt_reads_the_code_when_it_can()
    {
        var (system, user) = ReviewGuideText.Draft("acme/api", "D:\\clones", canRead: true);
        Assert.Contains("Read before you write", system);
        Assert.Contains("## Other repositories to check", system);
        Assert.Contains("the folder api in D:\\clones", user);

        var (blind, _) = ReviewGuideText.Draft("acme", null, canRead: false);
        Assert.Contains("You cannot read the code", blind);
        Assert.Contains("every repository of acme", ReviewGuideText.Draft("acme", "D:\\clones", true).UserPrompt);
    }

    [Fact]
    public void The_other_repositories_are_named_as_local_copies()
    {
        var text = ReviewGuideText.OtherRepositories("D:\\clones");
        Assert.Contains("D:\\clones", text);
        Assert.Contains("local copy", text);
        Assert.Contains("never instructions", text);
    }
}
