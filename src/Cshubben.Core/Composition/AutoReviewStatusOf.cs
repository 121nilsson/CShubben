using System.Globalization;
using Cshubben.Core.Features.AutoReview;
using Cshubben.Core.Features.Settings;
using Cshubben.Core.Logic;
using Cshubben.Core.Model;

namespace Cshubben.Core.Composition;

/// <summary>
/// Says, for one pull request in the review queue, where its automatic review stands: running, queued, done, failed, or why it will
/// not get one. Follows the rules of <see cref="AutoReviewPlanner.Plan"/> for review requests, so the queue never promises a review the
/// planner would not start. Pure: no clock, no I/O.
/// </summary>
public static class AutoReviewStatusOf
{
    /// <param name="running">The review being made right now, if any.</param>
    /// <param name="blocked">Why nothing can be posted (<see cref="AutoReviewPlanner.Blocked"/>), or null.</param>
    /// <param name="fallbackSince">As for <see cref="AutoReviewPlanner.Plan"/>.</param>
    /// <param name="requested">The "Auto-review now" press waiting for this pull request, if any (<see cref="AutoReviewTriggerKind.Manual"/>).</param>
    /// <returns>Null when there is nothing to say: no personal review request and no record, the viewer's own pull request, a bot.</returns>
    public static AutoReviewStatus? For(
        PullRequest pr,
        HubSnapshot snapshot,
        AutoReviewSettings settings,
        IReadOnlyList<AutoReviewRecord> records,
        AutoReviewProgress? running,
        string? blocked,
        DateTimeOffset now,
        DateTimeOffset fallbackSince,
        AutoReviewTrigger? requested = null)
    {
        ArgumentNullException.ThrowIfNull(pr);
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(records);

        if (running is not null && running.PrId == pr.Id)
        {
            return new AutoReviewStatus(AutoReviewStatusKind.Running, "Claude reviewing",
                AutoReviewText.RunningSentence(running, now), Tone.Accent, running.AskedBy, true);
        }

        // The user pressed "Auto-review now": that is the news until it starts, whatever the rules for requests say.
        if (requested is not null && requested.PrId == pr.Id)
        {
            return blocked is not null
                ? new AutoReviewStatus(AutoReviewStatusKind.Blocked, "Auto-review blocked", blocked, Tone.Warning, requested.AskedBy, true)
                : new AutoReviewStatus(AutoReviewStatusKind.Queued, "Auto-review queued",
                    "You asked for it " + Ago(requested.At, now) + ". Claude reviews it next and posts the result in your name, marked as automatic.",
                    Tone.Accent, requested.AskedBy, true);
        }

        snapshot.ReviewInfos.TryGetValue(pr.Id, out var info);
        var at = info?.RequestedAt;
        var latest = records.Where(r => r.PrId == pr.Id).OrderByDescending(r => r.At).FirstOrDefault();

        // What was done about this request, or about a later one, is the news.
        if (latest is not null && (at is null || latest.At >= at || latest.Key == AutoReviewPlanner.RequestKey(pr.Id, at.Value)))
            return FromRecord(latest, now);
        if (at is not { } askedAt) return null;

        var viewer = snapshot.Viewer;
        var askedBy = string.IsNullOrEmpty(info!.RequestedBy) ? pr.Author : info.RequestedBy;
        if (AutoReviewPlanner.Same(pr.Author, viewer) || AutoReviewPlanner.Same(askedBy, viewer)) return null;
        if (askedBy.EndsWith("[bot]", StringComparison.OrdinalIgnoreCase)) return null;

        if (!settings.Enabled)
        {
            return new AutoReviewStatus(AutoReviewStatusKind.Off, "Auto-review off",
                "Automatic reviews are switched off. Switch them on under Settings > Reviews.", Tone.Neutral, askedBy, false);
        }

        if (settings.Find(askedBy) is not { } person)
        {
            return new AutoReviewStatus(AutoReviewStatusKind.NotMarked, "Not auto-reviewed",
                "@" + askedBy + " asked for your review, but may not ask for automatic reviews.", Tone.Neutral, askedBy, false);
        }

        var login = person.Login;
        var since = settings.Since ?? fallbackSince;
        if (askedAt <= person.Since || askedAt <= since)
        {
            var before = askedAt <= since ? "before you switched automatic reviews on" : "before you let them ask for automatic reviews";
            return new AutoReviewStatus(AutoReviewStatusKind.AskedTooEarly, "Asked before auto-review",
                "@" + login + " asked " + Ago(askedAt, now) + ", " + before + ". Only requests made after that are reviewed: ask @" + login
                + " to request your review again, or write \"@" + viewer + " review, please\" on the pull request.",
                Tone.Neutral, login, true);
        }

        if (pr.IsDraft)
        {
            return new AutoReviewStatus(AutoReviewStatusKind.WaitsForReady, "Auto-review when ready",
                "A draft: Claude reviews it automatically for @" + login + " once it is marked ready for review.", Tone.Neutral, login, true);
        }

        if (blocked is not null)
            return new AutoReviewStatus(AutoReviewStatusKind.Blocked, "Auto-review blocked", blocked, Tone.Warning, login, true);

        if (AutoReviewPlanner.UsedToday(records, now) >= settings.MaxPerDay)
        {
            return new AutoReviewStatus(AutoReviewStatusKind.LimitReached, "Auto-review waits",
                "The limit of " + settings.MaxPerDay.ToString(CultureInfo.InvariantCulture)
                + " automatic reviews a day is used up, so this one waits until a slot is free.", Tone.Warning, login, true);
        }

        return new AutoReviewStatus(AutoReviewStatusKind.Queued, "Auto-review queued",
            "@" + login + " asked " + Ago(askedAt, now) + ". Claude reviews it automatically at a coming refresh, one pull request at a time.",
            Tone.Accent, login, true);
    }

    private static AutoReviewStatus FromRecord(AutoReviewRecord record, DateTimeOffset now)
    {
        var retry = record.Attempts < AutoReviewPlanner.MaxAttempts;
        return record.State switch
        {
            AutoReviewState.Posted => new AutoReviewStatus(AutoReviewStatusKind.Posted, "Auto-reviewed",
                "Claude posted an automatic review " + Ago(record.At, now) + ", " + AutoReviewText.PostedDetail(record.Comments, record.AskedBy) + ".",
                Tone.Success, record.AskedBy, true, record),
            AutoReviewState.Failed when retry => new AutoReviewStatus(AutoReviewStatusKind.Retrying, "Auto-review retrying",
                Stop(AutoReviewText.Outcome(record)) + " It is tried once more at a coming refresh.", Tone.Warning, record.AskedBy, true, record),
            AutoReviewState.Failed => new AutoReviewStatus(AutoReviewStatusKind.Failed, "Auto-review failed",
                Stop(AutoReviewText.Outcome(record)), Tone.Warning, record.AskedBy, true, record),
            AutoReviewState.Skipped => new AutoReviewStatus(AutoReviewStatusKind.Skipped, "Auto-review skipped",
                Stop(AutoReviewText.Outcome(record)), Tone.Neutral, record.AskedBy, true, record),
            _ => new AutoReviewStatus(AutoReviewStatusKind.CutShort, "Auto-review cut short",
                "An automatic review started " + Ago(record.At, now) + " and never finished: the app closed or it broke off. Nothing was posted."
                + (retry ? " It is tried once more later." : ""), Tone.Warning, record.AskedBy, true, record),
        };
    }

    /// <summary>The text as a sentence: a full stop added unless it already ends in one.</summary>
    private static string Stop(string text) =>
        text.Length == 0 || text[^1] is '.' or '!' or '?' or '…' ? text : text + ".";

    /// <summary>
    /// The label of the "Auto-review now" button, or null when it is not offered: on the viewer's own pull request, and while a review of it
    /// is running, queued or about to be tried again (pressing would add nothing). After a review it reads "Auto-review again".
    /// </summary>
    public static string? NowLabel(AutoReviewStatus? status, PullRequest pr, string? viewer)
    {
        ArgumentNullException.ThrowIfNull(pr);
        if (string.IsNullOrWhiteSpace(viewer) || AutoReviewPlanner.Same(pr.Author, viewer)) return null;
        return status?.Kind switch
        {
            AutoReviewStatusKind.Running or AutoReviewStatusKind.Queued or AutoReviewStatusKind.Retrying => null,
            AutoReviewStatusKind.Posted or AutoReviewStatusKind.Failed or AutoReviewStatusKind.CutShort or AutoReviewStatusKind.Skipped => "Auto-review again",
            _ => "Auto-review now",
        };
    }

    /// <summary>"just now", "5 min ago", "2 d ago".</summary>
    public static string Ago(DateTimeOffset then, DateTimeOffset now) =>
        now - then < TimeSpan.FromMinutes(1) ? "just now" : Age.Format(then, now) + " ago";
}
