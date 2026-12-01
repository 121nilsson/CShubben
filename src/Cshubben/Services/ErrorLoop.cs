using System.Collections.Concurrent;
using Cshubben.Core.Features.Errors;
using Cshubben.Core.Features.GitHub;
using Cshubben.Core.Features.Linear;
using Cshubben.Core.Features.Settings;
using Cshubben.Ui.Assist;

namespace Cshubben.Services;

/// <summary>
/// Closes the loop from an error to the code and the tracker: the commits that probably caused it (GitHub) and the Linear issue that
/// was made for it. App-layer code because it joins the Errors, GitHub and Linear features. Never throws: each part is a bonus.
/// </summary>
static class ErrorLoop
{
    private static readonly TimeSpan IssueTtl = TimeSpan.FromMinutes(2);
    private static readonly ConcurrentDictionary<string, Task<SuspectReport?>> Suspects = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, (DateTimeOffset At, IReadOnlyDictionary<string, KnownIssue> Issues)> Issues = new(StringComparer.Ordinal);

    /// <summary>
    /// The commits of the deployment running at <paramref name="at"/>, ranked against the stack trace of <paramref name="group"/>. Null when
    /// the group has no stack trace, the application is not bound, no deployment is known before <paramref name="at"/> or GitHub cannot be read.
    /// Kept for the session per deployment and stack, so the panel and Claude's analysis share one read.
    /// </summary>
    public static Task<SuspectReport?> SuspectsAsync(
        AppServices services, ErrorsSettings settings, string app, ErrorGroup group, DateTimeOffset at, IReadOnlyList<DeployedVersion> deploys, bool demo)
    {
        if (demo) return Task.FromResult(DemoErrorSource.SuspectsFor(app, group, DateTimeOffset.UtcNow));

        var frames = ErrorFingerprints.Frames(group.Samples is { Count: > 0 } s ? s[0].Message : null);
        var repo = RepoBindings.RepoForNamespace(settings, group.Method) ?? RepoBindings.RepoFor(settings, app);
        if (frames.Count == 0 || repo is null || services.GitHub is not { } hub) return Task.FromResult<SuspectReport?>(null);

        var stack = string.Join(";", frames.Select(f => f.File + ":" + f.Line));
        string key;
        Func<Task<SuspectReport?>> load;
        if (SuspectCommits.Range(deploys, at) is { } range)
        {
            key = repo + "|" + (range.From?.Sha ?? "") + "|" + range.To.Sha + "|" + stack;
            load = () => LoadSuspectsAsync(hub.Rest, repo, range.From, range.To, frames);
        }
        else
        {
            // No deployment known before the error: the default branch's recent changes to the files of the stack.
            key = repo + "|history|" + at.ToUnixTimeSeconds() / 3600 + "|" + stack;
            load = () => LoadHistorySuspectsAsync(hub.Rest, repo, at, frames);
        }

        var task = Suspects.GetOrAdd(key, _ => load());

        // A failed read is not kept, so the next look tries again.
        _ = task.ContinueWith(t => { if (!t.IsCompletedSuccessfully || t.Result is null) Suspects.TryRemove(key, out _); }, TaskScheduler.Default);
        return task;
    }

    private static async Task<SuspectReport?> LoadSuspectsAsync(GitHubRest rest, string repo, DeployedVersion? from, DeployedVersion to, IReadOnlyList<CodeFrame> frames)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var (owner, name) = GitHubNames.SplitRepo(repo);
            var baseUrl = GitHubRest.ApiBase + "/repos/" + owner + "/" + name;

            IReadOnlyList<RangeCommit> listed;
            if (from is not null)
            {
                var compare = await rest.GetAsync(baseUrl + "/compare/" + from.Sha + "..." + to.Sha + "?per_page=100", null, timeout.Token).ConfigureAwait(false);
                listed = SuspectCommits.ParseCompare(compare.Json);
            }
            else
            {
                listed = new[] { new RangeCommit(to.Sha, "", "", null, Array.Empty<CompareFile>(), null) };
            }

            // Newest first: the deployment's own commits matter most, and only the newest MaxCommits are read one by one.
            var picked = listed.Reverse().Take(SuspectCommits.MaxCommits).ToList();
            var details = await Task.WhenAll(picked.Select(async c =>
            {
                try
                {
                    var answer = await rest.GetAsync(baseUrl + "/commits/" + c.Sha, null, timeout.Token).ConfigureAwait(false);
                    return SuspectCommits.ParseCommit(answer.Json) ?? c;
                }
                catch (GitHubApiException ex) when (!ex.IsRateLimited)
                {
                    return c;
                }
            })).ConfigureAwait(false);

            // Back to oldest first, the order Rank expects.
            var commits = details.Reverse().ToList();
            return new SuspectReport(from, to, SuspectCommits.Rank(commits, frames), listed.Count, frames);
        }
        catch (Exception)
        {
            // Not readable (rate limit, timeout, a repository that moved): the page and the analysis carry on without suspects.
            return null;
        }
    }

    private static async Task<SuspectReport?> LoadHistorySuspectsAsync(GitHubRest rest, string repo, DateTimeOffset at, IReadOnlyList<CodeFrame> frames)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var (owner, name) = GitHubNames.SplitRepo(repo);
            var baseUrl = GitHubRest.ApiBase + "/repos/" + owner + "/" + name;
            var since = Iso(at - SuspectCommits.HistoryReach);
            var until = Iso(at);

            var lists = await Task.WhenAll(SuspectCommits.HistoryPaths(frames).Select(async path =>
            {
                try
                {
                    var answer = await rest.GetAsync(baseUrl + "/commits?per_page=10&path=" + Uri.EscapeDataString(path) + "&since=" + since + "&until=" + until, null, timeout.Token).ConfigureAwait(false);
                    return SuspectCommits.ParseCommitList(answer.Json);
                }
                catch (GitHubApiException ex) when (!ex.IsRateLimited)
                {
                    return (IReadOnlyList<RangeCommit>)Array.Empty<RangeCommit>();
                }
            })).ConfigureAwait(false);

            var listed = lists.SelectMany(l => l)
                .GroupBy(c => c.Sha, StringComparer.OrdinalIgnoreCase).Select(g => g.First())
                .OrderByDescending(c => c.At ?? DateTimeOffset.MinValue)
                .Take(SuspectCommits.MaxCommits)
                .ToList();
            var details = await Task.WhenAll(listed.Select(async c =>
            {
                try
                {
                    var answer = await rest.GetAsync(baseUrl + "/commits/" + c.Sha, null, timeout.Token).ConfigureAwait(false);
                    return SuspectCommits.ParseCommit(answer.Json) ?? c;
                }
                catch (GitHubApiException ex) when (!ex.IsRateLimited)
                {
                    return c;
                }
            })).ConfigureAwait(false);

            // Oldest first, the order Rank expects (ties go to the newer commit).
            var commits = details.OrderBy(c => c.At ?? DateTimeOffset.MinValue).ToList();
            return new SuspectReport(null, null, SuspectCommits.Rank(commits, frames), listed.Count, frames);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string Iso(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// The newest commit of the default branch (or of <paramref name="branch"/>), for reading code when no deployment is known.
    /// Null when GitHub cannot be read.
    /// </summary>
    public static async Task<string?> LatestCommitAsync(AppServices services, string repo, string? branch, CancellationToken cancellationToken)
    {
        if (services.GitHub is not { } hub) return null;
        try
        {
            var (owner, name) = GitHubNames.SplitRepo(repo);
            var baseUrl = GitHubRest.ApiBase + "/repos/" + owner + "/" + name;
            if (string.IsNullOrWhiteSpace(branch))
                branch = Cshubben.Core.Features.Pipeline.PipelineJson.DefaultBranchOf((await hub.Rest.GetAsync(baseUrl, null, cancellationToken).ConfigureAwait(false)).Json) ?? "main";
            var head = (await hub.Rest.GetAsync(baseUrl + "/commits/" + Uri.EscapeDataString(branch), null, cancellationToken).ConfigureAwait(false)).Json;
            var sha = head is { ValueKind: System.Text.Json.JsonValueKind.Object } json ? Cshubben.Core.Shared.JsonRead.Str(json, "sha") : null;
            return CodeWorktree.IsCommit(sha) ? sha : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// The Linear issue of each group of an application, by group key (one query for all groups). Empty when Linear is not connected or
    /// cannot be read. Kept for <see cref="IssueTtl"/>.
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, KnownIssue>> KnownIssuesAsync(string app, IReadOnlyList<ErrorGroup> groups, CancellationToken cancellationToken)
    {
        var empty = (IReadOnlyDictionary<string, KnownIssue>)new Dictionary<string, KnownIssue>();
        var linear = IntegrationServices.Linear;
        if (!linear.IsConnected || groups.Count == 0) return empty;

        var markers = groups.Take(ErrorIssueMarker.MaxLookup).Select(g => ErrorIssueMarker.For(app, g.Key)).ToList();
        var key = app + "|" + string.Join(",", markers);
        if (Issues.TryGetValue(key, out var cached) && DateTimeOffset.UtcNow - cached.At < IssueTtl) return cached.Issues;

        try
        {
            var found = await linear.FindIssuesContainingAsync(markers, cancellationToken).ConfigureAwait(false);
            var matched = ErrorIssueMarker.Match(app, groups, found.Select(ToKnown));
            Issues[key] = (DateTimeOffset.UtcNow, matched);
            return matched;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return empty;
        }
    }

    /// <summary>Forgets the issues of an application, after one was made from the page.</summary>
    public static void ForgetIssues(string app)
    {
        foreach (var key in Issues.Keys.Where(k => k.StartsWith(app + "|", StringComparison.Ordinal)).ToList()) Issues.TryRemove(key, out _);
    }

    public static KnownIssue ToKnown(LinearIssue issue) =>
        new(issue.Identifier, issue.Title, issue.StateName, issue.IsDone, issue.Url, issue.Description, issue.UpdatedAt);
}
