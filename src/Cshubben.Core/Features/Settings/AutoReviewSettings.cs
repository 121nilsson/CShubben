namespace Cshubben.Core.Features.Settings;

/// <summary>A favourite person who may ask for an automatic review, and since when. What they asked for before that is left alone.</summary>
public sealed record AutoReviewPerson(string Login = "", DateTimeOffset Since = default);

/// <summary>
/// Automatic reviews: when a marked favourite asks for the user's review (a review request, or a comment that mentions the user
/// and asks for one), Claude reviews the pull request and the app posts the result as a comment review. Off by default: this is
/// the one place where the app posts without a button press, so it has to be switched on, and writes to GitHub must be allowed.
/// </summary>
public sealed record AutoReviewSettings
{
    public const int DefaultMaxPerDay = 10;
    public const int MaxMaxPerDay = 50;

    public bool Enabled { get; init; }

    /// <summary>Favourites who may ask. Only people in <see cref="AppSettings.FavoritePeople"/> are kept.</summary>
    public IReadOnlyList<AutoReviewPerson> People { get; init; } = Array.Empty<AutoReviewPerson>();

    /// <summary>When the feature was last switched on. Nothing asked before this is reviewed.</summary>
    public DateTimeOffset? Since { get; init; }

    /// <summary>The most reviews started in any 24 hours.</summary>
    public int MaxPerDay { get; init; } = DefaultMaxPerDay;

    /// <summary>Valid logins that are favourites, once each (the earliest mark wins), sorted; the limit back in range.</summary>
    public AutoReviewSettings Sanitized(IReadOnlyList<string> favorites)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var people = new List<AutoReviewPerson>();
        foreach (var person in (People ?? Array.Empty<AutoReviewPerson>()).Where(p => p is not null).OrderBy(p => p.Since))
        {
            var login = FavoritePeople.Normalize(person.Login);
            if (login is null || !FavoritePeople.Contains(favorites, login) || !seen.Add(login)) continue;
            // The favourites list holds the spelling the user sees.
            var spelled = favorites.First(f => string.Equals(f, login, StringComparison.OrdinalIgnoreCase));
            people.Add(new AutoReviewPerson(spelled, person.Since));
        }

        return this with
        {
            People = people.OrderBy(p => p.Login, StringComparer.OrdinalIgnoreCase).ToList(),
            MaxPerDay = MaxPerDay < 1 || MaxPerDay > MaxMaxPerDay ? DefaultMaxPerDay : MaxPerDay,
        };
    }

    public AutoReviewPerson? Find(string? login) =>
        string.IsNullOrEmpty(login) ? null : People.FirstOrDefault(p => string.Equals(p.Login, login, StringComparison.OrdinalIgnoreCase));

    public bool Allows(string? login) => Find(login) is not null;

    /// <summary>Switching it on starts a new "since": what was asked while it was off stays unanswered.</summary>
    public AutoReviewSettings WithEnabled(bool enabled, DateTimeOffset now) =>
        enabled == Enabled ? this : this with { Enabled = enabled, Since = enabled ? now : Since };

    /// <summary>
    /// Marks the person or removes the mark, as <paramref name="allowed"/> says; nothing changes when it already is so. Unlike
    /// <see cref="Toggle"/> this cannot undo itself when a check box reports the same click twice. A new mark counts from <paramref name="now"/>.
    /// </summary>
    public AutoReviewSettings WithPerson(string? login, bool allowed, DateTimeOffset now)
    {
        if (FavoritePeople.Normalize(login) is not { } clean || Allows(clean) == allowed) return this;
        return Toggle(clean, now);
    }

    /// <summary>Marks the person, or removes the mark when they have it. A new mark counts from <paramref name="now"/>.</summary>
    public AutoReviewSettings Toggle(string? login, DateTimeOffset now)
    {
        if (FavoritePeople.Normalize(login) is not { } clean) return this;
        return Allows(clean)
            ? this with { People = People.Where(p => !string.Equals(p.Login, clean, StringComparison.OrdinalIgnoreCase)).ToList() }
            : this with { People = People.Append(new AutoReviewPerson(clean, now)).ToList() };
    }
}
