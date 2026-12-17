using System.Globalization;

namespace Cshubben.Core.Features.AutoReview;

/// <summary>The words of an automatic review: what is posted on GitHub and what the user is told.</summary>
public static class AutoReviewText
{
    /// <summary>
    /// The body of the review: a first line that says the review is done and how many comments it has, Claude's summary, the comments
    /// GitHub would not place, what Claude did not see, and a footer that says the review is automatic, who asked for it and that the
    /// account's owner has not read it.
    /// </summary>
    /// <param name="summary">Claude's own summary; may be empty.</param>
    /// <param name="comments">How many inline comments go with the review.</param>
    /// <param name="notSeen">A sentence about files that were left out of the prompt; empty when all were shown.</param>
    /// <param name="inBody">Comments written out here instead of on their lines, for when GitHub would not place them; each is one block of Markdown.</param>
    public static string Body(string? summary, int comments, string askedBy, string viewer, string? notSeen = null, IReadOnlyList<string>? inBody = null)
    {
        var written = inBody?.Where(b => !string.IsNullOrWhiteSpace(b)).Select(b => b.Trim()).ToList() ?? new List<string>();
        var parts = new List<string> { Headline(comments, written.Count) };
        if (!string.IsNullOrWhiteSpace(summary)) parts.Add(summary.Trim());
        parts.AddRange(written);
        if (!string.IsNullOrWhiteSpace(notSeen)) parts.Add(notSeen.Trim());
        parts.Add("---\n" + Footer(askedBy, viewer));
        return string.Join("\n\n", parts);
    }

    /// <summary>
    /// The first line of a posted review, so a reader sees at once that the review is finished and whether more than the summary
    /// belongs to it: "**Review done: 3 comments on the diff.**", or, with none, that the summary is all there is.
    /// </summary>
    /// <param name="comments">Inline comments on the diff.</param>
    /// <param name="written">Comments written into the review because GitHub would not place them on their lines.</param>
    public static string Headline(int comments, int written) =>
        written > 0
            ? "**Review done: " + Count(written) + ", written below because GitHub would not place them on their lines.**"
            : comments > 0
                ? "**Review done: " + Count(comments) + " on the diff.**"
                : "**Review done: no comments on the diff.** Claude found nothing to point out on a line, so this summary is the whole review.";

    private static string Count(int comments) =>
        comments == 1 ? "1 comment" : comments.ToString(CultureInfo.InvariantCulture) + " comments";

    /// <summary>The last line of a posted review. When the account's owner asked for it themself, it says so in one clause.</summary>
    public static string Footer(string askedBy, string viewer) =>
        !string.IsNullOrWhiteSpace(viewer) && string.Equals(askedBy, viewer, StringComparison.OrdinalIgnoreCase)
            ? "*Automated review by Claude, started by @" + viewer + ", who has not read it yet.*"
            : "*Automated review by Claude, asked for by @" + askedBy + ". "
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

    /// <summary>"Reading the pull request", "Claude is reviewing", "Checking the findings", "Posting the review".</summary>
    public static string Stage(AutoReviewStage stage) => stage switch
    {
        AutoReviewStage.Reading => "Reading the pull request",
        AutoReviewStage.Checking => "Checking the findings",
        AutoReviewStage.Posting => "Posting the review",
        _ => "Claude is reviewing",
    };

    /// <summary>How long a review has run: "just started", "1 min", "12 min".</summary>
    public static string Elapsed(DateTimeOffset startedAt, DateTimeOffset now)
    {
        var minutes = (int)Math.Floor((now - startedAt).TotalMinutes);
        return minutes < 1 ? "just started" : minutes.ToString(CultureInfo.InvariantCulture) + " min";
    }

    /// <summary>The running review in a few words, for a narrow place: "Reviewing acme/api #418".</summary>
    public static string RunningShort(AutoReviewProgress running) =>
        "Reviewing " + running.Repo + " #" + running.Number.ToString(CultureInfo.InvariantCulture);

    /// <summary>What the running review is doing and for how long: "Claude is reviewing · 3 min".</summary>
    public static string RunningLine(AutoReviewProgress running, DateTimeOffset now) =>
        Stage(running.Stage) + " · " + Elapsed(running.StartedAt, now);

    /// <summary>All of it in one sentence: "Automatic review of acme/api #418 for @priya. Claude is reviewing, 3 min."</summary>
    public static string RunningSentence(AutoReviewProgress running, DateTimeOffset now) =>
        "Automatic review of " + running.Repo + " #" + running.Number.ToString(CultureInfo.InvariantCulture) + " for @" + running.AskedBy + ". "
        + Stage(running.Stage) + ", " + Elapsed(running.StartedAt, now) + ".";

    /// <summary>
    /// One line for the list in Settings: "Posted, 3 comments", "Not posted: reason", "Skipped: reason". A started review that is not the
    /// one running now (the list shows that one with <see cref="RunningLine"/>) was cut short, by the app closing or by an error.
    /// </summary>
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
        _ => "Did not finish",
    };

    private static string Short(string text)
    {
        var flat = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return flat.Length <= 160 ? flat : flat[..159].TrimEnd() + "…";
    }
}
