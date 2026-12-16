using System.Globalization;

namespace Cshubben.Core.Features.AutoReview;

/// <summary>The words of an automatic review: what is posted on GitHub and what the user is told.</summary>
public static class AutoReviewText
{
    public const string NothingFound = "Claude found nothing in the diff that it could tie to a line.";

    /// <summary>
    /// The body of the review: Claude's summary, a line when there are no inline comments, what Claude did not see, and a footer
    /// that says the review is automatic, who asked for it and that the account's owner has not read it.
    /// </summary>
    /// <param name="summary">Claude's own summary; may be empty.</param>
    /// <param name="comments">How many inline comments go with the review.</param>
    /// <param name="notSeen">A sentence about files that were left out of the prompt; empty when all were shown.</param>
    /// <param name="inBody">Comments written out here instead of on their lines, for when GitHub would not place them; each is one block of Markdown.</param>
    public static string Body(string? summary, int comments, string askedBy, string viewer, string? notSeen = null, IReadOnlyList<string>? inBody = null)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(summary)) parts.Add(summary.Trim());
        var written = inBody?.Where(b => !string.IsNullOrWhiteSpace(b)).Select(b => b.Trim()).ToList() ?? new List<string>();
        if (comments <= 0 && written.Count == 0) parts.Add(NothingFound);
        parts.AddRange(written);
        if (!string.IsNullOrWhiteSpace(notSeen)) parts.Add(notSeen.Trim());
        parts.Add("---\n" + Footer(askedBy, viewer));
        return string.Join("\n\n", parts);
    }

    public static string Footer(string askedBy, string viewer) =>
        "*Automated review by Claude, asked for by @" + askedBy + ". "
        + (string.IsNullOrWhiteSpace(viewer) ? "The account's owner has" : "@" + viewer + " has") + " not read it yet.*";

    /// <summary>"3 comments for @priya", "no comments for @priya".</summary>
    public static string PostedDetail(int comments, string askedBy) =>
        (comments switch
        {
            <= 0 => "no comments",
            1 => "1 comment",
            _ => comments.ToString(CultureInfo.InvariantCulture) + " comments",
        }) + " for @" + askedBy;

    /// <summary>"not posted for @priya: reason".</summary>
    public static string FailedDetail(string askedBy, string reason) =>
        "not posted for @" + askedBy + (string.IsNullOrWhiteSpace(reason) ? "" : ": " + Short(reason));

    /// <summary>One line for the list in Settings: "Posted, 3 comments", "Failed: reason", "Skipped: reason", "Running".</summary>
    public static string Outcome(AutoReviewRecord record) => record.State switch
    {
        AutoReviewState.Posted => "Posted, " + (record.Comments switch
        {
            <= 0 => "no comments",
            1 => "1 comment",
            _ => record.Comments.ToString(CultureInfo.InvariantCulture) + " comments",
        }),
        AutoReviewState.Failed => "Not posted" + (record.Detail.Length > 0 ? ": " + Short(record.Detail) : ""),
        AutoReviewState.Skipped => "Skipped" + (record.Detail.Length > 0 ? ": " + Short(record.Detail) : ""),
        _ => "Started",
    };

    private static string Short(string text)
    {
        var flat = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return flat.Length <= 160 ? flat : flat[..159].TrimEnd() + "…";
    }
}
