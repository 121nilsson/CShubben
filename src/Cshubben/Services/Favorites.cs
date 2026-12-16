using Cshubben.Core.Features.Settings;

namespace Cshubben.Services;

/// <summary>
/// The favourite people (see <see cref="FavoritePeople"/>) as the lists need them: a quick lookup for every avatar and row, and a way to
/// change the list from anywhere (an author in the inspector, the Settings page) through the shell's settings save. The shell refreshes both
/// on every render, so the lookup is always the saved list. Also who of them may ask for an automatic review (<see cref="AutoReviewSettings"/>).
/// </summary>
static class Favorites
{
    private static HashSet<string> _set = new(StringComparer.OrdinalIgnoreCase);
    private static Action<IReadOnlyList<string>>? _save;
    private static IReadOnlyList<string> _list = Array.Empty<string>();
    private static AutoReviewSettings _auto = new();
    private static Action<AutoReviewSettings>? _saveAuto;

    /// <summary>Called by the shell after each settings change.</summary>
    public static void Update(IReadOnlyList<string> people, Action<IReadOnlyList<string>> save)
    {
        // The demo shows the feature without anyone having to set it up.
        _list = AppOptions.Demo && people.Count == 0 ? new[] { "jonas", "priya" } : people;
        _set = new HashSet<string>(_list, StringComparer.OrdinalIgnoreCase);
        _save = save;
    }

    /// <summary>Called by the shell after each settings change, after <see cref="Update"/>.</summary>
    public static void UpdateAutoReview(AutoReviewSettings auto, Action<AutoReviewSettings> save)
    {
        // The demo shows it switched on for one of its two favourites.
        _auto = AppOptions.Demo && !auto.Enabled && auto.People.Count == 0
            ? new AutoReviewSettings { Enabled = true, Since = DateTimeOffset.UtcNow.AddDays(-3), People = new[] { new AutoReviewPerson("priya", DateTimeOffset.UtcNow.AddDays(-3)) } }
            : auto;
        _saveAuto = save;
    }

    public static bool IsFavorite(string? login) => !string.IsNullOrEmpty(login) && _set.Contains(login);

    public static IReadOnlyList<string> All => _list;

    /// <summary>Adds the person, or removes them when they are already a favourite.</summary>
    public static void Toggle(string? login) => _save?.Invoke(FavoritePeople.Toggle(_list, login));

    /// <summary>The automatic review settings as shown (the saved ones, except in the demo).</summary>
    public static AutoReviewSettings AutoReview => _auto;

    /// <summary>True when the person is a favourite who may ask for an automatic review.</summary>
    public static bool IsAutoReview(string? login) => IsFavorite(login) && _auto.Allows(login);

    /// <summary>Lets the favourite ask for automatic reviews, or takes that back. A new mark counts from now.</summary>
    public static void ToggleAutoReview(string? login) => _saveAuto?.Invoke(_auto.Toggle(login, DateTimeOffset.UtcNow));

    public static void SaveAutoReview(AutoReviewSettings next) => _saveAuto?.Invoke(next);
}
