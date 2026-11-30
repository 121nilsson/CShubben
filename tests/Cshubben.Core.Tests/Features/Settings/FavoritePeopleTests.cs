using Cshubben.Core.Features.Settings;
using Xunit;

namespace Cshubben.Core.Tests.Features.Settings;

public class FavoritePeopleTests
{
    [Theory]
    [InlineData("alex", "alex")]
    [InlineData("  Alex  ", "Alex")]
    [InlineData("@maja-lind", "maja-lind")]
    [InlineData("https://github.com/121nilsson", "121nilsson")]
    [InlineData("github.com/121nilsson/", "121nilsson")]
    [InlineData("https://github.com/acme/api/pull/3", "acme")]
    [InlineData("dependabot[bot]", "dependabot[bot]")]
    public void A_login_is_read_from_what_the_user_typed(string input, string expected) => Assert.Equal(expected, FavoritePeople.Normalize(input));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("two words")]
    [InlineData("-leading")]
    [InlineData("double--hyphen")]
    [InlineData("under_score")]
    [InlineData("<script>")]
    public void Something_that_cannot_be_a_github_login_is_refused(string? input) => Assert.Null(FavoritePeople.Normalize(input));

    [Fact]
    public void A_login_longer_than_github_allows_is_refused()
    {
        Assert.NotNull(FavoritePeople.Normalize(new string('a', 39)));
        Assert.Null(FavoritePeople.Normalize(new string('a', 40)));
    }

    [Fact]
    public void Clean_keeps_valid_logins_once_without_case_sorted_and_at_most_sixty()
    {
        var cleaned = FavoritePeople.Clean(new[] { "zed", "Alex", "alex", "@bo", "not valid", null, "", "ALEX" });

        Assert.Equal(new[] { "Alex", "bo", "zed" }, cleaned);

        var many = Enumerable.Range(0, 100).Select(i => "user" + i.ToString("000"));
        Assert.Equal(FavoritePeople.MaxPeople, FavoritePeople.Clean(many).Count);
        Assert.Empty(FavoritePeople.Clean(null));
    }

    [Fact]
    public void Toggle_adds_a_person_who_is_not_in_the_list_and_removes_one_who_is_whatever_the_case()
    {
        var added = FavoritePeople.Toggle(new[] { "alex" }, "Maja");
        Assert.Equal(new[] { "alex", "Maja" }, added);

        var removed = FavoritePeople.Toggle(added, "ALEX");
        Assert.Equal(new[] { "Maja" }, removed);

        Assert.Equal(new[] { "alex" }, FavoritePeople.Toggle(new[] { "alex" }, "not valid"));
        Assert.Equal(new[] { "x" }, FavoritePeople.Toggle(null, "x"));
    }

    [Fact]
    public void Contains_compares_without_case_and_handles_nothing()
    {
        Assert.True(FavoritePeople.Contains(new[] { "Alex" }, "alex"));
        Assert.False(FavoritePeople.Contains(new[] { "Alex" }, "bo"));
        Assert.False(FavoritePeople.Contains(null, "alex"));
        Assert.False(FavoritePeople.Contains(new[] { "Alex" }, null));
    }

    [Fact]
    public void The_settings_clean_up_the_list_after_loading_and_default_to_nobody()
    {
        Assert.Empty(new AppSettings().FavoritePeople);

        var sanitized = new AppSettings { FavoritePeople = new[] { "bo", "Bo", "bad name", "alex" } }.Sanitized();

        Assert.Equal(new[] { "alex", "bo" }, sanitized.FavoritePeople);
    }
}
