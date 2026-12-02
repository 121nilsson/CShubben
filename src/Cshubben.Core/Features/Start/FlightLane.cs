using Cshubben.Core.Logic;
using Cshubben.Core.Model;

namespace Cshubben.Core.Features.Start;

/// <summary>Where one of your own pull requests stands on its way to main.</summary>
public enum FlightStage { Draft, Review, Changes, Blocked, Ready }

/// <summary>One stage of the lane and the pull requests in it, oldest activity first (those have waited longest).</summary>
public sealed record FlightColumn(FlightStage Stage, string Label, Tone Tone, IReadOnlyList<PullRequest> Prs);

/// <summary>
/// "Your work in flight": your own pull requests placed on the road Draft → Review → Changes → Blocked → Ready. Pure.
/// Colour is spent only where it needs you: a blocked PR (failing CI or conflicts) is danger, one with requested changes or open
/// threads is warning, one ready to merge is success. Draft and Review are quiet.
/// </summary>
public static class FlightLane
{
    public static readonly IReadOnlyList<FlightStage> Stages = [FlightStage.Draft, FlightStage.Review, FlightStage.Changes, FlightStage.Blocked, FlightStage.Ready];

    public static FlightStage StageOf(PullRequest pr)
    {
        ArgumentNullException.ThrowIfNull(pr);
        if (pr.IsDraft) return FlightStage.Draft;
        if (pr.Ci == CiState.Failure || pr.Merge == MergeState.Conflicting) return FlightStage.Blocked;
        if (NextAction.For(pr).Kind == NextActionKind.Merge) return FlightStage.Ready;
        if (pr.Review == ReviewDecision.ChangesRequested || pr.UnresolvedThreads > 0) return FlightStage.Changes;
        return FlightStage.Review;
    }

    public static IReadOnlyList<FlightColumn> Build(IEnumerable<PullRequest> authored)
    {
        ArgumentNullException.ThrowIfNull(authored);
        var byStage = authored.GroupBy(StageOf).ToDictionary(g => g.Key, g => (IReadOnlyList<PullRequest>)g.OrderBy(p => p.UpdatedAt).ToList());
        return Stages
            .Select(s =>
            {
                var prs = byStage.TryGetValue(s, out var list) ? list : Array.Empty<PullRequest>();
                return new FlightColumn(s, Label(s), prs.Count == 0 ? Tone.Neutral : ToneOf(s), prs);
            })
            .ToList();
    }

    public static string Label(FlightStage stage) => stage switch
    {
        FlightStage.Draft => "Draft",
        FlightStage.Review => "In review",
        FlightStage.Changes => "Changes",
        FlightStage.Blocked => "Blocked",
        _ => "Ready",
    };

    private static Tone ToneOf(FlightStage stage) => stage switch
    {
        FlightStage.Blocked => Tone.Danger,
        FlightStage.Changes => Tone.Warning,
        FlightStage.Ready => Tone.Success,
        _ => Tone.Neutral,
    };
}
