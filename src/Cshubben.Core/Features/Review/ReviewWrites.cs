namespace Cshubben.Core.Features.Review;

/// <summary>
/// What the review page says while writes to GitHub are off. A write that others would see (a review, a reply, a
/// resolve, an edit, a delete) is refused with one of these texts instead of pretending to succeed, so a reviewer
/// never believes a comment was posted that never left the app.
/// </summary>
public static class ReviewWrites
{
    /// <summary>The standing notice under the review header.</summary>
    public const string Notice =
        "Writes to GitHub are off. Your comments stay here as drafts, and nothing you submit, reply to or resolve is sent.";

    /// <summary>Why the submit dialog cannot submit, with what happens to the drafts.</summary>
    public static string SubmitBlocked(int pendingComments) =>
        "Writes to GitHub are off, so this review cannot be submitted yet. "
        + (pendingComments switch
        {
            0 => "Your summary is kept.",
            1 => "Your summary and the pending comment are kept as drafts.",
            _ => "Your summary and the " + pendingComments.ToString(System.Globalization.CultureInfo.InvariantCulture) + " pending comments are kept as drafts.",
        })
        + " Turn on \"Allow writes to GitHub\" in Settings, then submit.";

    /// <summary>The message for one refused write. <paramref name="what"/> finishes "so …", e.g. "the reply was not posted".</summary>
    public static string Refused(string what) =>
        "Nothing was sent: writes to GitHub are off, so " + what + ". Turn on \"Allow writes to GitHub\" in Settings and try again.";
}

/// <summary>Thrown by a live review adapter when a write is asked for while writes to GitHub are off.</summary>
public sealed class ReviewWritesOffException : InvalidOperationException
{
    public ReviewWritesOffException(string what)
        : base(ReviewWrites.Refused(what))
    {
    }
}
