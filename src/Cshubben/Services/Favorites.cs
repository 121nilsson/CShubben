using Cshubben.Core.Features.Settings;

namespace Cshubben.Services;

/// <summary>
/// The favourite people (see <see cref="FavoritePeople"/>) as the lists need them: a quick lookup for every avatar and row, and a way to
/// change the list from anywhere (an author in the inspector, the Settings page) through the shell's settings save. The shell refreshes both
/// on every render, so the lookup is always the saved list.
/// </summary>
static class Favorites
{
    private static HashSet<string> _set = new(StringComparer.OrdinalIgnoreCase);
    private static Action<IReadOnlyList<string>>? _save;
    private static IReadOnlyList<string> _list = Array.Empty<string>();

    /// <summary>Called by the shell after each settings change.</summary>
    public static void Update(IReadOnlyList<string> people, Action<IReadOnlyList<string>> save)
    {
        // The demo shows the feature without anyone having to set it up.
        _list = AppOptions.Demo && people.Count == 0 ? new[] { "jonas", "priya" } : people;
        _set = new HashSet<string>(_list, StringComparer.OrdinalIgnoreCase);
        _save = save;
    }

    public static bool IsFavorite(string? login) => !string.IsNullOrEmpty(login) && _set.Contains(login);

    public static IReadOnlyList<string> All => _list;

    /// <summary>Adds the person, or removes them when they are already a favourite.</summary>
    public static void Toggle(string? login) => _save?.Invoke(FavoritePeople.Toggle(_list, login));
}
