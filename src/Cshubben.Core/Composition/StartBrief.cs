using System.Globalization;
using Cshubben.Core.Logic;
using Cshubben.Core.Model;

namespace Cshubben.Core.Composition;

/// <summary>One quiet status tile on the start page: main, errors, Linear.</summary>
/// <param name="Label">What it is about.</param>
/// <param name="Value">The short state: "Green", "2 red", "Not checked yet".</param>
/// <param name="Hint">One line of detail.</param>
/// <param name="Tone">Neutral when fine or unknown; colour only when it needs you.</param>
public sealed record HealthTile(string Label, string Value, string Hint, Tone Tone);

/// <summary>
/// The words at the top of the start page, made by the app itself (no Claude, no cost): the date line, one or two sentences on what
/// needs you, and the health tiles. Pure. A written Claude briefing, when there is one, is shown beside it, not instead of it.
/// </summary>
public static class StartBrief
{
    /// <summary>"Wednesday 2 December", in English, for the viewer's local date.</summary>
    public static string DateLine(DateTimeOffset localNow) =>
        localNow.ToString("dddd d MMMM", CultureInfo.InvariantCulture);

    /// <summary>
    /// A short plain summary, most urgent first: main, error spikes, failed deploys, then reviews, your own blocked PRs and merges; at most
    /// <see cref="MaxFacts"/> sentences. Says that all is quiet when nothing needs you. Main is only called green when a background check has seen it.
    /// </summary>
    public static string Headline(IReadOnlyList<NeedItem> queue, NeedsSignals? signals)
    {
        ArgumentNullException.ThrowIfNull(queue);
        signals ??= NeedsSignals.None;
        var parts = new List<string>();

        var redMains = signals.Repos.Where(r => r.MainRed).Select(r => r.Repo).ToList();
        if (redMains.Count == 1) parts.Add("Main is red in " + redMains[0] + ".");
        else if (redMains.Count > 1) parts.Add("Main is red in " + redMains.Count.ToString(CultureInfo.InvariantCulture) + " repositories.");
        else if (signals.Repos.Count > 0) parts.Add("Main is green.");

        var spikes = signals.Spikes.Select(s => s.App).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (spikes.Count == 1) parts.Add("Errors are spiking in " + spikes[0] + ".");
        else if (spikes.Count > 1) parts.Add("Errors are spiking in " + spikes.Count.ToString(CultureInfo.InvariantCulture) + " applications.");

        var deploys = signals.Repos.Sum(r => r.DeployFailures.Count);
        if (deploys > 0) parts.Add(Count(deploys, "deployment", "deployments") + " failed.");

        var reviews = queue.Where(i => i.Kind == NeedKind.Review).Select(i => i.PrId).Distinct().Count()
            + queue.Where(i => i.Kind == NeedKind.ReviewBacklog).Sum(i => LeadingNumber(i.Title));
        if (reviews > 0) parts.Add(Count(reviews, "review waits", "reviews wait") + " on you.");

        var blocked = queue.Count(i => i.Kind == NeedKind.PullRequest && i.Score >= NeedsYouQueue.OwnBlockedScore);
        if (blocked > 0) parts.Add(Count(blocked, "of your pull requests is", "of your pull requests are") + " blocked.");

        var merge = queue.Count(i => i.Kind == NeedKind.ReadyToMerge);
        if (merge > 0) parts.Add(Count(merge, "is", "are") + " ready to merge.");

        if (queue.Count == 0)
            parts.Add("Nothing needs you right now. A good time for deep work.");
        else if (parts.Count == 0 || (parts.Count == 1 && signals.Repos.Count > 0 && redMains.Count == 0))
            parts.Add(Count(queue.Count, "thing needs", "things need") + " you.");

        // The focus card right below says where to start, so the summary stays short: the most urgent facts only.
        return string.Join(" ", parts.Take(MaxFacts));
    }

    /// <summary>The most sentences the summary holds; more would wrap to many lines in a narrow window.</summary>
    public const int MaxFacts = 3;

    /// <summary>The status tiles: main, errors and Linear. Unknown until the background checks have run, and then said so quietly.</summary>
    public static IReadOnlyList<HealthTile> Health(NeedsSignals? signals)
    {
        signals ??= NeedsSignals.None;
        var tiles = new List<HealthTile>();

        if (signals.Repos.Count == 0)
        {
            tiles.Add(new HealthTile("Main", "Not checked yet", "Turn on notifications to watch it", Tone.Neutral));
        }
        else
        {
            var red = signals.Repos.Where(r => r.MainRed).ToList();
            var deploys = signals.Repos.Sum(r => r.DeployFailures.Count);
            tiles.Add(red.Count > 0
                ? new HealthTile("Main", Count(red.Count, "red", "red"), string.Join(", ", red.Select(r => r.Repo)), Tone.Danger)
                : deploys > 0
                    ? new HealthTile("Main", "Green", Count(deploys, "deploy failed", "deploys failed"), Tone.Warning)
                    : new HealthTile("Main", "Green", Count(signals.Repos.Count, "repository watched", "repositories watched"), Tone.Neutral));
        }

        var spikes = signals.Spikes.Select(s => s.App).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        tiles.Add(spikes.Count > 0
            ? new HealthTile("Errors", Count(spikes.Count, "spike", "spikes"), string.Join(", ", spikes), Tone.Danger)
            : new HealthTile("Errors", "Calm", "No spikes seen", Tone.Neutral));

        if (signals.Linear is not { } linear)
        {
            tiles.Add(new HealthTile("Linear", "Not checked yet", "Connect Linear in Settings", Tone.Neutral));
        }
        else
        {
            var open = linear.Issues.Count;
            tiles.Add(linear.OutOfSync.Count > 0
                ? new HealthTile("Linear", Count(linear.OutOfSync.Count, "out of sync", "out of sync"), Count(open, "open issue", "open issues"), Tone.Warning)
                : new HealthTile("Linear", Count(open, "open issue", "open issues"), "In sync with GitHub", Tone.Neutral));
        }

        return tiles;
    }

    private static string Count(int n, string one, string many) =>
        n.ToString(CultureInfo.InvariantCulture) + " " + (n == 1 ? one : many);

    /// <summary>"4 more review requests" → 4.</summary>
    private static int LeadingNumber(string text)
    {
        var digits = new string(text.TakeWhile(char.IsDigit).ToArray());
        return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0;
    }
}
