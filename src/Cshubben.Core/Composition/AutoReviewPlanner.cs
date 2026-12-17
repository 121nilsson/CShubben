using System.Globalization;
using Cshubben.Core.Features.AutoReview;
using Cshubben.Core.Features.GitHub;
using Cshubben.Core.Features.Settings;
using Cshubben.Core.Model;

namespace Cshubben.Core.Composition;

/// <summary>
/// Decides which requests get an automatic review now. The one place that knows the snapshot, the mention search, the settings
/// and the record of what was already done, so those features stay independent of each other. Pure: no clock, no I/O.
/// </summary>
public static class AutoReviewPlanner
{
    /// <summary>A request is tried this many times at most (the first try and one retry).</summary>
    public const int MaxAttempts = 2;

    /// <summary>A review that was started and never finished is taken to be dead after this long, and may be tried again.</summary>
    public static readonly TimeSpan StartedIsStaleAfter = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Why no automatic review can be made at all, in words for the settings card; null when they can. Being switched off is not a
    /// problem to report, so that gives null too: ask <see cref="AutoReviewSettings.Enabled"/> for that.
    /// </summary>
    public static string? Blocked(AutoReviewSettings settings, bool writesAllowed, bool claudeAvailable)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!settings.Enabled) return null;
        if (!writesAllowed) return "Nothing is posted while writes to GitHub are off. Turn on \"Allow writes to GitHub\" under Settings > Connections.";
        if (!claudeAvailable) return "Claude Code is not installed, so no review can be made. Install it and sign in (claude auth login).";
        // Nobody being marked is not a problem: the user can still ask for themself.
        return null;
    }

    /// <summary>
    /// The requests to answer, oldest first, at most what the daily limit leaves. Rules: the feature is on; the person who asked is a
    /// marked favourite, not a bot, and the pull request is not the viewer's own; or the viewer asked for themself in a comment, which
    /// counts on any pull request; a review request on a draft waits until the draft is ready, a comment that asks is answered on a
    /// draft too; the request was made
    /// after the feature was switched on and after the person was marked; it has not been answered (a posted review also answers every
    /// earlier request on the same pull request) and has not failed <see cref="MaxAttempts"/> times; one request per pull request.
    /// </summary>
    /// <param name="mentions">Pull requests that mention the viewer, from <see cref="MentionSearch"/>; empty when that search was not run.</param>
    /// <param name="records">What was done so far (<see cref="AutoReviewStore.All"/>).</param>
    /// <param name="fallbackSince">Used when the settings carry no "since" (a hand-edited file): normally when the app started.</param>
    public static IReadOnlyList<AutoReviewTrigger> Plan(
        HubSnapshot snapshot,
        IReadOnlyList<PrMention> mentions,
        AutoReviewSettings settings,
        IReadOnlyList<AutoReviewRecord> records,
        DateTimeOffset now,
        DateTimeOffset fallbackSince)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(mentions);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(records);

        var viewer = snapshot.Viewer;
        if (!settings.Enabled || string.IsNullOrWhiteSpace(viewer)) return Array.Empty<AutoReviewTrigger>();
        var since = settings.Since ?? fallbackSince;

        var found = new List<AutoReviewTrigger>();

        foreach (var pr in snapshot.Reviews)
        {
            if (pr.IsDraft || Same(pr.Author, viewer)) continue;
            if (!snapshot.ReviewInfos.TryGetValue(pr.Id, out var info) || info.RequestedAt is not { } at) continue;
            var askedBy = string.IsNullOrEmpty(info.RequestedBy) ? pr.Author : info.RequestedBy;
            if (!MayAsk(askedBy, viewer, settings, since, at)) continue;
            found.Add(new AutoReviewTrigger(
                RequestKey(pr.Id, at),
                AutoReviewTriggerKind.ReviewRequest, pr.Id, pr.Repo, pr.Number, pr.Title, pr.Url, Spelled(settings, askedBy), at));
        }

        foreach (var mention in mentions)
        {
            // A draft counts here: someone who writes "review, please" on their draft wants it read as it is.
            foreach (var comment in mention.Comments)
            {
                // The viewer may ask for themself, on any pull request and their own too: mentioning yourself is no accident.
                // Anyone else must be marked, and never gets a review of the viewer's own pull request.
                var allowed = Same(comment.Author, viewer)
                    ? comment.At > since
                    : !Same(mention.Author, viewer) && MayAsk(comment.Author, viewer, settings, since, comment.At);
                if (!allowed) continue;
                if (!ReviewAsk.Matches(comment.Body, viewer)) continue;
                found.Add(new AutoReviewTrigger(
                    "comment:" + comment.Id,
                    AutoReviewTriggerKind.Comment, mention.PrId, mention.Repo, mention.Number, mention.Title, mention.Url,
                    Spelled(settings, comment.Author), comment.At));
            }
        }

        var byKey = new Dictionary<string, AutoReviewRecord>(StringComparer.Ordinal);
        foreach (var r in records) byKey[r.Key] = r;

        var open = new List<AutoReviewTrigger>();
        foreach (var trigger in found)
        {
            // A review posted after this request was made has answered it, whichever request started that review.
            if (records.Any(r => r.State == AutoReviewState.Posted && r.PrId == trigger.PrId && r.At >= trigger.At)) continue;

            if (!byKey.TryGetValue(trigger.Key, out var record))
            {
                open.Add(trigger);
                continue;
            }

            if (record.State is AutoReviewState.Posted or AutoReviewState.Skipped) continue;
            if (record.Attempts >= MaxAttempts) continue;
            if (record.State == AutoReviewState.Started && now - record.At < StartedIsStaleAfter) continue;
            open.Add(trigger with { Attempt = record.Attempts + 1 });
        }

        // One review per pull request: the newest request speaks for the older ones.
        var perPr = open
            .GroupBy(t => t.PrId, StringComparer.Ordinal)
            .Select(g => g.OrderByDescending(t => t.At).First())
            .OrderBy(t => t.At)
            .ToList();

        var usedToday = UsedToday(records, now);
        var left = Math.Max(0, settings.MaxPerDay - usedToday);
        return perPr.Take(left).ToList();
    }

    private static bool MayAsk(string? login, string viewer, AutoReviewSettings settings, DateTimeOffset since, DateTimeOffset askedAt)
    {
        if (string.IsNullOrEmpty(login) || Same(login, viewer)) return false;
        if (login.EndsWith("[bot]", StringComparison.OrdinalIgnoreCase)) return false;
        if (settings.Find(login) is not { } person) return false;
        return askedAt > since && askedAt > person.Since;
    }

    private static string Spelled(AutoReviewSettings settings, string login) => settings.Find(login)?.Login ?? login;

    /// <summary>The key of a review request: one per pull request and moment, so a new request on the same pull request is a new key.</summary>
    public static string RequestKey(string prId, DateTimeOffset at) => "request:" + prId + ":" + at.UtcTicks.ToString(CultureInfo.InvariantCulture);

    /// <summary>The key of an "Auto-review now" press: every press is its own request.</summary>
    public static string ManualKey(string prId, DateTimeOffset at) => "manual:" + prId + ":" + at.UtcTicks.ToString(CultureInfo.InvariantCulture);

    /// <summary>Reviews that count against the daily limit: every try in the last 24 hours that was not skipped.</summary>
    public static int UsedToday(IReadOnlyList<AutoReviewRecord> records, DateTimeOffset now) =>
        records.Count(r => r.State != AutoReviewState.Skipped && now - r.At < TimeSpan.FromHours(24));

    internal static bool Same(string? a, string? b) =>
        !string.IsNullOrEmpty(a) && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
