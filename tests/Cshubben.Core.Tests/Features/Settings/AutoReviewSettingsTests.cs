using Cshubben.Core.Features.Settings;
using Xunit;

namespace Cshubben.Core.Tests.Features.Settings;

public class AutoReviewSettingsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void It_is_off_and_empty_by_default()
    {
        var settings = new AppSettings().Sanitized();
        Assert.False(settings.AutoReview.Enabled);
        Assert.Empty(settings.AutoReview.People);
        Assert.Null(settings.AutoReview.Since);
        Assert.Equal(AutoReviewSettings.DefaultMaxPerDay, settings.AutoReview.MaxPerDay);
    }

    [Fact]
    public void Only_favourites_can_be_marked_and_the_favourites_spelling_is_used()
    {
        var settings = new AppSettings
        {
            FavoritePeople = new[] { "Priya", "jonas" },
            AutoReview = new AutoReviewSettings
            {
                People = new[]
                {
                    new AutoReviewPerson("priya", Now), new AutoReviewPerson("PRIYA", Now.AddHours(-1)),
                    new AutoReviewPerson("stranger", Now), new AutoReviewPerson("not valid", Now), new AutoReviewPerson("", Now),
                },
                MaxPerDay = 0,
            },
        }.Sanitized();

        var person = Assert.Single(settings.AutoReview.People);
        Assert.Equal("Priya", person.Login);
        Assert.Equal(Now.AddHours(-1), person.Since);
        Assert.Equal(AutoReviewSettings.DefaultMaxPerDay, settings.AutoReview.MaxPerDay);
        Assert.True(settings.AutoReview.Allows("PRIYA"));
        Assert.False(settings.AutoReview.Allows("jonas"));
    }

    [Fact]
    public void Removing_a_favourite_removes_the_mark()
    {
        var settings = new AppSettings
        {
            FavoritePeople = new[] { "priya" },
            AutoReview = new AutoReviewSettings().Toggle("priya", Now),
        }.Sanitized();
        Assert.True(settings.AutoReview.Allows("priya"));

        var without = (settings with { FavoritePeople = FavoritePeople.Toggle(settings.FavoritePeople, "priya") }).Sanitized();
        Assert.Empty(without.AutoReview.People);
    }

    [Fact]
    public void A_mark_counts_from_when_it_was_made_and_can_be_taken_back()
    {
        var marked = new AutoReviewSettings().Toggle("@priya", Now);
        Assert.Equal(Now, marked.Find("Priya")!.Since);
        Assert.Empty(marked.Toggle("PRIYA", Now.AddHours(1)).People);
        Assert.Same(marked, marked.Toggle("not a login", Now));
    }

    [Fact]
    public void Switching_it_on_starts_a_new_since_and_switching_it_off_keeps_the_people()
    {
        var on = new AutoReviewSettings().Toggle("priya", Now.AddDays(-1)).WithEnabled(true, Now);
        Assert.True(on.Enabled);
        Assert.Equal(Now, on.Since);
        Assert.Same(on, on.WithEnabled(true, Now.AddHours(1)));

        var off = on.WithEnabled(false, Now.AddHours(2));
        Assert.False(off.Enabled);
        Assert.Single(off.People);
        Assert.Equal(Now.AddHours(3), off.WithEnabled(true, Now.AddHours(3)).Since);
    }

    [Fact]
    public void Settings_survive_a_save_and_load()
    {
        var settings = new AppSettings
        {
            FavoritePeople = new[] { "priya" },
            AutoReview = new AutoReviewSettings { MaxPerDay = 4 }.Toggle("priya", Now).WithEnabled(true, Now),
        }.Sanitized();

        var json = System.Text.Json.JsonSerializer.Serialize(settings);
        var back = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(json)!.Sanitized();
        Assert.True(back.AutoReview.Enabled);
        Assert.Equal(Now, back.AutoReview.Since);
        Assert.Equal(4, back.AutoReview.MaxPerDay);
        Assert.Equal("priya", Assert.Single(back.AutoReview.People).Login);
    }

    [Fact]
    public void Setting_a_mark_twice_does_not_undo_it()
    {
        // A check box that reports one click twice must not flip the mark back.
        var once = new AutoReviewSettings().WithPerson("OlleIBinder", true, Now);
        var twice = once.WithPerson("olleibinder", true, Now.AddMinutes(1));
        Assert.Same(once, twice);
        Assert.Equal(Now, Assert.Single(twice.People).Since);

        var off = twice.WithPerson("OlleIBinder", false, Now);
        Assert.Empty(off.People);
        Assert.Same(off, off.WithPerson("OlleIBinder", false, Now));
        Assert.Same(off, off.WithPerson("not valid", true, Now));
    }
}
