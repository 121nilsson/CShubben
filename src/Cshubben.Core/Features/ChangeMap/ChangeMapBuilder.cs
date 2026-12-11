namespace Cshubben.Core.Features.ChangeMap;

/// <summary>Indexes kept between maps. Keyed by commit and exact scope, never by what a diff asked for, so a reuse is always complete.</summary>
public sealed class SnapshotCache
{
    private readonly int _capacity;
    private readonly LinkedList<(string Key, CSharpIndex Index)> _entries = new();
    private readonly object _gate = new();

    public SnapshotCache(int capacity = 6) => _capacity = Math.Max(1, capacity);

    public static string KeyOf(string repo, string sha, AnalysisScope scope) => repo + "@" + sha + "#" + scope.Key;

    public CSharpIndex? TryGet(string key)
    {
        lock (_gate)
        {
            var node = _entries.First;
            while (node is not null && node.Value.Key != key) node = node.Next;
            if (node is null) return null;
            _entries.Remove(node);
            _entries.AddFirst(node);
            return node.Value.Index;
        }
    }

    public void Add(string key, CSharpIndex index)
    {
        lock (_gate)
        {
            _entries.AddFirst((key, index));
            while (_entries.Count > _capacity) _entries.RemoveLast();
        }
    }
}
/// <summary>Why a map could not be made, in words for the page.</summary>
public sealed class ChangeMapException : Exception
{
    public ChangeMapException(string message) : base(message)
    {
    }
}

/// <summary>Builds a <see cref="ChangeMap"/> from a local clone: pins the range, reads both snapshots, indexes them and walks the flow.</summary>
public sealed class ChangeMapBuilder
{
    private readonly IGitObjects _git;
    private readonly SnapshotCache _cache;
    private readonly string _repoKey;

    public ChangeMapBuilder(IGitObjects git, SnapshotCache cache, string repoKey)
    {
        _git = git;
        _cache = cache;
        _repoKey = repoKey;
    }

    /// <summary>
    /// The range of a whole pull request: the head, and the merge base of the base branch's tip and the head. Fetches what the clone lacks
    /// (the head through <paramref name="pullRef"/> when it is only on a pull request ref).
    /// </summary>
    public async Task<ChangeRange> PullRequestRangeAsync(string baseTipSha, string headSha, string? pullRef, CancellationToken cancellationToken = default)
    {
        var head = await EnsureAsync(headSha, pullRef, cancellationToken).ConfigureAwait(false);
        var tip = await EnsureAsync(baseTipSha, null, cancellationToken).ConfigureAwait(false);
        var mergeBase = await _git.MergeBaseAsync(tip, head, cancellationToken).ConfigureAwait(false)
            ?? throw new ChangeMapException("The base branch and the pull request have no common commit.");
        return new ChangeRange(mergeBase, head, ChangeRangeKind.MergeBase);
    }

    /// <summary>The range of a re-review: from the last reviewed commit to the head.</summary>
    public async Task<ChangeRange> SinceRangeAsync(string sinceSha, string headSha, string? pullRef, CancellationToken cancellationToken = default)
    {
        var head = await EnsureAsync(headSha, pullRef, cancellationToken).ConfigureAwait(false);
        var since = await EnsureAsync(sinceSha, pullRef, cancellationToken).ConfigureAwait(false);
        return new ChangeRange(since, head, ChangeRangeKind.SinceCommit);
    }

    private async Task<string> EnsureAsync(string sha, string? pullRef, CancellationToken cancellationToken)
    {
        if (await _git.ResolveAsync(sha, cancellationToken).ConfigureAwait(false) is { } found) return found;
        await _git.FetchAsync(sha, cancellationToken).ConfigureAwait(false);
        if (await _git.ResolveAsync(sha, cancellationToken).ConfigureAwait(false) is { } fetched) return fetched;
        if (pullRef is not null)
        {
            await _git.FetchAsync(pullRef, cancellationToken).ConfigureAwait(false);
            if (await _git.ResolveAsync(sha, cancellationToken).ConfigureAwait(false) is { } viaPull) return viaPull;
        }

        throw new ChangeMapException("The clone does not have commit " + sha[..Math.Min(7, sha.Length)] + " and git could not fetch it.");
    }

    public async Task<ChangeMap> BuildAsync(ChangeRange range, IProgress<string>? progress = null, FlowLimits? limits = null, CancellationToken cancellationToken = default)
    {
        progress?.Report("Reading the diffâ€¦");
        var files = ChangedLines.Parse(await _git.DiffAsync(range.BaseSha, range.HeadSha, cancellationToken).ConfigureAwait(false));
        var csharp = files.Where(f => ProjectScope.IsSource(f.Path) || ProjectScope.IsSource(f.BasePath)).ToArray();
        var other = files.Where(f => !csharp.Contains(f)).Select(f => f.Path).ToArray();

        if (csharp.Length == 0)
        {
            return new ChangeMap(range, Array.Empty<FlowNode>(), Array.Empty<FlowEdge>(), new Dictionary<string, int>(),
                AnalysisCoverage.Empty with { FilesWithoutAnalyzer = other, Notes = new[] { "No C# files changed." } });
        }

        progress?.Report("Indexing the baseâ€¦");
        var (baseIndex, baseScope) = await IndexAsync(range.BaseSha, csharp.Select(f => f.BasePath), cancellationToken).ConfigureAwait(false);
        progress?.Report("Indexing the headâ€¦");
        var (headIndex, headScope) = await IndexAsync(range.HeadSha, csharp.Select(f => f.Path), cancellationToken).ConfigureAwait(false);

        progress?.Report("Tracing the flowâ€¦");
        var projects = baseScope.Projects.Concat(headScope.Projects).Select(p => p.Name).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var coverage = new AnalysisCoverage(projects, headIndex.FileCount, other, 0, Array.Empty<string>());
        return await Task.Run(() => FlowSlicer.Build(range, baseIndex, headIndex, csharp, coverage, limits), cancellationToken).ConfigureAwait(false);
    }

    private async Task<(CSharpIndex Index, AnalysisScope Scope)> IndexAsync(string sha, IEnumerable<string> changed, CancellationToken cancellationToken)
    {
        var all = await _git.ListFilesAsync(sha, cancellationToken).ConfigureAwait(false);
        var csprojTexts = await _git.ReadFilesAsync(sha, all.Where(ProjectScope.IsProject).ToArray(), cancellationToken).ConfigureAwait(false);
        var scope = ProjectScope.Compute(all, ProjectScope.Projects(csprojTexts), changed);
        var key = SnapshotCache.KeyOf(_repoKey, sha, scope);

        if (_cache.TryGet(key) is { } cached) return (cached, scope);
        var sources = await _git.ReadFilesAsync(sha, scope.FileProjects.Keys.ToArray(), cancellationToken).ConfigureAwait(false);
        var index = await Task.Run(() => CSharpIndex.Build(sha, scope, sources, cancellationToken), cancellationToken).ConfigureAwait(false);
        _cache.Add(key, index);
        return (index, scope);
    }
}
