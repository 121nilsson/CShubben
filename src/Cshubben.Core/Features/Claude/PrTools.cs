using System.Globalization;
using System.Text;
using System.Text.Json;
using Cshubben.Core.Shared;
using static Cshubben.Core.Shared.ToolArgs;

namespace Cshubben.Core.Features.Claude;

/// <summary>What the pull request tools read from. Only the repository of the pull request, and only its two commits.</summary>
public interface IPrToolBackend
{
    string Repo { get; }

    string HeadSha { get; }

    string BaseSha { get; }

    /// <summary>The file at a commit; null when it is not there or cannot be read.</summary>
    Task<RepoFile?> ReadFileAsync(string path, string sha, CancellationToken cancellationToken);

    /// <summary>The entries of a folder at a commit; null when it is not there or cannot be read.</summary>
    Task<IReadOnlyList<RepoTreeEntry>?> ListFilesAsync(string path, string sha, CancellationToken cancellationToken);

    /// <summary>The patch of one changed file as GitHub gives it; null when the file is not changed or has no patch.</summary>
    Task<string?> PatchAsync(string path, CancellationToken cancellationToken);

    /// <summary>Paths of files that match a search on the default branch, best first.</summary>
    Task<IReadOnlyList<string>> SearchCodeAsync(string query, CancellationToken cancellationToken);
}

/// <summary>
/// The lookups Claude may make while it works on a pull request: a file or folder at the head or base commit, the patch of one
/// changed file and a code search. Reads only, only this repository, at most <see cref="MaxCalls"/> lookups, every answer cut.
/// </summary>
public sealed class PrToolSet : IMcpToolSet
{
    public const string ServerName = "cshubben";
    public const int MaxCalls = 10;
    public const int MaxResultChars = 14_000;
    public const int MaxTotalChars = 70_000;
    private const int MaxPatchChars = 12_000;
    private const int MaxEntries = 200;

    private readonly IPrToolBackend _backend;
    private readonly ToolLedger _ledger = new(MaxCalls, MaxResultChars, MaxTotalChars);

    public PrToolSet(IPrToolBackend backend)
    {
        ArgumentNullException.ThrowIfNull(backend);
        _backend = backend;
    }

    public IReadOnlyList<ToolCallRecord> Calls => _ledger.Calls;

    public IReadOnlyList<ToolDefinition> Tools => Definitions;

    public static IReadOnlyList<ToolDefinition> Definitions { get; } = new[]
    {
        new ToolDefinition(
            "get_file",
            "A source file of the repository with line numbers, at the head commit of the pull request (default, the code as it will be) or at the base commit (the code before the change).",
            """
            {"type":"object","properties":{
              "path":{"type":"string","description":"Path inside the repository."},
              "ref":{"type":"string","enum":["head","base"],"description":"head (default) or base."},
              "start_line":{"type":"integer","description":"First line, default 1."},
              "end_line":{"type":"integer","description":"Last line, default start_line + 199, at most 400 lines at a time."}},
             "required":["path"]}
            """),
        new ToolDefinition(
            "list_files",
            "The files and folders in one folder of the repository, to find a path, a test or a neighbouring file.",
            """
            {"type":"object","properties":{
              "path":{"type":"string","description":"Folder path, empty for the root."},
              "ref":{"type":"string","enum":["head","base"],"description":"head (default) or base."}}}
            """),
        new ToolDefinition(
            "get_file_diff",
            "The patch of one changed file of the pull request. Use it for a file that the diff in the prompt left out because it was cut.",
            """
            {"type":"object","properties":{"path":{"type":"string","description":"Path of a changed file."}},"required":["path"]}
            """),
        new ToolDefinition(
            "search_code",
            "Paths of files in the repository that match a word or name on the default branch, for example to find the callers of a method or its tests. Search qualifiers are not supported and the index lags behind recent commits.",
            """
            {"type":"object","properties":{"query":{"type":"string","description":"A word or name, at most 100 characters."}},"required":["query"]}
            """),
    };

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
                "get_file" => await FileAsync(arguments, cancellationToken).ConfigureAwait(false),
                "list_files" => await ListAsync(arguments, cancellationToken).ConfigureAwait(false),
                "get_file_diff" => await PatchAsync(arguments, cancellationToken).ConfigureAwait(false),
                "search_code" => await SearchAsync(arguments, cancellationToken).ConfigureAwait(false),
                _ => (new ToolResult("Unknown tool: " + name, true), name),
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            result = new ToolResult("The lookup failed: " + Cut(SecretRedactor.Scrub(ex.Message), 300) + " Carry on without it and say what that leaves open.", true);
        }

        return _ledger.Record(name, summary, result);
    }

    private (string Sha, string Label) Ref(JsonElement args)
    {
        var asked = Str(args, "ref");
        return string.Equals(asked, "base", StringComparison.OrdinalIgnoreCase)
            ? (_backend.BaseSha, "base " + Short(_backend.BaseSha))
            : (_backend.HeadSha, "head " + Short(_backend.HeadSha));
    }

    private async Task<(ToolResult, string)> FileAsync(JsonElement args, CancellationToken ct)
    {
        var path = CleanPath(Str(args, "path"));
        if (string.IsNullOrEmpty(path)) return (Fail("'path' must be a file path inside the repository, without '..'."), "get_file");
        var (sha, label) = Ref(args);

        var file = await _backend.ReadFileAsync(path, sha, ct).ConfigureAwait(false);
        var summary = "get_file " + path + "@" + label;
        if (file is null)
        {
            return (Fail("File not found: " + path + " at " + label + " in " + _backend.Repo
                + ". A file that the pull request adds does not exist at base. Use list_files or search_code to find a path."), summary);
        }

        return (new ToolResult(Numbered(file, label, _backend.Repo, args), false), summary);
    }

    private async Task<(ToolResult, string)> ListAsync(JsonElement args, CancellationToken ct)
    {
        var path = CleanPath(Str(args, "path") ?? "");
        if (path is null) return (Fail("'path' must be a folder path inside the repository, without '..'."), "list_files");
        var (sha, label) = Ref(args);

        var entries = await _backend.ListFilesAsync(path, sha, ct).ConfigureAwait(false);
        var shown = path.Length == 0 ? "/" : path;
        var summary = "list_files " + shown + "@" + label;
        if (entries is null) return (Fail("Folder not found: " + shown + " at " + label + " in " + _backend.Repo + "."), summary);

        var sb = new StringBuilder();
        sb.Append(shown).Append(" at ").Append(label).Append(" (").Append(_backend.Repo).Append("): ")
            .Append(entries.Count.ToString(CultureInfo.InvariantCulture)).Append(entries.Count == 1 ? " entry" : " entries").Append(".\n");
        foreach (var entry in entries.OrderByDescending(e => e.IsDirectory).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase).Take(MaxEntries))
            sb.Append(entry.Name).Append(entry.IsDirectory ? "/" : "").Append('\n');
        if (entries.Count > MaxEntries) sb.Append("(and ").Append((entries.Count - MaxEntries).ToString(CultureInfo.InvariantCulture)).Append(" more)\n");
        return (new ToolResult(sb.ToString(), false), summary);
    }

    private async Task<(ToolResult, string)> PatchAsync(JsonElement args, CancellationToken ct)
    {
        var path = CleanPath(Str(args, "path"));
        if (string.IsNullOrEmpty(path)) return (Fail("'path' must be the path of a changed file."), "get_file_diff");

        var patch = await _backend.PatchAsync(path, ct).ConfigureAwait(false);
        var summary = "get_file_diff " + path;
        if (string.IsNullOrEmpty(patch))
            return (Fail("No patch for " + path + ": the file is not changed by this pull request, or it is binary or too large for GitHub to show."), summary);

        var text = "Patch of " + path + ":\n" + (patch.Length <= MaxPatchChars ? patch : patch[..MaxPatchChars] + "\n[the patch is cut]") + "\n";
        return (new ToolResult(text, false), summary);
    }

    private async Task<(ToolResult, string)> SearchAsync(JsonElement args, CancellationToken ct)
    {
        // A word with a colon could be a search qualifier (repo:, org:, path:) that points the search at another repository.
        var words = (Str(args, "query") ?? "")
            .Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Where(w => !w.Contains(':', StringComparison.Ordinal));
        var query = Cut(string.Join(" ", words), 100);
        if (query.Length == 0) return (Fail("'query' must hold a word or a name to search for."), "search_code");

        var paths = await _backend.SearchCodeAsync(query, ct).ConfigureAwait(false);
        var summary = "search_code \"" + Cut(query, 40) + "\"";
        if (paths.Count == 0)
            return (new ToolResult("No file in " + _backend.Repo + " matches \"" + query + "\" on the default branch (the search index can lag behind recent commits).", false), summary);

        var sb = new StringBuilder("Files in ").Append(_backend.Repo).Append(" that match \"").Append(query).Append("\" (default branch):\n");
        foreach (var path in paths.Take(10)) sb.Append("- ").Append(path).Append('\n');
        return (new ToolResult(sb.ToString(), false), summary);
    }

    private static ToolResult Fail(string message) => new(message, true);

    private static string Short(string sha) => sha.Length > 7 ? sha[..7] : sha;

    /// <summary>"Claude also looked things up: 2 files and 1 patch." Null when there were no lookups.</summary>
    public static string? Describe(IReadOnlyList<ToolCallRecord> calls)
    {
        if (calls.Count == 0) return null;

        var parts = new List<string>();
        void Add(string tool, string one, string many)
        {
            var n = calls.Count(c => c.Tool == tool);
            if (n > 0) parts.Add(n.ToString(CultureInfo.InvariantCulture) + " " + (n == 1 ? one : many));
        }

        Add("get_file", "file", "files");
        Add("list_files", "folder listing", "folder listings");
        Add("get_file_diff", "patch", "patches");
        Add("search_code", "code search", "code searches");

        var failed = calls.Count(c => c.IsError);
        var text = "Claude also looked things up: "
            + (parts.Count == 1 ? parts[0] : string.Join(", ", parts.Take(parts.Count - 1)) + " and " + parts[^1]) + ".";
        return failed == 0 ? text : text + " " + failed.ToString(CultureInfo.InvariantCulture) + (failed == 1 ? " lookup failed." : " lookups failed.");
    }
}
