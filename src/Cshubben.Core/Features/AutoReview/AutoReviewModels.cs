namespace Cshubben.Core.Features.AutoReview;

public enum AutoReviewTriggerKind
{
    /// <summary>The viewer was asked personally to review the pull request.</summary>
    ReviewRequest,

    /// <summary>A comment mentions the viewer and asks for a review.</summary>
    Comment,

    /// <summary>The viewer pressed "Auto-review now" in the app. Needs neither the switch nor a marked person: the press is the request.</summary>
    Manual,
}

/// <summary>One request for an automatic review that passed every rule and has not been answered.</summary>
/// <param name="Key">Stable key of the request: the same request never gives two reviews.</param>
/// <param name="AskedBy">Login of the person who asked.</param>
/// <param name="At">When they asked.</param>
/// <param name="Attempt">1 for the first try, 2 for the retry.</param>
public sealed record AutoReviewTrigger(
    string Key,
    AutoReviewTriggerKind Kind,
    string PrId,
    string Repo,
    int Number,
    string Title,
    string Url,
    string AskedBy,
    DateTimeOffset At,
    int Attempt = 1);

public enum AutoReviewState
{
    /// <summary>A review was started and its end was never recorded (the app closed, or it is running now).</summary>
    Started,

    /// <summary>The review is on GitHub.</summary>
    Posted,

    /// <summary>It could not be made or posted; tried again once.</summary>
    Failed,

    /// <summary>Deliberately not reviewed (for example: the pull request was closed meanwhile).</summary>
    Skipped,
}

/// <summary>What became of one request. Kept so a request is answered once, and so the user can see what was posted in their name.</summary>
/// <param name="Comments">Inline comments posted with the review.</param>
/// <param name="Detail">Why it failed or was skipped; empty when posted.</param>
/// <param name="HeadSha">The commit that was reviewed, when known.</param>
/// <param name="AskedAt">When the request was made.</param>
/// <param name="At">When this record was last written.</param>
public sealed record AutoReviewRecord(
    string Key,
    string PrId,
    string Repo,
    int Number,
    string Title,
    string Url,
    string AskedBy,
    AutoReviewState State,
    int Comments,
    string Detail,
    string HeadSha,
    int Attempts,
    DateTimeOffset AskedAt,
    DateTimeOffset At)
{
    public static AutoReviewRecord Start(AutoReviewTrigger trigger, DateTimeOffset now) =>
        new(trigger.Key, trigger.PrId, trigger.Repo, trigger.Number, trigger.Title, trigger.Url, trigger.AskedBy,
            AutoReviewState.Started, 0, "", "", trigger.Attempt, trigger.At, now);
}
