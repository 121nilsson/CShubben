using System.Text.RegularExpressions;
using Cshubben.Core.Shared;

namespace Cshubben.Core.Features.Errors;

/// <summary>An issue in the tracker that was made for an error group (found through its <see cref="ErrorIssueMarker"/>).</summary>
/// <param name="Identifier">For example "API-231".</param>
/// <param name="State">The workflow state as the tracker names it ("In Progress").</param>
/// <param name="Done">Completed or canceled.</param>
/// <param name="Description">The issue text, where the marker is.</param>
public sealed record KnownIssue(string Identifier, string Title, string State, bool Done, string Url, string Description, DateTimeOffset UpdatedAt);

/// <summary>
/// The line an issue made from an error group carries, so the Errors page can find that issue again: "Error fingerprint:
/// `cshubben-error-1a2b3c4d5e6f`". The marker is a hash of the application and the group key, so it holds no log text.
/// </summary>
public static class ErrorIssueMarker
{
    public const string Prefix = "cshubben-error-";

    /// <summary>The most markers looked up at once (one query to the tracker).</summary>
    public const int MaxLookup = 50;

    private static readonly Regex Pattern = new(Prefix + "[0-9a-f]{12}", RegexOptions.CultureInvariant);

    public static string For(string app, string groupKey) =>
        Prefix + StableKey.Hash(app.Trim().ToLowerInvariant() + "|" + groupKey)[..12];

    /// <summary>The line that goes at the end of the issue description.</summary>
    public static string Line(string marker) => "Error fingerprint: `" + marker + "` (lets Cshubben find this issue again)";

    /// <summary>The markers in a text.</summary>
    public static IReadOnlyList<string> Find(string? text) =>
        string.IsNullOrEmpty(text) ? Array.Empty<string>() : Pattern.Matches(text).Select(m => m.Value).Distinct(StringComparer.Ordinal).ToList();

    /// <summary>
    /// The issue of each group, by group key. An open issue wins over a closed one, then the most recently updated, so a closed issue
    /// only shows when nothing is open: then the error came back after it was closed.
    /// </summary>
    public static IReadOnlyDictionary<string, KnownIssue> Match(string app, IEnumerable<ErrorGroup> groups, IEnumerable<KnownIssue> issues)
    {
        ArgumentNullException.ThrowIfNull(groups);
        ArgumentNullException.ThrowIfNull(issues);
        var byMarker = new Dictionary<string, KnownIssue>(StringComparer.Ordinal);
        foreach (var issue in issues)
        {
            foreach (var marker in Find(issue.Description))
            {
                if (!byMarker.TryGetValue(marker, out var current) || Better(issue, current)) byMarker[marker] = issue;
            }
        }

        var result = new Dictionary<string, KnownIssue>(StringComparer.Ordinal);
        foreach (var group in groups)
        {
            if (byMarker.TryGetValue(For(app, group.Key), out var issue)) result[group.Key] = issue;
        }

        return result;
    }

    /// <summary>"API-231 · In Progress".</summary>
    public static string Label(KnownIssue issue) => issue.Identifier + " · " + issue.State;

    private static bool Better(KnownIssue candidate, KnownIssue current) =>
        candidate.Done != current.Done ? !candidate.Done : candidate.UpdatedAt > current.UpdatedAt;
}
