using Cshubben.Core.Features.ChangeMap;
using Cshubben.Core.Features.Errors;
using Cshubben.Core.Features.Review;
using Cshubben.Core.Model;

namespace Cshubben.Services;

/// <summary>A change map and where to read its source from (null in demo mode).</summary>
sealed record ChangeMapResult(ChangeMap Map, IGitObjects? Git, bool IsDemo);

/// <summary>
/// Builds the change map of a pull request from the user's local clone: GitHub gives the head and the base branch's tip, the clone gives
/// the merge base and the code. Indexes are kept for the session, keyed by commit and scope.
/// </summary>
static class ChangeMapLoader
{
    private static readonly SnapshotCache Cache = new();

    public static string? FindClone(string clonesFolder, string repo) =>
        CodeWorktree.FindClone(clonesFolder, repo, folder => Directory.Exists(Path.Combine(folder, ".git")) || File.Exists(Path.Combine(folder, ".git")));

    public static ChangeMapResult Demo() => new(ChangeMapDemo.Map(), null, true);

    public static async Task<ChangeMapResult> LoadAsync(AppServices services, PullRequest pr, CancellationToken cancellationToken)
    {
        var hub = services.GitHub ?? throw new ChangeMapException("Connect GitHub in Settings to map a pull request.");
        var clone = FindClone(services.Settings.ClonesFolder, pr.Repo)
            ?? throw new ChangeMapException("No local clone of " + pr.Repo + " was found under "
                + (string.IsNullOrWhiteSpace(services.Settings.ClonesFolder) ? "the clones folder (none set; see Settings, Data)" : services.Settings.ClonesFolder) + ".");

        var review = new GitHubReviewData(hub.Rest, hub.GraphQl, hub.Writer) { DryRun = true };
        var context = await review.GetContextAsync(new ReviewTarget(pr.Id, pr.Repo, pr.Number, pr.Url, pr.Title), cancellationToken).ConfigureAwait(false);
        if (!GitCli.IsSafeRevision(context.HeadSha) || !GitCli.IsSafeRevision(context.BaseSha))
            throw new ChangeMapException("GitHub did not give the commits of " + pr.Repo + "#" + pr.Number + ".");

        var git = new GitCli(clone);
        var builder = new ChangeMapBuilder(git, Cache, clone);
        var range = await builder.PullRequestRangeAsync(context.BaseSha, context.HeadSha, CodeWorktree.PullRef(pr.Number), cancellationToken).ConfigureAwait(false);
        var map = await builder.BuildAsync(range, cancellationToken: cancellationToken).ConfigureAwait(false);
        return new ChangeMapResult(map, git, false);
    }

    /// <summary>What the change does inside a member: its base lines against its head lines, each read from its pinned commit.</summary>
    public static async Task<IReadOnlyList<MemberDiffLine>> MemberDiffAsync(ChangeMapResult result, FlowNode node, CancellationToken cancellationToken)
    {
        async Task<string?> Read(Side side, Declaration? declaration)
        {
            if (declaration is null) return null;
            if (result.Git is null) return ChangeMapDemo.SourceText(side, declaration.File);
            var sha = side == Side.Base ? result.Map.Range.BaseSha : result.Map.Range.HeadSha;
            var files = await result.Git.ReadFilesAsync(sha, new[] { declaration.File }, cancellationToken).ConfigureAwait(false);
            return files.GetValueOrDefault(declaration.File);
        }

        var before = await Read(Side.Base, node.Base).ConfigureAwait(false);
        var after = await Read(Side.Head, node.Head).ConfigureAwait(false);
        return MemberDiff.Build(before, node.Base?.Span, after, node.Head?.Span);
    }

    /// <summary>The lines around a location, read from the pinned commit of its side.</summary>
    public static async Task<IReadOnlyList<SourceLine>> PeekAsync(ChangeMapResult result, CodeLocation location, CancellationToken cancellationToken)
    {
        string? text;
        if (result.Git is null)
        {
            text = ChangeMapDemo.SourceText(location.Side, location.File);
        }
        else
        {
            var sha = location.Side == Side.Base ? result.Map.Range.BaseSha : result.Map.Range.HeadSha;
            var files = await result.Git.ReadFilesAsync(sha, new[] { location.File }, cancellationToken).ConfigureAwait(false);
            text = files.GetValueOrDefault(location.File);
        }

        return text is null ? Array.Empty<SourceLine>() : SourceSlice.Around(text, location.Line);
    }
}
