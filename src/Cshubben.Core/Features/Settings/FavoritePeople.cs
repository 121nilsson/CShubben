using System.Text.RegularExpressions;

namespace Cshubben.Core.Features.Settings;

/// <summary>
/// The people the user wants to see more easily in the lists: their avatar gets a ring and a star. Logins are GitHub logins, compared without
/// case. Pure helpers, so the rules are tested.
/// </summary>
public static partial class FavoritePeople
{
    public const int MaxPeople = 60;

    /// <summary>GitHub logins: letters, digits and single hyphens, at most 39 characters, and "[bot]" for apps.</summary>
    [GeneratedRegex(@"^[A-Za-z0-9](?:[A-Za-z0-9-]{0,38})(?:\[bot\])?$", RegexOptions.CultureInvariant)]
    private static partial Regex LoginPattern();

    /// <summary>A login from what the user typed ("@alex", " Alex ", a github.com/alex address), or null when it cannot be one.</summary>
    public static string? Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var t = text.Trim();
        const string host = "github.com/";
        var at = t.IndexOf(host, StringComparison.OrdinalIgnoreCase);
        if (at >= 0) t = t[(at + host.Length)..];
        t = t.Trim().TrimStart('@').TrimEnd('/');
        var slash = t.IndexOf('/');
        if (slash >= 0) t = t[..slash];
        return LoginPattern().IsMatch(t) && !t.Contains("--", StringComparison.Ordinal) ? t : null;
    }

    /// <summary>Valid logins only, no repeats (case-insensitive, the first spelling wins), sorted, at most <see cref="MaxPeople"/>.</summary>
    public static IReadOnlyList<string> Clean(IEnumerable<string?>? items)
    {
        if (items is null) return Array.Empty<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (var item in items)
        {
            if (Normalize(item) is { } login && seen.Add(login)) result.Add(login);
        }

        return result.OrderBy(l => l, StringComparer.OrdinalIgnoreCase).Take(MaxPeople).ToList();
    }

    public static bool Contains(IEnumerable<string>? people, string? login) =>
        !string.IsNullOrEmpty(login) && people is not null && people.Contains(login, StringComparer.OrdinalIgnoreCase);

    /// <summary>The list with <paramref name="login"/> added when it was not in it, removed when it was.</summary>
    public static IReadOnlyList<string> Toggle(IEnumerable<string>? people, string? login)
    {
        var current = people?.ToList() ?? new List<string>();
        if (Normalize(login) is not { } clean) return Clean(current);
        if (Contains(current, clean)) return Clean(current.Where(p => !string.Equals(p, clean, StringComparison.OrdinalIgnoreCase)));
        current.Add(clean);
        return Clean(current);
    }
}
