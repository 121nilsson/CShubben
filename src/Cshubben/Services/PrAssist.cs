using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Cshubben.Core.Features.Claude;
using Cshubben.Core.Features.GitHub;
using Cshubben.Core.Features.Review;
using Cshubben.Core.Model;
using Cshubben.Core.Shared;

namespace Cshubben.Services;

/// <summary>What "Ask Claude" on a pull request gets next to the diff: the context for the prompt and the backend of the lookup tools.</summary>
sealed record PrAssistSession(PrContextData Context, IPrToolBackend Backend);

/// <summary>Reads the extra context and gives the lookup tools their backend. Null when there is no GitHub connection or the pull request cannot be read.</summary>
interface IPrAssist
{
    Task<PrAssistSession?> OpenAsync(PullRequest pr, CancellationToken cancellationToken);
}

/// <summary>Demo and tests: no extra context, no tools.</summary>
sealed class NoPrAssist : IPrAssist
{
    public Task<PrAssistSession?> OpenAsync(PullRequest pr, CancellationToken cancellationToken) => Task.FromResult<PrAssistSession?>(null);
}

sealed record PrFilePatch(string Path, string Status, int Additions, int Deletions, string? Patch);

/// <summary>Reads from one repository and pull request on GitHub. Every failure gives null or empty, except cancellation.</summary>
sealed class PrGitHub
{
    private const int MaxFilePages = 5;
    private readonly GitHubRest _rest;
    private readonly string _baseUrl;
    private readonly int _number;
    private Task<IReadOnlyList<PrFilePatch>>? _files;

    public PrGitHub(GitHubRest rest, string owner, string name, int number)
    {
        _rest = rest;
        _baseUrl = GitHubRest.ApiBase + "/repos/" + owner + "/" + name;
        _number = number;
    }

    public string BaseUrl => _baseUrl;

    /// <summary>The changed files with their patches, read once.</summary>
    public Task<IReadOnlyList<PrFilePatch>> FilesAsync(CancellationToken ct) => _files ??= ReadFilesAsync(ct);

    private async Task<IReadOnlyList<PrFilePatch>> ReadFilesAsync(CancellationToken ct)
    {
        var result = new List<PrFilePatch>();
        for (var page = 1; page <= MaxFilePages; page++)
        {
            var json = await GetAsync(_baseUrl + "/pulls/" + _number.ToString(CultureInfo.InvariantCulture) + "/files?per_page=100&page=" + page.ToString(CultureInfo.InvariantCulture), ct).ConfigureAwait(false);
            if (json is not { ValueKind: JsonValueKind.Array } items) break;
            var count = 0;
            foreach (var f in items.EnumerateArray())
            {
                count++;
                result.Add(new PrFilePatch(
                    JsonRead.Str(f, "filename") ?? "", JsonRead.Str(f, "status") ?? "modified",
                    Count(f, "additions"), Count(f, "deletions"), JsonRead.Str(f, "patch")));
            }

            if (count < 100) break;
        }

        return result;
    }

    public async Task<RepoFile?> ReadFileAsync(string path, string sha, CancellationToken ct)
    {
        var json = await GetAsync(ContentsUrl(path, sha), ct).ConfigureAwait(false);
        if (json is not { ValueKind: JsonValueKind.Object } o || JsonRead.Str(o, "encoding") != "base64") return null;
        try
        {
            var raw = (JsonRead.Str(o, "content") ?? "").Replace("\n", "", StringComparison.Ordinal).Replace("\r", "", StringComparison.Ordinal);
            return new RepoFile(path, Encoding.UTF8.GetString(Convert.FromBase64String(raw)));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    public async Task<IReadOnlyList<RepoTreeEntry>?> ListAsync(string path, string sha, CancellationToken ct)
    {
        var json = await GetAsync(ContentsUrl(path, sha), ct).ConfigureAwait(false);
        if (json is not { ValueKind: JsonValueKind.Array } items) return null;
        return items.EnumerateArray()
            .Select(e => new RepoTreeEntry(JsonRead.Str(e, "name") ?? "", JsonRead.Str(e, "type") == "dir"))
            .Where(e => e.Name.Length > 0)
            .ToList();
    }

    public async Task<IReadOnlyList<string>> SearchAsync(string query, CancellationToken ct)
    {
        var repo = _baseUrl[(GitHubRest.ApiBase + "/repos/").Length..];
        var json = await GetAsync(GitHubRest.ApiBase + "/search/code?per_page=10&q=" + Uri.EscapeDataString(query + " repo:" + repo), ct).ConfigureAwait(false);
        if (json is not { ValueKind: JsonValueKind.Object } o || JsonRead.Arr(o, "items") is not { } items) return Array.Empty<string>();
        return items.EnumerateArray().Select(i => JsonRead.Str(i, "path")).Where(p => !string.IsNullOrEmpty(p)).Select(p => p!).ToList();
    }

    public Task<JsonElement?> GetAsync(string url, CancellationToken ct) => GetOptionalAsync(url, ct);

    private async Task<JsonElement?> GetOptionalAsync(string url, CancellationToken ct)
    {
        try
        {
            return (await _rest.GetAsync(url, null, ct).ConfigureAwait(false)).Json;
        }
        catch (GitHubApiException ex) when (!ex.IsRateLimited)
        {
            return null;
        }
    }

    private string ContentsUrl(string path, string sha)
    {
        var escaped = string.Join("/", path.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));
        return _baseUrl + "/contents" + (escaped.Length > 0 ? "/" + escaped : "") + "?ref=" + Uri.EscapeDataString(sha);
    }

    private static int Count(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : 0;
}

sealed class PrToolBackend : IPrToolBackend
{
    private readonly PrGitHub _github;

    public PrToolBackend(PrGitHub github, string repo, string headSha, string baseSha)
    {
        _github = github;
        Repo = repo;
        HeadSha = headSha;
        BaseSha = baseSha;
    }

    public string Repo { get; }

    public string HeadSha { get; }

    public string BaseSha { get; }

    public Task<RepoFile?> ReadFileAsync(string path, string sha, CancellationToken cancellationToken) => _github.ReadFileAsync(path, sha, cancellationToken);

    public Task<IReadOnlyList<RepoTreeEntry>?> ListFilesAsync(string path, string sha, CancellationToken cancellationToken) => _github.ListAsync(path, sha, cancellationToken);

    public async Task<string?> PatchAsync(string path, CancellationToken cancellationToken)
    {
        var files = await _github.FilesAsync(cancellationToken).ConfigureAwait(false);
        return files.FirstOrDefault(f => string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase))?.Patch;
    }

    public Task<IReadOnlyList<string>> SearchCodeAsync(string query, CancellationToken cancellationToken) => _github.SearchAsync(query, cancellationToken);
}

/// <summary>
/// Collects the context of a pull request from GitHub (review threads, commits, changed files, checks that did not pass, issues the
/// description links, the repository's own rules) and the backend for the lookup tools. Reads only. Repository rules are read from
/// the base commit, not from the head: a pull request can change CLAUDE.md, and its author must not be able to steer the review that way.
/// </summary>
sealed class RealPrAssist(AppServices services) : IPrAssist
{
    private static readonly string[] RuleFiles = { "CLAUDE.md", "AGENTS.md", "CONTRIBUTING.md" };
    private static readonly string[] FailedConclusions = { "failure", "timed_out", "action_required", "startup_failure" };
    private const int MaxRuleDocs = 2;
    private const int MaxFailedRuns = 5;

    public async Task<PrAssistSession?> OpenAsync(PullRequest pr, CancellationToken cancellationToken)
    {
        if (services.GitHub is not { } hub || !GitHubNames.TrySplitRepo(pr.Repo, out var owner, out var name)) return null;

        var github = new PrGitHub(hub.Rest, owner, name, pr.Number);
        var review = new GitHubReviewData(hub.Rest, hub.GraphQl, hub.Writer) { DryRun = true };
        var target = new ReviewTarget(pr.Id, pr.Repo, pr.Number, pr.Url, pr.Title);

        ReviewContext head;
        try
        {
            head = await review.GetContextAsync(target, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is GitHubException or HttpRequestException or ArgumentException)
        {
            return null;
        }

        if (!GitHubNames.IsCommitSha(head.HeadSha) || !GitHubNames.IsCommitSha(head.BaseSha)) return null;

        var gaps = new List<string>();
        var threadsTask = Safe(async () => (IReadOnlyList<PrThreadInfo>)(await review.GetThreadsAsync(target, cancellationToken).ConfigureAwait(false))
            .Select(t => new PrThreadInfo(
                t.Path, t.Line, t.IsResolved, t.IsOutdated,
                t.Comments.Select(c => new ThreadComment(c.Author, c.Body, t.Path, c.CreatedAt)).ToList()))
            .ToList(), Array.Empty<PrThreadInfo>(), gaps, "review threads");
        var filesTask = Safe(async () => (IReadOnlyList<PrFileChange>)(await github.FilesAsync(cancellationToken).ConfigureAwait(false))
            .Select(f => new PrFileChange(f.Path, f.Status, f.Additions, f.Deletions)).ToList(), Array.Empty<PrFileChange>(), gaps, "changed files");
        var checksTask = Safe(() => FailedChecksAsync(github, head.HeadSha, cancellationToken), Array.Empty<PrCheckFailure>(), gaps, "checks");
        var linkedTask = Safe(() => LinkedAsync(github, pr, head.Description, cancellationToken), Array.Empty<PrLinkedItem>(), gaps, "linked issues");
        var rulesTask = Safe(() => RulesAsync(github, head.BaseSha, cancellationToken), Array.Empty<PrRuleDoc>(), gaps, "repository rules");
        await Task.WhenAll(threadsTask, filesTask, checksTask, linkedTask, rulesTask).ConfigureAwait(false);

        var commits = head.Commits.Select(c => new PrCommitLine(c.Sha, c.Headline, c.Author)).ToList();
        string[] gapList;
        lock (gaps) gapList = gaps.OrderBy(g => g, StringComparer.Ordinal).ToArray();

        var context = new PrContextData(
            head.HeadSha, head.BaseSha, await filesTask.ConfigureAwait(false), commits, await threadsTask.ConfigureAwait(false),
            await checksTask.ConfigureAwait(false), await linkedTask.ConfigureAwait(false), await rulesTask.ConfigureAwait(false), gapList);
        return new PrAssistSession(context, new PrToolBackend(github, pr.Repo, head.HeadSha, head.BaseSha));
    }

    private static async Task<T> Safe<T>(Func<Task<T>> read, T fallback, List<string> gaps, string what)
    {
        try
        {
            return await read().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is GitHubException or HttpRequestException or ArgumentException or JsonException)
        {
            lock (gaps) gaps.Add(what);
            return fallback;
        }
    }

    private static async Task<IReadOnlyList<PrCheckFailure>> FailedChecksAsync(PrGitHub github, string sha, CancellationToken ct)
    {
        var json = await github.GetAsync(github.BaseUrl + "/commits/" + sha + "/check-runs?per_page=100", ct).ConfigureAwait(false);
        if (json is not { ValueKind: JsonValueKind.Object } o || JsonRead.Arr(o, "check_runs") is not { } runs) return Array.Empty<PrCheckFailure>();

        var failed = runs.EnumerateArray()
            .Where(r => FailedConclusions.Contains(JsonRead.Str(r, "conclusion") ?? "", StringComparer.Ordinal))
            .Take(MaxFailedRuns)
            .ToList();

        var tasks = failed.Select(async run =>
        {
            var output = JsonRead.Obj(run, "output");
            var title = output is { } out1 ? JsonRead.Str(out1, "title") : null;
            var summary = output is { } out2 ? JsonRead.Str(out2, "summary") : null;
            var text = string.Join("\n", new[] { title, summary }.Where(t => !string.IsNullOrWhiteSpace(t)));
            if (text.Length > 800) text = text[..800] + "…";

            var annotations = new List<string>();
            if (run.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.Number && idElement.TryGetInt64(out var id))
            {
                var found = await github.GetAsync(github.BaseUrl + "/check-runs/" + id.ToString(CultureInfo.InvariantCulture) + "/annotations?per_page=20", ct).ConfigureAwait(false);
                if (found is { ValueKind: JsonValueKind.Array } list)
                {
                    foreach (var a in list.EnumerateArray())
                    {
                        var line = a.TryGetProperty("start_line", out var l) && l.ValueKind == JsonValueKind.Number ? ":" + l.GetInt32().ToString(CultureInfo.InvariantCulture) : "";
                        annotations.Add((JsonRead.Str(a, "annotation_level") ?? "notice") + " " + (JsonRead.Str(a, "path") ?? "") + line + " " + (JsonRead.Str(a, "message") ?? ""));
                    }
                }
            }

            return new PrCheckFailure(JsonRead.Str(run, "name") ?? "check", JsonRead.Str(run, "conclusion") ?? "failure", text, annotations);
        }).ToList();

        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    /// <summary>Issues of the same repository that the description refers to (a link to another repository is not followed).</summary>
    private static async Task<IReadOnlyList<PrLinkedItem>> LinkedAsync(PrGitHub github, PullRequest pr, string description, CancellationToken ct)
    {
        var result = new List<PrLinkedItem>();
        foreach (var issue in PrLinks.Find(string.IsNullOrWhiteSpace(description) ? pr.Description : description, pr.Repo, pr.Number)
                     .Where(i => string.Equals(i.Repo, pr.Repo, StringComparison.OrdinalIgnoreCase)))
        {
            var json = await github.GetAsync(github.BaseUrl + "/issues/" + issue.Number.ToString(CultureInfo.InvariantCulture), ct).ConfigureAwait(false);
            if (json is not { ValueKind: JsonValueKind.Object } o || o.TryGetProperty("pull_request", out _)) continue;
            result.Add(new PrLinkedItem(issue.Label, JsonRead.Str(o, "title") ?? "", JsonRead.Str(o, "body") ?? ""));
        }

        return result;
    }

    private static async Task<IReadOnlyList<PrRuleDoc>> RulesAsync(PrGitHub github, string baseSha, CancellationToken ct)
    {
        var result = new List<PrRuleDoc>();
        foreach (var file in RuleFiles)
        {
            if (result.Count >= MaxRuleDocs) break;
            var found = await github.ReadFileAsync(file, baseSha, ct).ConfigureAwait(false);
            if (found is not null && !string.IsNullOrWhiteSpace(found.Text)) result.Add(new PrRuleDoc(file, found.Text));
        }

        return result;
    }
}
