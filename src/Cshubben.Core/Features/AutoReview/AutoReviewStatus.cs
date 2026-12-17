using Cshubben.Core.Logic;

namespace Cshubben.Core.Features.AutoReview;

/// <summary>Where one pull request stands with automatic reviews, from running now to why it will not get one.</summary>
public enum AutoReviewStatusKind
{
    /// <summary>Claude is reviewing it right now.</summary>
    Running,

    /// <summary>It passes every rule and is reviewed at a coming refresh.</summary>
    Queued,

    /// <summary>A failed try that is made once more.</summary>
    Retrying,

    /// <summary>It would be reviewed, but nothing can be posted (writes to GitHub off, Claude Code missing).</summary>
    Blocked,

    /// <summary>It would be reviewed, but the daily limit is used up.</summary>
    LimitReached,

    /// <summary>A draft: a review request on it waits until it is ready.</summary>
    WaitsForReady,

    /// <summary>The request was made before the person was marked or before the feature was switched on, so it is not answered.</summary>
    AskedTooEarly,

    /// <summary>The person who asked may not ask for automatic reviews.</summary>
    NotMarked,

    /// <summary>Automatic reviews are switched off.</summary>
    Off,

    /// <summary>A review was posted.</summary>
    Posted,

    /// <summary>Tried and not posted, for the last time.</summary>
    Failed,

    /// <summary>Started and never finished (the app closed, or it broke off).</summary>
    CutShort,

    /// <summary>Deliberately not reviewed.</summary>
    Skipped,
}

/// <summary>What the review queue and the inspector say about one pull request's automatic review.</summary>
/// <param name="Short">Two or three words, for a pill in a list.</param>
/// <param name="Sentence">What it means and what the user can do about it: the pill's tooltip and the inspector's line.</param>
/// <param name="AskedBy">The login whose request this is about, when there is one (the inspector offers to mark or unmark them).</param>
/// <param name="InList">
/// False for what only the inspector shows (nobody marked, the feature off): the queue stays quiet about the many pull requests that
/// were never going to get an automatic review.
/// </param>
/// <param name="Record">The record the status comes from, when it comes from one.</param>
public sealed record AutoReviewStatus(
    AutoReviewStatusKind Kind,
    string Short,
    string Sentence,
    Tone Tone,
    string? AskedBy,
    bool InList,
    AutoReviewRecord? Record = null);
