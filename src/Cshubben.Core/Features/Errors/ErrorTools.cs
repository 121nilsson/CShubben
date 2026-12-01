using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cshubben.Core.Shared;
using static Cshubben.Core.Shared.ToolArgs;

namespace Cshubben.Core.Features.Errors;

/// <summary>One changed file in a comparison. <paramref name="Patch"/> is null for binary or very large files.</summary>
public sealed record CompareFile(string Path, string Status, int Additions, int Deletions, string? Patch);

/// <summary>What changed between two commits.</summary>
public sealed record RepoCompare(string BaseRef, string HeadRef, int AheadBy, IReadOnlyList<string> Commits, IReadOnlyList<CompareFile> Files);

/// <summary>
/// What the lookup tools read from. The app implements it with the log source and GitHub; the tests with plain data.
/// Only applications and repositories that are bound in the settings may be asked for.
/// </summary>
public interface IErrorToolBackend
{
    /// <summary>The application that is being analysed.</summary>
    string App { get; }

    /// <summary>Every application that may be looked at (the bound ones).</summary>
    IReadOnlyList<string> Apps { get; }

    /// <summary>The moment of the error that is being analysed.</summary>
    DateTimeOffset At { get; }

    /// <summary>The repository of the application, or null when none is bound.</summary>
    string? Repo { get; }

    /// <summary>Every repository that may be read (the bound ones).</summary>
    IReadOnlyList<string> Repos { get; }

    /// <summary>The commit that was deployed when the error appeared, when it is known.</summary>
    string? DeployedSha { get; }

    string DefaultBranch { get; }

    Task<IReadOnlyList<LogEntry>> LogLinesAsync(string app, string? pod, DateTimeOffset from, DateTimeOffset to, int limit, CancellationToken cancellationToken);

    /// <summary>Slow queries and calls, slow endpoints and repeated calls of an application over the last 24 hours.</summary>
    Task<PerformanceReport> SlowCallsAsync(string app, CancellationToken cancellationToken) =>
        Task.FromResult(PerformanceReport.NotSupported);

    /// <summary>The operation (request) of the error that is being analysed, when the log source records one.</summary>
    string? OperationId => null;

    /// <summary>Everything recorded for one operation near a moment; null when the log source cannot follow operations.</summary>
    Task<OperationTrace?> OperationAsync(string operationId, DateTimeOffset around, CancellationToken cancellationToken) =>
        Task.FromResult<OperationTrace?>(null);

    /// <summary>The file at the commit or branch; null when it is not there or cannot be read.</summary>
    Task<RepoFile?> ReadFileAsync(string repo, string path, string reference, CancellationToken cancellationToken);

    /// <summary>The entries of a folder; null when it is not there or cannot be read.</summary>
    Task<IReadOnlyList<RepoTreeEntry>?> ListFilesAsync(string repo, string path, string reference, CancellationToken cancellationToken);

    /// <summary>The comparison of two commits; null when it cannot be made.</summary>
    Task<RepoCompare?> CompareAsync(string repo, string baseRef, string headRef, CancellationToken cancellationToken);

    /// <summary>Paths of files in the repository that match a search, best first.</summary>
    Task<IReadOnlyList<string>> SearchCodeAsync(string repo, string query, CancellationToken cancellationToken);
}

/// <summary>
/// The lookups Claude may make while it analyses an error: what an application logged around a moment (also other bound
/// applications), a file at a commit, what changed between two commits, and where a name is used. Reads only, and only the
/// repositories and applications bound in the settings. Every answer is cut, log text is redacted, and the number of lookups is
/// limited, so a run cannot read without bounds. Pure apart from the backend, so every rule is tested.
/// </summary>
public sealed class ErrorToolSet : IMcpToolSet
{
    public const string ServerName = "cshubben";

    /// <summary>The most lookups in one analysis.</summary>
    public const int MaxCalls = 12;

    /// <summary>The most characters of one answer.</summary>
    public const int MaxResultChars = 12_000;

    /// <summary>The most characters of all answers together.</summary>
    public const int MaxTotalChars = 60_000;

    private const int MaxPatchChars = 8_000;
    private const int MaxCommits = 30;
    private const int MaxFiles = 60;
    private const int MaxEntries = 200;
    private const int FullLineChars = 1_500;

    private static readonly Regex RefPattern = new(@"^[A-Za-z0-9._/\-]{1,100}$", RegexOptions.CultureInvariant);

    private readonly IErrorToolBackend _backend;
    private readonly ToolLedger _ledger = new(MaxCalls, MaxResultChars, MaxTotalChars);

    public ErrorToolSet(IErrorToolBackend backend)
    {
        ArgumentNullException.ThrowIfNull(backend);
        _backend = backend;
    }

    /// <summary>The lookups made so far, in order.</summary>
    public IReadOnlyList<ToolCallRecord> Calls => _ledger.Calls;

    IReadOnlyList<ToolDefinition> IMcpToolSet.Tools => Definitions;

    public static IReadOnlyList<ToolDefinition> Definitions { get; } = new[]
    {
        new ToolDefinition(
            "get_log_lines",
            "Log lines that an application wrote around a moment, of every level, oldest first. Use it to see what happened just before or after an error, "
            + "on one pod or on the whole application, or to look at another bound application that the failing one calls. "
            + "Times are UTC in ISO 8601.",
            """
            {"type":"object","properties":{
              "app":{"type":"string","description":"The application (default: the one being analysed). Only bound applications can be read."},
              "pod":{"type":"string","description":"Only this pod. Leave out for the whole application."},
              "around":{"type":"string","description":"ISO 8601 UTC time to look around (default: the time of the error)."},
              "before_seconds":{"type":"integer","description":"How far before, default 90, at most 900."},
              "after_seconds":{"type":"integer","description":"How far after, default 30, at most 300."},
              "level":{"type":"string","enum":["all","error"],"description":"all (default) or only errors."},
              "contains":{"type":"string","description":"Only lines that contain this text (case-insensitive)."},
              "detail":{"type":"string","enum":["short","full"],"description":"short (default): first line of each. full: up to 1500 characters including stack traces."},
              "limit":{"type":"integer","description":"At most this many lines, default 60, at most 100."}}}
            """),
        new ToolDefinition(
            "get_slow_queries",
            "Where an application spends its time over the last 24 hours, from Application Insights: slow or heavy database queries and other calls "
            + "(normalised text, count, p50/p95, total time), endpoints with a slow tail, and calls repeated many times inside one request "
            + "(a query in a loop, N+1). Use it to find what to optimise, then read the code with search_code and get_file.",
            """
            {"type":"object","properties":{
              "app":{"type":"string","description":"The application (default: the one being analysed). Only bound applications can be read."},
              "section":{"type":"string","enum":["all","queries","requests","repeats","slower"],"description":"all (default), queries (slow calls), requests (slow endpoints), repeats (calls repeated within one request) or slower (calls and endpoints slower than a week ago)."},
              "limit":{"type":"integer","description":"At most this many rows per list, default 10, at most 15."}}}
            """),
        new ToolDefinition(
            "get_operation",
            "Everything Application Insights recorded for one request (operation), oldest first: the request, the calls it made (database, HTTP, queues) "
            + "with durations and results, exceptions and log lines, in every bound application it passed through. Use it to see what the failing request "
            + "did before it failed and which call went wrong. Default: the request of the error being analysed.",
            """
            {"type":"object","properties":{
              "operation_id":{"type":"string","description":"The operation id (default: the one of the error being analysed)."},
              "around":{"type":"string","description":"ISO 8601 UTC time near the request (default: the time of the error)."}}}
            """),
        new ToolDefinition(
            "get_file",
            "A source file with line numbers, at the deployed commit, the default branch or another commit. Stack traces often lack the leading src/ folder; try both, or use list_files.",
            """
            {"type":"object","properties":{
              "path":{"type":"string","description":"Path inside the repository."},
              "ref":{"type":"string","description":"deployed (default when known), default, or a commit or branch."},
              "repo":{"type":"string","description":"owner/name (default: the repository of the application). Only bound repositories can be read."},
              "start_line":{"type":"integer","description":"First line, default 1."},
              "end_line":{"type":"integer","description":"Last line, default start_line + 199, at most 400 lines at a time."}},
             "required":["path"]}
            """),
        new ToolDefinition(
            "list_files",
            "The files and folders in one folder of the repository, to find the right path.",
            """
            {"type":"object","properties":{
              "path":{"type":"string","description":"Folder path, empty for the root."},
              "ref":{"type":"string","description":"deployed (default when known), default, or a commit or branch."},
              "repo":{"type":"string","description":"owner/name (default: the repository of the application)."}}}
            """),
        new ToolDefinition(
            "get_diff",
            "What changed between two commits: the commits, the changed files and, when path is given, the patch of that file. "
            + "By default from the deployed commit to the default branch.",
            """
            {"type":"object","properties":{
              "base":{"type":"string","description":"Older commit or branch (default: the deployed commit)."},
              "head":{"type":"string","description":"Newer commit or branch (default: the default branch)."},
              "path":{"type":"string","description":"Also show the patch of this file."},
              "repo":{"type":"string","description":"owner/name (default: the repository of the application)."}}}
            """),
        new ToolDefinition(
            "search_code",
            "Paths of files in the repository that match a word or name, for example to find where a method is called. Search qualifiers are not supported.",
            """
            {"type":"object","properties":{
              "query":{"type":"string","description":"A word or name, at most 100 characters."},
              "repo":{"type":"string","description":"owner/name (default: the repository of the application)."}},
             "required":["query"]}
            """),
    };

    /// <summary>The tool names as Claude Code knows them ("mcp__server__tool"), for its allow list.</summary>
    public static IReadOnlyList<string> QualifiedNames { get; } =
        Definitions.Select(d => "mcp__" + ServerName + "__" + d.Name).ToList();

    public async Task<ToolResult> CallAsync(string name, JsonElement arguments, CancellationToken cancellationToken)
    {
        if (_ledger.Refusal() is { } refused) return _ledger.Record(name, name, new ToolResult(refused, true));

        ToolResult result;
        var summary = name;
        try
        {
            (result, summary) = name switch
            {
                "get_log_lines" => await LogLinesAsync(arguments, cancellationToken).ConfigureAwait(false),
                "get_slow_queries" => await SlowQueriesAsync(arguments, cancellationToken).ConfigureAwait(false),
                "get_operation" => await OperationAsync(arguments, cancellationToken).ConfigureAwait(false),
                "get_file" => await FileAsync(arguments, cancellationToken).ConfigureAwait(false),
                "list_files" => await ListAsync(arguments, cancellationToken).ConfigureAwait(false),
                "get_diff" => await DiffAsync(arguments, cancellationToken).ConfigureAwait(false),
                "search_code" => await SearchAsync(arguments, cancellationToken).ConfigureAwait(false),
                _ => (new ToolResult("Unknown tool: " + name, true), name),
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            result = new ToolResult("The lookup failed: " + Cut(LogRedactor.Redact(ex.Message), 300) + " Carry on without it and say what that leaves open.", true);
        }

        return _ledger.Record(name, summary, result);
    }

    // ---- get_log_lines ----

    private async Task<(ToolResult, string)> LogLinesAsync(JsonElement args, CancellationToken ct)
    {
        var app = Str(args, "app") ?? _backend.App;
        var allowed = _backend.Apps.FirstOrDefault(a => string.Equals(a, app, StringComparison.OrdinalIgnoreCase));
        if (allowed is null)
        {
            return (Fail("Unknown application '" + Cut(app, 80) + "'. Applications that can be read: " + string.Join(", ", _backend.Apps) + "."), "get_log_lines");
        }

        var around = _backend.At;
        if (Str(args, "around") is { } text)
        {
            if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out around))
                return (Fail("'around' must be an ISO 8601 time such as 2026-11-29T19:55:00Z."), "get_log_lines");
        }

        var before = TimeSpan.FromSeconds(Int(args, "before_seconds", 90, 0, 900));
        var after = TimeSpan.FromSeconds(Int(args, "after_seconds", 30, 0, 300));
        var limit = Int(args, "limit", 60, 1, 100);
        var pod = Str(args, "pod");
        var errorsOnly = string.Equals(Str(args, "level"), "error", StringComparison.OrdinalIgnoreCase);
        var contains = Str(args, "contains");
        var full = string.Equals(Str(args, "detail"), "full", StringComparison.OrdinalIgnoreCase);

        var from = around - before;
        var to = around + after;
        var read = await _backend.LogLinesAsync(allowed, pod, from, to, LogContextWindow.FetchLimit, ct).ConfigureAwait(false);

        IEnumerable<LogEntry> lines = read;
        if (errorsOnly) lines = lines.Where(l => IsError(l.Level));
        if (!string.IsNullOrEmpty(contains)) lines = lines.Where(l => l.Message.Contains(contains, StringComparison.OrdinalIgnoreCase));
        var kept = LogContextWindow.Select(lines.ToList(), around, limit);

        var summary = "get_log_lines " + allowed + (string.IsNullOrEmpty(pod) ? "" : " " + pod) + " around " + Hm(around);
        var head = new StringBuilder("Log lines of ").Append(allowed);
        if (!string.IsNullOrEmpty(pod)) head.Append(", pod ").Append(Cut(pod, 80));
        head.Append(", ").Append(Utc(from)).Append(" to ").Append(Utc(to)).Append(" (UTC)");

        if (kept.Count == 0)
        {
            return (new ToolResult(head + ": no log lines found, or the log source cannot read them.", false), summary);
        }

        head.Append(": ").Append(kept.Count.ToString(CultureInfo.InvariantCulture)).Append(kept.Count == 1 ? " line" : " lines");
        if (read.Count > kept.Count) head.Append(" of ").Append(read.Count.ToString(CultureInfo.InvariantCulture)).Append(" read, the closest in time");
        head.Append(".\n");

        var sb = new StringBuilder(head.ToString());
        foreach (var line in kept)
        {
            var message = LogRedactor.Redact(line.Message);
            message = full
                ? Cut(message.Trim().Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\n    ", StringComparison.Ordinal), FullLineChars)
                : LogContextWindow.FirstLine(message);
            sb.Append(line.At.UtcDateTime.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture)).Append("Z ")
                .Append(line.Level.Length > 0 ? line.Level : "-");
            if (string.IsNullOrEmpty(pod) && line.Pod.Length > 0) sb.Append(" [").Append(line.Pod).Append(']');
            sb.Append(' ').Append(message).Append('\n');
        }

        return (new ToolResult(sb.ToString(), false), summary);
    }

    private static bool IsError(string level) =>
        level.StartsWith("err", StringComparison.OrdinalIgnoreCase)
        || level.StartsWith("crit", StringComparison.OrdinalIgnoreCase)
        || level.StartsWith("fatal", StringComparison.OrdinalIgnoreCase);

    // ---- get_slow_queries ----

    private async Task<(ToolResult, string)> SlowQueriesAsync(JsonElement args, CancellationToken ct)
    {
        var app = Str(args, "app") ?? _backend.App;
        var allowed = _backend.Apps.FirstOrDefault(a => string.Equals(a, app, StringComparison.OrdinalIgnoreCase));
        if (allowed is null)
        {
            return (Fail("Unknown application '" + Cut(app, 80) + "'. Applications that can be read: " + string.Join(", ", _backend.Apps) + "."), "get_slow_queries");
        }

        var section = Str(args, "section")?.ToLowerInvariant() switch
        {
            "queries" => PerformanceSection.Queries,
            "requests" => PerformanceSection.Requests,
            "repeats" => PerformanceSection.Repeats,
            "slower" => PerformanceSection.Slower,
            _ => PerformanceSection.All,
        };
        var limit = Int(args, "limit", 10, 1, AzureKql.PerformanceRows);

        var report = await _backend.SlowCallsAsync(allowed, ct).ConfigureAwait(false);
        var summary = "get_slow_queries " + allowed + (section == PerformanceSection.All ? "" : " " + section.ToString().ToLowerInvariant());
        if (!report.Supported)
        {
            return (Fail("This log source has no timing data. Only Azure Monitor with Application Insights has (tables AppDependencies and AppRequests)."), summary);
        }

        return (new ToolResult(PerformanceText.Report(report, allowed, section, limit), false), summary);
    }

    // ---- get_operation ----

    private async Task<(ToolResult, string)> OperationAsync(JsonElement args, CancellationToken ct)
    {
        var id = Str(args, "operation_id") ?? _backend.OperationId;
        if (string.IsNullOrEmpty(id)) return (Fail("The error has no operation id (the log source does not record one). Use get_log_lines instead."), "get_operation");
        if (!OperationIds.IsValid(id)) return (Fail("'operation_id' is not an operation id."), "get_operation");

        var around = _backend.At;
        if (Str(args, "around") is { } text && !DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out around))
            return (Fail("'around' must be an ISO 8601 time such as 2026-11-29T19:55:00Z."), "get_operation");

        var summary = "get_operation " + Cut(id, 12);
        var trace = await _backend.OperationAsync(id, around, ct).ConfigureAwait(false);
        if (trace is null) return (Fail("This log source cannot follow a request across applications. Only Azure Monitor with Application Insights can."), summary);

        // Only bound applications, as for the log lines; the rest is counted, not shown.
        var kept = trace.Steps.Where(s => s.App.Length == 0 || _backend.Apps.Any(a => string.Equals(a, s.App, StringComparison.OrdinalIgnoreCase))).ToList();
        var text2 = OperationText.Describe(trace with { Steps = kept });
        if (kept.Count < trace.Steps.Count)
            text2 += "(" + (trace.Steps.Count - kept.Count).ToString(CultureInfo.InvariantCulture) + " steps in applications that are not bound were left out.)\n";
        return (new ToolResult(text2, false), summary);
    }

    // ---- get_file / list_files ----

    private async Task<(ToolResult, string)> FileAsync(JsonElement args, CancellationToken ct)
    {
        if (!TryRepo(args, out var repo, out var repoError)) return (Fail(repoError), "get_file");
        var path = CleanPath(Str(args, "path"));
        if (path is null || path.Length == 0) return (Fail("'path' must be a file path inside the repository, without '..'."), "get_file");
        if (!TryRef(Str(args, "ref"), preferDeployed: true, out var reference, out var label, out var refError)) return (Fail(refError), "get_file");

        var file = await _backend.ReadFileAsync(repo, path, reference, ct).ConfigureAwait(false);
        var summary = "get_file " + path + "@" + label;
        if (file is null)
        {
            return (Fail("File not found: " + path + " at " + label + " in " + repo
                + ". Paths in stack traces often lack a leading src/. Use list_files or search_code to find the path."), summary);
        }

        return (new ToolResult(Numbered(file, label, repo, args), false), summary);
    }

    private async Task<(ToolResult, string)> ListAsync(JsonElement args, CancellationToken ct)
    {
        if (!TryRepo(args, out var repo, out var repoError)) return (Fail(repoError), "list_files");
        var path = CleanPath(Str(args, "path") ?? "");
        if (path is null) return (Fail("'path' must be a folder path inside the repository, without '..'."), "list_files");
        if (!TryRef(Str(args, "ref"), preferDeployed: true, out var reference, out var label, out var refError)) return (Fail(refError), "list_files");

        var entries = await _backend.ListFilesAsync(repo, path, reference, ct).ConfigureAwait(false);
        var summary = "list_files " + (path.Length == 0 ? "/" : path) + "@" + label;
        if (entries is null) return (Fail("Folder not found: " + (path.Length == 0 ? "/" : path) + " at " + label + " in " + repo + "."), summary);

        var sb = new StringBuilder();
        sb.Append(path.Length == 0 ? "/" : path).Append(" at ").Append(label).Append(" (").Append(repo).Append("): ")
            .Append(entries.Count.ToString(CultureInfo.InvariantCulture)).Append(entries.Count == 1 ? " entry" : " entries").Append(".\n");
        foreach (var entry in entries.OrderByDescending(e => e.IsDirectory).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase).Take(MaxEntries))
            sb.Append(entry.Name).Append(entry.IsDirectory ? "/" : "").Append('\n');
        if (entries.Count > MaxEntries) sb.Append("(and ").Append((entries.Count - MaxEntries).ToString(CultureInfo.InvariantCulture)).Append(" more)\n");
        return (new ToolResult(sb.ToString(), false), summary);
    }

    // ---- get_diff ----

    private async Task<(ToolResult, string)> DiffAsync(JsonElement args, CancellationToken ct)
    {
        if (!TryRepo(args, out var repo, out var repoError)) return (Fail(repoError), "get_diff");
        if (!TryRef(Str(args, "base"), preferDeployed: true, out var baseRef, out var baseLabel, out var baseError)) return (Fail(baseError), "get_diff");
        if (!TryRef(Str(args, "head") ?? "default", preferDeployed: false, out var headRef, out var headLabel, out var headError)) return (Fail(headError), "get_diff");
        var path = Str(args, "path") is { } p ? CleanPath(p) : null;

        var compare = await _backend.CompareAsync(repo, baseRef, headRef, ct).ConfigureAwait(false);
        var summary = "get_diff " + baseLabel + "..." + headLabel;
        if (compare is null) return (Fail("The comparison of " + baseLabel + " and " + headLabel + " in " + repo + " could not be made."), summary);

        var sb = new StringBuilder();
        sb.Append(headLabel).Append(" is ").Append(compare.AheadBy.ToString(CultureInfo.InvariantCulture)).Append(compare.AheadBy == 1 ? " commit" : " commits")
            .Append(" ahead of ").Append(baseLabel).Append(" (").Append(repo).Append(").\n");

        if (compare.Commits.Count > 0)
        {
            sb.Append("\nCommits (oldest first):\n");
            foreach (var commit in compare.Commits.TakeLast(MaxCommits)) sb.Append("- ").Append(Cut(commit, 160)).Append('\n');
            if (compare.Commits.Count > MaxCommits) sb.Append("(").Append((compare.Commits.Count - MaxCommits).ToString(CultureInfo.InvariantCulture)).Append(" older commits not shown)\n");
        }

        if (compare.Files.Count > 0)
        {
            sb.Append("\nChanged files:\n");
            foreach (var f in compare.Files.Take(MaxFiles))
                sb.Append("- ").Append(f.Status).Append(" +").Append(f.Additions.ToString(CultureInfo.InvariantCulture))
                    .Append(" -").Append(f.Deletions.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(f.Path).Append('\n');
            if (compare.Files.Count > MaxFiles) sb.Append("(and ").Append((compare.Files.Count - MaxFiles).ToString(CultureInfo.InvariantCulture)).Append(" more files)\n");
        }

        if (!string.IsNullOrEmpty(path))
        {
            var match = compare.Files.FirstOrDefault(f =>
                string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase)
                || f.Path.EndsWith("/" + path, StringComparison.OrdinalIgnoreCase));
            if (match is null) sb.Append("\nThe file ").Append(path).Append(" is not among the changed files.\n");
            else if (string.IsNullOrEmpty(match.Patch)) sb.Append("\nNo patch is available for ").Append(match.Path).Append(" (binary or too large).\n");
            else sb.Append("\nPatch of ").Append(match.Path).Append(":\n").Append(Cut(match.Patch, MaxPatchChars)).Append('\n');
        }

        return (new ToolResult(sb.ToString(), false), summary);
    }

    // ---- search_code ----

    private async Task<(ToolResult, string)> SearchAsync(JsonElement args, CancellationToken ct)
    {
        if (!TryRepo(args, out var repo, out var repoError)) return (Fail(repoError), "search_code");

        // A search qualifier (repo:, org:, user:, path:) could point the search at another repository, so words with a colon are dropped.
        var words = (Str(args, "query") ?? "")
            .Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Where(w => !w.Contains(':', StringComparison.Ordinal));
        var query = Cut(string.Join(" ", words), 100);
        if (query.Length == 0) return (Fail("'query' must hold a word or a name to search for."), "search_code");

        var paths = await _backend.SearchCodeAsync(repo, query, ct).ConfigureAwait(false);
        var summary = "search_code \"" + Cut(query, 40) + "\"";
        if (paths.Count == 0) return (new ToolResult("No file in " + repo + " matches \"" + query + "\" (the search index can lag behind recent commits).", false), summary);

        var sb = new StringBuilder("Files in ").Append(repo).Append(" that match \"").Append(query).Append("\" (default branch):\n");
        foreach (var path in paths.Take(10)) sb.Append("- ").Append(path).Append('\n');
        return (new ToolResult(sb.ToString(), false), summary);
    }

    // ---- shared ----

    private bool TryRepo(JsonElement args, out string repo, out string error)
    {
        var asked = Str(args, "repo") ?? _backend.Repo;
        repo = "";
        if (string.IsNullOrWhiteSpace(asked))
        {
            error = "No repository is bound to this application, so there is no code to read.";
            return false;
        }

        var allowed = _backend.Repos.FirstOrDefault(r => string.Equals(r, asked.Trim(), StringComparison.OrdinalIgnoreCase));
        if (allowed is null)
        {
            error = "Unknown repository '" + Cut(asked, 80) + "'. Repositories that can be read: " + string.Join(", ", _backend.Repos) + ".";
            return false;
        }

        repo = allowed;
        error = "";
        return true;
    }

    /// <summary>"deployed", "default" or a commit or branch name. <paramref name="label"/> is how it is shown ("deployed abc1234").</summary>
    private bool TryRef(string? asked, bool preferDeployed, out string reference, out string label, out string error)
    {
        reference = "";
        label = "";
        error = "";
        var text = string.IsNullOrWhiteSpace(asked) ? (preferDeployed && _backend.DeployedSha is not null ? "deployed" : "default") : asked.Trim();

        if (string.Equals(text, "deployed", StringComparison.OrdinalIgnoreCase))
        {
            if (_backend.DeployedSha is not { } sha)
            {
                error = "The deployed commit is not known. Use ref=default or a commit.";
                return false;
            }

            reference = sha;
            label = "deployed " + Short(sha);
            return true;
        }

        if (string.Equals(text, "default", StringComparison.OrdinalIgnoreCase))
        {
            reference = _backend.DefaultBranch;
            label = _backend.DefaultBranch;
            return true;
        }

        if (!RefPattern.IsMatch(text) || text.Contains("..", StringComparison.Ordinal))
        {
            error = "'" + Cut(text, 60) + "' is not a commit or branch name.";
            return false;
        }

        reference = text;
        label = text.Length >= 40 ? Short(text) : text;
        return true;
    }

    private static ToolResult Fail(string message) => new(message, true);

    private static string Short(string sha) => sha.Length > 7 ? sha[..7] : sha;

    private static string Utc(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private static string Hm(DateTimeOffset at) => at.UtcDateTime.ToString("HH:mm", CultureInfo.InvariantCulture) + "Z";

    /// <summary>"Claude also looked things up: 2 log queries, 1 file and 1 diff." Null when there were no lookups.</summary>
    public static string? Describe(IReadOnlyList<ToolCallRecord> calls)
    {
        if (calls.Count == 0) return null;

        var parts = new List<string>();
        void Add(string tool, string one, string many)
        {
            var n = calls.Count(c => c.Tool == tool);
            if (n > 0) parts.Add(n.ToString(CultureInfo.InvariantCulture) + " " + (n == 1 ? one : many));
        }

        Add("get_log_lines", "log query", "log queries");
        Add("get_slow_queries", "timing lookup", "timing lookups");
        Add("get_file", "file", "files");
        Add("list_files", "folder listing", "folder listings");
        Add("get_diff", "diff", "diffs");
        Add("search_code", "code search", "code searches");

        var failed = calls.Count(c => c.IsError);
        var text = "Claude also looked things up: "
            + (parts.Count == 1 ? parts[0] : string.Join(", ", parts.Take(parts.Count - 1)) + " and " + parts[^1]) + ".";
        return failed == 0 ? text : text + " " + failed.ToString(CultureInfo.InvariantCulture) + (failed == 1 ? " lookup failed." : " lookups failed.");
    }
}
