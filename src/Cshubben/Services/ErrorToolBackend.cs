using System.Text;
using System.Text.Json;
using Cshubben.Core.Features.Errors;
using Cshubben.Core.Features.GitHub;
using Cshubben.Core.Features.Pipeline;
using Cshubben.Core.Shared;

namespace Cshubben.Services;

/// <summary>
/// What the lookup tools of <see cref="ErrorToolSet"/> read from: the configured log source and GitHub (reads only). It is
/// app-layer code because it joins the Errors and GitHub features. Every failure to read gives null or empty, never an exception
/// that would reach Claude as a stack trace; rate limits are the exception and surface as a short message from the tool set.
/// </summary>
sealed class ErrorToolBackend : IErrorToolBackend
{
    private readonly IErrorSource _source;
    private readonly GitHubRest? _rest;

    public ErrorToolBackend(
        IErrorSource source, GitHubRest? rest, string app, IReadOnlyList<string> apps, DateTimeOffset at,
        string? repo, IReadOnlyList<string> repos, string? deployedSha, string defaultBranch, string? operationId = null)
    {
        OperationId = operationId;
        ArgumentNullException.ThrowIfNull(source);
        _source = source;
        _rest = rest;
        App = app;
        Apps = apps;
        At = at;
        Repo = repo;
        Repos = repos;
        DeployedSha = deployedSha;
        DefaultBranch = defaultBranch;
    }

    public string App { get; }

    public IReadOnlyList<string> Apps { get; }

    public DateTimeOffset At { get; }

    public string? Repo { get; }

    public IReadOnlyList<string> Repos { get; }

    public string? DeployedSha { get; }

    public string DefaultBranch { get; }

    public string? OperationId { get; }

    public Task<OperationTrace?> OperationAsync(string operationId, DateTimeOffset around, CancellationToken cancellationToken) =>
        _source.LoadOperationAsync(operationId, around, cancellationToken);

    public Task<IReadOnlyList<LogEntry>> LogLinesAsync(
        string app, string? pod, DateTimeOffset from, DateTimeOffset to, int limit, CancellationToken cancellationToken) =>
        _source.LoadAroundAsync(app, pod ?? "", from, to, limit, cancellationToken);

    public Task<PerformanceReport> SlowCallsAsync(string app, CancellationToken cancellationToken) =>
        _source.LoadPerformanceAsync(app, cancellationToken);

    public async Task<RepoFile?> ReadFileAsync(string repo, string path, string reference, CancellationToken cancellationToken)
    {
        // Build paths lose their leading "src/" in the logs, so the path as given is tried first, then with src/.
        foreach (var candidate in new[] { path, "src/" + path })
        {
            var answer = await GetAsync(ContentsUrl(repo, candidate, reference), cancellationToken).ConfigureAwait(false);
            if (answer is not { ValueKind: JsonValueKind.Object } json || JsonRead.Str(json, "encoding") != "base64") continue;
            try
            {
                var raw = (JsonRead.Str(json, "content") ?? "").Replace("\n", "", StringComparison.Ordinal).Replace("\r", "", StringComparison.Ordinal);
                return new RepoFile(candidate, Encoding.UTF8.GetString(Convert.FromBase64String(raw)));
            }
            catch (FormatException)
            {
                // Try the next candidate.
            }
        }

        return null;
    }

    public async Task<IReadOnlyList<RepoTreeEntry>?> ListFilesAsync(string repo, string path, string reference, CancellationToken cancellationToken)
    {
        var answer = await GetAsync(ContentsUrl(repo, path, reference), cancellationToken).ConfigureAwait(false);
        if (answer is not { ValueKind: JsonValueKind.Array } items) return null;
        return items.EnumerateArray()
            .Select(e => new RepoTreeEntry(JsonRead.Str(e, "name") ?? "", JsonRead.Str(e, "type") == "dir"))
            .Where(e => e.Name.Length > 0)
            .ToList();
    }

    public async Task<RepoCompare?> CompareAsync(string repo, string baseRef, string headRef, CancellationToken cancellationToken)
    {
        var answer = await GetAsync(
            RepoUrl(repo) + "/compare/" + Uri.EscapeDataString(baseRef) + "..." + Uri.EscapeDataString(headRef) + "?per_page=100", cancellationToken).ConfigureAwait(false);
        if (answer is not { ValueKind: JsonValueKind.Object } json) return null;

        var commits = new List<string>();
        if (JsonRead.Arr(json, "commits") is { } commitArray)
        {
            foreach (var c in commitArray.EnumerateArray())
            {
                var sha = (JsonRead.Str(c, "sha") ?? "").PadRight(7)[..7];
                var message = (JsonRead.Str(JsonRead.Obj(c, "commit") ?? default, "message") ?? "").Replace("\r", "", StringComparison.Ordinal).Split('\n')[0].Trim();
                commits.Add(sha + " " + message);
            }
        }

        var files = new List<CompareFile>();
        if (JsonRead.Arr(json, "files") is { } fileArray)
        {
            foreach (var f in fileArray.EnumerateArray())
            {
                files.Add(new CompareFile(
                    JsonRead.Str(f, "filename") ?? "",
                    JsonRead.Str(f, "status") ?? "modified",
                    Count(f, "additions"),
                    Count(f, "deletions"),
                    JsonRead.Str(f, "patch")));
            }
        }

        return new RepoCompare(baseRef, headRef, PipelineJson.AheadBy(json) ?? commits.Count, commits, files);
    }

    public async Task<IReadOnlyList<string>> SearchCodeAsync(string repo, string query, CancellationToken cancellationToken)
    {
        var url = GitHubRest.ApiBase + "/search/code?per_page=10&q=" + Uri.EscapeDataString(query + " repo:" + repo);
        var answer = await GetAsync(url, cancellationToken).ConfigureAwait(false);
        if (answer is not { ValueKind: JsonValueKind.Object } json || JsonRead.Arr(json, "items") is not { } items) return Array.Empty<string>();
        return items.EnumerateArray().Select(i => JsonRead.Str(i, "path")).Where(p => !string.IsNullOrEmpty(p)).Select(p => p!).ToList();
    }

    private static string RepoUrl(string repo)
    {
        var (owner, name) = GitHubNames.SplitRepo(repo);
        return GitHubRest.ApiBase + "/repos/" + owner + "/" + name;
    }

    private static string ContentsUrl(string repo, string path, string reference)
    {
        var escaped = string.Join("/", path.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));
        return RepoUrl(repo) + "/contents" + (escaped.Length > 0 ? "/" + escaped : "") + "?ref=" + Uri.EscapeDataString(reference);
    }

    private async Task<JsonElement?> GetAsync(string url, CancellationToken ct)
    {
        if (_rest is null) return null;
        try
        {
            return (await _rest.GetAsync(url, null, ct).ConfigureAwait(false)).Json;
        }
        catch (GitHubApiException ex) when (!ex.IsRateLimited)
        {
            return null;
        }
    }

    private static int Count(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : 0;
}
