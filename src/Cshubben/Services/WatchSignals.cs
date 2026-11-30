using Cshubben.Core.Composition;
using Cshubben.Core.Features.Notifications;

namespace Cshubben.Services;

/// <summary>
/// What the background checks last saw outside the pull requests (drift, error spikes, Linear), kept so the Overview can rank it next to
/// the pull requests. Filled by <see cref="BackgroundWatch"/>, so it is empty until a check has run (and stays empty with notifications
/// off or no connection). The demo shows a sample so the page and its screenshots have something to rank.
/// </summary>
static class WatchSignals
{
    private static readonly object Gate = new();
    private static IReadOnlyList<WatchedRepoState> _repos = Array.Empty<WatchedRepoState>();
    private static IReadOnlyList<WatchedErrorSpike> _spikes = Array.Empty<WatchedErrorSpike>();
    private static WatchedLinear? _linear;

    public static NeedsSignals Current
    {
        get
        {
            if (AppOptions.Demo) return Demo;
            lock (Gate) return new NeedsSignals(_repos, _spikes, _linear);
        }
    }

    public static void SetRepos(IReadOnlyList<WatchedRepoState> repos)
    {
        lock (Gate) _repos = repos;
    }

    public static void SetSpikes(IReadOnlyList<WatchedErrorSpike> spikes)
    {
        lock (Gate) _spikes = spikes;
    }

    public static void SetLinear(WatchedLinear linear)
    {
        lock (Gate) _linear = linear;
    }

    private static readonly NeedsSignals Demo = new(
        new[] { new WatchedRepoState("acme/api", true, "1", "main is red: CI", Array.Empty<WatchedDeployFailure>()) },
        new[] { new WatchedErrorSpike("binders-api", "binders-api:1", "181 / h now, 9× the usual rate") },
        null);
}
