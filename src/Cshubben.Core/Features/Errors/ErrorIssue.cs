namespace Cshubben.Core.Features.Errors;

/// <summary>What a Linear issue for an error group will say. Priority uses Linear's scale: 1 urgent, 2 high, 3 medium, 4 low.</summary>
public sealed record ErrorIssueDraft(string Title, string Description, int Priority);

/// <summary>
/// Drafts a Linear issue from an error group. The description is the redacted group summary, so nothing sensitive reaches Linear.
/// Pure, so the rules are tested.
/// </summary>
public static class ErrorIssue
{
    private const int MaxTitle = 120;

    /// <summary>Errors in 24 hours from which a new or rising error counts as high priority.</summary>
    public const int HighCount = 20;

    public static ErrorIssueDraft Draft(
        string app,
        ErrorGroup group,
        GroupStatus status,
        string? repo,
        DeployedVersion? running,
        DeployLink? firstSeenAfter,
        DateTimeOffset now)
    {
        var title = app + ": " + LogRedactor.Redact(group.Title).Replace("\r", " ").Replace("\n", " ").Trim();
        if (title.Length > MaxTitle)
        {
            // Not in the middle of a character that takes two chars (an emoji, say).
            var cut = MaxTitle - 1;
            if (char.IsHighSurrogate(title[cut - 1])) cut--;
            title = title[..cut] + "…";
        }

        var description = ErrorReport.Group(app, group, status, repo, running, firstSeenAfter, now)
            + "\n\nCreated from the Errors page in Cshubben.\n\n" + ErrorIssueMarker.Line(ErrorIssueMarker.For(app, group.Key));
        return new ErrorIssueDraft(title, description, PriorityOf(group, status));
    }

    /// <summary>New or rising errors with many occurrences are high, other live errors medium, fading or stopped ones low.</summary>
    public static int PriorityOf(ErrorGroup group, GroupStatus status) => status switch
    {
        _ when group.Kind == ErrorKind.Expected => 4,
        GroupStatus.Fading or GroupStatus.Stopped => 4,
        GroupStatus.New or GroupStatus.Returned or GroupStatus.Rising when group.Count >= HighCount => 2,
        _ => 3,
    };
}
