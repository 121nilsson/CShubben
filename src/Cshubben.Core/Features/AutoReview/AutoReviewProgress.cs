namespace Cshubben.Core.Features.AutoReview;

/// <summary>Where an automatic review is, in the order the steps happen.</summary>
public enum AutoReviewStage
{
    /// <summary>The pull request and its diff are being fetched.</summary>
    Reading,

    /// <summary>Claude is reviewing.</summary>
    Reviewing,

    /// <summary>A second run is trying to show that the findings are wrong.</summary>
    Checking,

    /// <summary>The review is being posted to GitHub.</summary>
    Posting,
}

/// <summary>The automatic review that is being made right now. In memory only: it is gone when the review ends or the app closes.</summary>
/// <param name="Key">The key of the request, the same as its <see cref="AutoReviewRecord.Key"/>.</param>
/// <param name="StartedAt">When work on it started.</param>
public sealed record AutoReviewProgress(
    string Key,
    string PrId,
    string Repo,
    int Number,
    string Title,
    string Url,
    string AskedBy,
    AutoReviewStage Stage,
    DateTimeOffset StartedAt)
{
    public static AutoReviewProgress Start(AutoReviewTrigger trigger, DateTimeOffset now) =>
        new(trigger.Key, trigger.PrId, trigger.Repo, trigger.Number, trigger.Title, trigger.Url, trigger.AskedBy, AutoReviewStage.Reading, now);
}
