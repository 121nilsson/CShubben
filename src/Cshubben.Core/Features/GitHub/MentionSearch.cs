using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Cshubben.Core.Features.GitHub;

/// <summary>One comment in the conversation of a pull request.</summary>
public sealed record MentionComment(string Id, string Author, string Body, DateTimeOffset At, string Url);

/// <summary>An open pull request that mentions the viewer, with its newest conversation comments.</summary>
public sealed record PrMention(
    string PrId,
    string Repo,
    int Number,
    string Title,
    string Url,
    string Author,
    bool IsDraft,
    IReadOnlyList<MentionComment> Comments);

/// <summary>
/// Finds open pull requests that mention the viewer and were touched lately, with the whole text of their newest comments.
/// The activity feed cannot answer this: it keeps the first line of a comment only, and only for repositories that already have a
/// listed pull request. Pure: the query, its variables and the mapping of the answer.
/// </summary>
public static partial class MentionSearch
{
    public const int DefaultPageSize = 20;
    public const int CommentsPerPr = 20;

    public const string Query = """
        query($q: String!, $n: Int!) {
          rateLimit { cost remaining limit resetAt }
          search(query: $q, type: ISSUE, first: $n) {
            nodes {
              ... on PullRequest {
                id number title url isDraft
                author { login }
                repository { nameWithOwner }
                comments(last: 20) { nodes { id url createdAt author { login } body } }
              }
            }
          }
        }
        """;

    [GeneratedRegex(@"^[A-Za-z0-9](?:[A-Za-z0-9-]{0,38})$", RegexOptions.CultureInvariant)]
    private static partial Regex LoginPattern();

    /// <summary>
    /// The search text: open pull requests mentioning the viewer that changed at or after <paramref name="since"/>.
    /// A login that is not a plain GitHub login falls back to "@me", so nothing odd ends up in the search.
    /// </summary>
    public static string SearchText(string? viewer, DateTimeOffset since)
    {
        var who = viewer is not null && LoginPattern().IsMatch(viewer) ? viewer : "@me";
        return "is:pr is:open archived:false mentions:" + who
            + " updated:>=" + since.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)
            + " sort:updated-desc";
    }

    public static Dictionary<string, object?> Variables(string? viewer, DateTimeOffset since, int pageSize = DefaultPageSize) =>
        new() { ["q"] = SearchText(viewer, since), ["n"] = Math.Clamp(pageSize, 1, 50) };

    /// <summary>Maps the answer. Nodes without an id, a repository or a number, and comments without an id, an author or a time, are skipped.</summary>
    public static IReadOnlyList<PrMention> Parse(JsonElement data)
    {
        var result = new List<PrMention>();
        foreach (var node in J.Items(data, "search", "nodes"))
        {
            var id = J.Str(node, "id");
            var repo = J.Str(node, "repository", "nameWithOwner");
            var number = J.IntOrNull(node, "number");
            if (id.Length == 0 || repo.Length == 0 || number is null or <= 0) continue;

            var comments = new List<MentionComment>();
            foreach (var c in J.Items(node, "comments", "nodes"))
            {
                var commentId = J.Str(c, "id");
                var author = J.Str(c, "author", "login");
                var at = J.Time(c, "createdAt");
                if (commentId.Length == 0 || author.Length == 0 || at is null) continue;
                comments.Add(new MentionComment(commentId, author, J.Str(c, "body"), at.Value, J.Str(c, "url")));
            }

            result.Add(new PrMention(id, repo, number.Value, J.Str(node, "title"), J.Str(node, "url"), J.Str(node, "author", "login"), J.Bool(node, "isDraft"), comments));
        }

        return result;
    }
}
