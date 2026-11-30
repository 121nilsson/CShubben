using System.Globalization;
using Cshubben.Core.Features.Notifications;
using Cshubben.Core.Logic;
using Cshubben.Core.Model;

namespace Cshubben.Core.Composition;

public enum NeedKind { MainRed, ErrorSpike, DeployFailed, PullRequest, ReadyToMerge, Review, ReviewBacklog, LinearSync }

/// <summary>One thing in the "do next" queue.</summary>
/// <param name="Key">Stable id (so the list does not flicker and a row keeps its identity).</param>
/// <param name="Title">What it is: "Main is red: acme/api", "Errors spiking: binders-api", "acme/api#12 Fix login".</param>
/// <param name="Reason">Why it is on the list and what to do.</param>
/// <param name="Score">Higher comes first. Only the order matters.</param>
/// <param name="PrId">The pull request to open, when the item is one.</param>
/// <param name="Repo">The repository, for drift items.</param>
/// <param name="App">The application, for error items.</param>
public sealed record NeedItem(string Key, NeedKind Kind, string Title, string Reason, Tone Tone, int Score, string? PrId = null, string? Repo = null, string? App = null);

/// <summary>What the background checks saw outside the pull requests: drift, error spikes and Linear. Empty until a check has run.</summary>
public sealed record NeedsSignals(
    IReadOnlyList<WatchedRepoState> Repos,
    IReadOnlyList<WatchedErrorSpike> Spikes,
    WatchedLinear? Linear)
{
    public static readonly NeedsSignals None = new(Array.Empty<WatchedRepoState>(), Array.Empty<WatchedErrorSpike>(), null);
}

/// <summary>
/// One ranked list of what needs the viewer, across pull requests, deployments, error spikes and Linear. Pure. The order says what a
/// person should do first: a broken main branch and a spiking application hurt others now, a failing own PR blocks you, a review request
/// waits on you, a merge is a quick win. Time breaks ties: the longer something has waited, the higher it goes (at most a few points).
/// </summary>
public static class NeedsYouQueue
{
    public const int MainRedScore = 100;
    public const int ErrorSpikeScore = 95;
    public const int DeployFailedScore = 90;
    public const int OwnBlockedScore = 80;
    public const int ReReviewScore = 70;
    public const int OwnAttentionScore = 65;
    public const int ReviewScore = 60;
    public const int MergeScore = 67;
    public const int OwnOtherScore = 45;
    public const int LinearScore = 35;
    public const int MaxAgeBonus = 10;

    /// <summary>The most review requests listed one by one; the rest are one summary row, so a long review queue does not bury everything else.</summary>
    public const int MaxReviews = 3;

    /// <summary>A review request from a bot (dependabot, renovate) ranks below every other review request.</summary>
    public const int BotReviewScore = 30;

    public const int BacklogScore = 50;

    public static IReadOnlyList<NeedItem> Build(HubSnapshot snapshot, NeedsSignals? signals, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        signals ??= NeedsSignals.None;
        var items = new List<NeedItem>();

        foreach (var repo in signals.Repos)
        {
            if (repo.MainRed)
                items.Add(new NeedItem("main:" + repo.Repo + ":" + repo.RunKey, NeedKind.MainRed, "Main is red: " + repo.Repo,
                    repo.MainDetail.Length > 0 ? repo.MainDetail : "The default branch has a failing workflow.", Tone.Danger, MainRedScore, Repo: repo.Repo));
            foreach (var failure in repo.DeployFailures)
                items.Add(new NeedItem("deploy:" + repo.Repo + ":" + failure.Key, NeedKind.DeployFailed, "Deploy failed: " + repo.Repo,
                    "A deployment to " + failure.Environment + " failed.", Tone.Danger, DeployFailedScore, Repo: repo.Repo));
        }

        foreach (var spike in signals.Spikes)
            items.Add(new NeedItem("spike:" + spike.Key, NeedKind.ErrorSpike, "Errors spiking: " + spike.App, spike.Text, Tone.Danger, ErrorSpikeScore, App: spike.App));

        foreach (var pr in snapshot.Authored)
        {
            var action = NextAction.For(pr);
            if (!action.IsActionable) continue;
            var (kind, score) = action.Kind switch
            {
                NextActionKind.Merge => (NeedKind.ReadyToMerge, MergeScore),
                NextActionKind.ResolveConflicts or NextActionKind.FixCi => (NeedKind.PullRequest, OwnBlockedScore),
                NextActionKind.AddressChanges or NextActionKind.ResolveThreads => (NeedKind.PullRequest, OwnAttentionScore),
                _ => (NeedKind.PullRequest, OwnOtherScore),
            };
            items.Add(new NeedItem("pr:" + pr.Id, kind, Title(pr), Reason(action, pr, now), action.Tone, score + AgeBonus(pr.UpdatedAt, now), PrId: pr.Id));
        }

        // Review requests: the first few one by one, the rest as one row. Bots rank below people.
        var reviews = new List<(NeedItem Item, bool Bot)>();
        foreach (var pr in snapshot.Reviews.Where(p => !p.IsDraft))
        {
            snapshot.ReviewInfos.TryGetValue(pr.Id, out var info);
            var action = NextAction.For(pr, info);
            if (!action.IsActionable) continue;
            var bot = IsBot(pr.Author);
            var score = bot ? BotReviewScore
                : action.Kind == NextActionKind.ReReview ? ReReviewScore
                : ReviewScore + (info?.RequestedDirectly == true ? 5 : 0);
            reviews.Add((new NeedItem("review:" + pr.Id, NeedKind.Review, Title(pr), Reason(action, pr, now), action.Tone,
                score + (bot ? 0 : AgeBonus(pr.UpdatedAt, now)), PrId: pr.Id), bot));
        }

        var ranked = reviews.OrderByDescending(r => r.Item.Score).ThenBy(r => r.Item.Key, StringComparer.Ordinal).ToList();
        items.AddRange(ranked.Take(MaxReviews).Select(r => r.Item));
        var rest = ranked.Skip(MaxReviews).ToList();
        if (rest.Count > 0)
        {
            var bots = rest.Count(r => r.Bot);
            items.Add(new NeedItem("review:backlog", NeedKind.ReviewBacklog,
                rest.Count + (rest.Count == 1 ? " more review request" : " more review requests"),
                bots > 0 ? "Open the review queue" + " (" + bots + (bots == 1 ? " is from a bot)" : " are from bots)") : "Open the review queue",
                Tone.Accent, BacklogScore));
        }

        if (signals.Linear is { } linear)
        {
            foreach (var sync in linear.OutOfSync)
                items.Add(new NeedItem("linear:" + sync.Key, NeedKind.LinearSync, "Linear out of sync: " + sync.Identifier, sync.Text, Tone.Warning, LinearScore));
        }

        return items
            .OrderByDescending(i => i.Score)
            .ThenBy(i => i.Key, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>One point per day something has waited, at most <see cref="MaxAgeBonus"/>.</summary>
    public static int AgeBonus(DateTimeOffset since, DateTimeOffset now)
    {
        var days = (int)Math.Floor((now - since).TotalDays);
        return Math.Clamp(days, 0, MaxAgeBonus);
    }

    public static string Label(NeedKind kind) => kind switch
    {
        NeedKind.MainRed => "Main red",
        NeedKind.ErrorSpike => "Errors",
        NeedKind.DeployFailed => "Deploy",
        NeedKind.ReadyToMerge => "Merge",
        NeedKind.Review => "Review",
        NeedKind.ReviewBacklog => "Reviews",
        NeedKind.LinearSync => "Linear",
        _ => "Your PR",
    };

    /// <summary>True for dependabot, renovate and other GitHub apps ("name[bot]").</summary>
    public static bool IsBot(string? author) =>
        !string.IsNullOrEmpty(author)
        && (author.EndsWith("[bot]", StringComparison.OrdinalIgnoreCase)
            || author.Contains("dependabot", StringComparison.OrdinalIgnoreCase)
            || author.Contains("renovate", StringComparison.OrdinalIgnoreCase));

    /// <summary>What to do, and how long it has waited when that is a few days or more. The label already says what it is, so the long reason is left out.</summary>
    private static string Reason(NextAction action, PullRequest pr, DateTimeOffset now)
    {
        var days = (int)Math.Floor((now - pr.UpdatedAt).TotalDays);
        return days >= 3 ? action.Label + " · last activity " + days.ToString(CultureInfo.InvariantCulture) + " days ago" : action.Label;
    }

    private static string Title(PullRequest pr) => pr.Repo + "#" + pr.Number.ToString(CultureInfo.InvariantCulture) + " " + pr.Title;
}

/// <summary>The part of the queue the briefing digest does not already hold, as plain lines for Claude.</summary>
public static class NeedsYouBriefing
{
    public const int MaxLines = 10;

    /// <summary>
    /// Main red, failed deployments, error spikes and Linear mismatches (the pull requests are in the digest already), most urgent first.
    /// Only names and short facts the app made itself: no log text.
    /// </summary>
    public static IReadOnlyList<string> Lines(IReadOnlyList<NeedItem> queue) =>
        queue
            .Where(i => i.Kind is NeedKind.MainRed or NeedKind.DeployFailed or NeedKind.ErrorSpike or NeedKind.LinearSync)
            .Take(MaxLines)
            .Select(i => "- [" + NeedsYouQueue.Label(i.Kind) + "] " + i.Title + " | " + i.Reason)
            .ToList();
}
