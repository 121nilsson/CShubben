using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

using Cshubben.Core.Shared;
namespace Cshubben.Core.Features.Claude;

public enum ClaudeErrorKind { None, NotInstalled, AuthFailed, Timeout, Failed }

/// <summary>A system prompt and the user prompt (sent on stdin) built by <see cref="Prompts"/>.</summary>
public sealed record PromptPair(string SystemPrompt, string UserPrompt);

/// <summary>
/// A loopback MCP server run by the app. <see cref="Token"/> is random for each analysis and only valid while the server runs.
/// Claude Code gets only this server (--strict-mcp-config), only its tools, and at most <see cref="MaxTurns"/> turns.
/// </summary>
public sealed record ClaudeToolAccess(string ServerName, string Url, string Token, IReadOnlyList<string> AllowedTools, int MaxTurns)
{
    /// <summary>The JSON for --mcp-config. It holds the token, so it is written to a private file, never put on the command line.</summary>
    public string McpConfigJson() =>
        new System.Text.Json.Nodes.JsonObject
        {
            ["mcpServers"] = new System.Text.Json.Nodes.JsonObject
            {
                [ServerName] = new System.Text.Json.Nodes.JsonObject
                {
                    ["type"] = "http",
                    ["url"] = Url,
                    ["headers"] = new System.Text.Json.Nodes.JsonObject { ["Authorization"] = "Bearer " + Token },
                },
            },
        }.ToJsonString();
}

/// <summary>
/// Read-only access to a folder of source code (a worktree of the commit that was deployed). Claude Code gets only the built-in
/// Read, Grep and Glob tools, runs in that folder, may not ask for anything else (permission mode dontAsk: whatever is not allowed is
/// refused), and is stopped after <see cref="MaxTurns"/> turns or <see cref="MaxBudgetUsd"/> dollars. No shell, no edits, no web.
/// </summary>
public sealed record ClaudeCodeAccess(string Directory, int MaxTurns = ClaudeCodeAccess.DefaultMaxTurns, double MaxBudgetUsd = ClaudeCodeAccess.DefaultBudgetUsd)
{
    public const int DefaultMaxTurns = 25;
    public const double DefaultBudgetUsd = 1.0;

    public static readonly IReadOnlyList<string> Tools = new[] { "Read", "Grep", "Glob" };

    /// <summary>
    /// The permission rules that allow those tools. "(/**)" limits each to the working directory: a bare "Read" would also read any file the user can
    /// (checked: with it Claude read C:/Windows/win.ini; with these rules it is refused in dontAsk mode, for Read, Grep and Glob alike).
    /// </summary>
    public static readonly IReadOnlyList<string> AllowRules = new[] { "Read(/**)", "Grep(/**)", "Glob(/**)" };

    /// <summary>
    /// Files that are refused even inside a folder Claude may read: the user's local clones hold files with secrets that are not in git, and
    /// what Claude reads can end up in a review posted on GitHub. Deny rules win over allow rules (checked with Claude Code 2.1.332: a .env
    /// in an added folder was refused, its neighbour was read).
    /// </summary>
    public static readonly IReadOnlyList<string> SecretFilePatterns = new[]
    {
        "**/.env*", "**/*.pfx", "**/*.p12", "**/*.pem", "**/*.key", "**/*.snk", "**/secrets.json", "**/*.secrets.json",
        "**/appsettings.*.local.json", "**/local.settings.json", "**/*.publishsettings", "**/.npmrc", "**/.git/**",
    };

    /// <summary>More folders Claude may read with the same tools, besides <see cref="Directory"/>: for a review, the user's other local clones.</summary>
    public IReadOnlyList<string> ReadAlso { get; init; } = Array.Empty<string>();

    /// <summary>"//D:/ibinder/**": a permission rule path for an absolute folder (forward slashes, two leading slashes for "from the root").</summary>
    public static string RulePath(string folder)
    {
        var path = folder.Replace('\\', '/').TrimEnd('/');
        return "/" + (path.StartsWith('/') ? path : "/" + path) + "/**";
    }

    /// <summary>The allow rules for <see cref="ReadAlso"/>.</summary>
    public IEnumerable<string> ReadAlsoRules() =>
        ReadAlso.SelectMany(folder => Tools.Select(tool => tool + "(" + RulePath(folder) + ")"));

    /// <summary>The deny rules: every tool, every secret file pattern.</summary>
    public static IEnumerable<string> DenyRules() =>
        SecretFilePatterns.SelectMany(pattern => Tools.Select(tool => tool + "(" + pattern + ")"));
}

public sealed record ClaudeRequest(string SystemPrompt, string UserPrompt)
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(240);

    /// <summary>Reviews with high effort and a big diff take much longer than a summary.</summary>
    public static readonly TimeSpan ReviewTimeout = TimeSpan.FromSeconds(900);

    /// <summary>A model alias (haiku, sonnet, opus), a full model id, or null for the default.</summary>
    public string? Model { get; init; }

    /// <summary>low, medium, high, xhigh or max; null or invalid means Claude Code's own default.</summary>
    public string? Effort { get; init; }

    /// <summary>What this request is for. When no model or effort is set, the assistant takes them from the settings of this feature.</summary>
    public ClaudeFeature? Feature { get; init; }

    public TimeSpan Timeout { get; init; } = DefaultTimeout;

    /// <summary>When true (default) every link that is not https://github.com/ is removed from the answer.</summary>
    public bool KeepOnlyGitHubLinks { get; init; } = true;

    /// <summary>A local tool server Claude may call during this request (null: no tools, the default).</summary>
    public ClaudeToolAccess? Tools { get; init; }

    /// <summary>A folder of source code Claude may read with Read, Grep and Glob during this request (null: none, the default).</summary>
    public ClaudeCodeAccess? Code { get; init; }

    public static ClaudeRequest From(PromptPair prompt) => new(prompt.SystemPrompt, prompt.UserPrompt);
}

public sealed record ClaudeResult(
    bool Success,
    string Text,
    string Model,
    double CostUsd,
    TimeSpan Duration,
    ClaudeErrorKind Error,
    string? ErrorMessage,
    long InputTokens = 0,
    long OutputTokens = 0)
{
    public static ClaudeResult Fail(ClaudeErrorKind kind, string message, string model, TimeSpan duration) =>
        new(false, "", model, 0, duration, kind, message);
}

/// <summary>Model and effort choices, with validation so a stale setting cannot make a call fail.</summary>
public static class ClaudeOptions
{
    public const string DefaultModel = "sonnet";

    public static readonly IReadOnlyList<string> Models = new[] { "haiku", "sonnet", "opus" };

    public static readonly IReadOnlyList<string> Efforts = new[] { "low", "medium", "high", "xhigh", "max" };

    private static readonly Regex ModelId = new("^claude-[a-z0-9][a-z0-9._-]{0,60}$", RegexOptions.CultureInvariant);

    public static string ResolveModel(string? requested)
    {
        var model = requested?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(model)) return DefaultModel;
        if (Models.Contains(model) || ModelId.IsMatch(model)) return model;
        return DefaultModel;
    }

    public static string? ResolveEffort(string? requested)
    {
        var effort = requested?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(effort)) return null;
        return Efforts.Contains(effort) ? effort : null;
    }
}

/// <summary>Recognises "you need to log in again" failures and holds the advice shown to the user.</summary>
public static class ClaudeAuth
{
    public const string TokenEnvVar = "CLAUDE_CODE_OAUTH_TOKEN";

    /// <summary>Shown after a failed call. Claude rejected the login; the cause is in the error text above it.</summary>
    public const string Hint =
        "Claude did not accept the login. Run `claude setup-token` in a terminal and paste the token under Settings, or run `claude auth login`.";

    /// <summary>Always-visible help in Settings (not an error).</summary>
    public const string SettingsHelp =
        "Optional: if summaries ask you to sign in, run `claude setup-token` in a terminal and paste the token below, or run `claude auth login`.";

    /// <summary>
    /// Removes every whitespace character. `claude setup-token` prints the token wrapped over several lines, so a pasted
    /// token often has line breaks inside it, which Trim() would leave in place.
    /// </summary>
    public static string? CleanToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var sb = new System.Text.StringBuilder(raw.Length);
        foreach (var c in raw)
        {
            if (!char.IsWhiteSpace(c) && !char.IsControl(c) && c != '\u200B' && c != '\uFEFF') sb.Append(c);
        }

        return sb.Length == 0 ? null : sb.ToString();
    }

    private static readonly string[] Phrases =
    {
        "failed to authenticate",
        "authentication",
        "not logged in",
        "please run /login",
        "claude auth login",
        "invalid api key",
        "cannot be renewed",
        "oauth",
    };

    public static bool IsAuthError(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return false;
        var m = message.ToLowerInvariant();
        foreach (var phrase in Phrases)
        {
            if (m.Contains(phrase, StringComparison.Ordinal)) return true;
        }

        // 401 only counts in an auth context, so port numbers and the like do not match.
        return m.Contains("401", StringComparison.Ordinal)
            && (m.Contains("unauthorized", StringComparison.Ordinal)
                || m.Contains("auth", StringComparison.Ordinal)
                || m.Contains("login", StringComparison.Ordinal)
                || m.Contains("token", StringComparison.Ordinal));
    }
}

public sealed record ClaudeOutput(
    bool IsError,
    string Text,
    double CostUsd,
    TimeSpan? Duration,
    long InputTokens,
    long OutputTokens,
    string? Model);

/// <summary>Reads the output of <c>claude -p --output-format json</c>, tolerating small format differences.</summary>
public static class ClaudeOutputParser
{
    public static ClaudeOutput? Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();

        JsonElement? root = null;
        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            root = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            // Fall back to finding an object inside surrounding text.
        }

        root ??= JsonText.ParseObject(trimmed);
        if (root is not JsonElement top) return null;

        JsonElement obj;
        if (top.ValueKind == JsonValueKind.Array)
        {
            // Some versions print the whole event list; the last "result" event is the answer.
            var found = false;
            obj = default;
            foreach (var item in top.EnumerateArray())
            {
                if (JsonRead.Str(item, "type") == "result")
                {
                    obj = item;
                    found = true;
                }
            }

            if (!found) return null;
        }
        else if (top.ValueKind == JsonValueKind.Object)
        {
            obj = top;
        }
        else
        {
            return null;
        }

        var isError = JsonRead.Bool(obj, "is_error") == true;
        var text = JsonRead.Str(obj, "result");
        if (text is null)
        {
            if (!isError) return null;
            text = JsonRead.Str(obj, "error") ?? "";
        }

        var cost = JsonRead.Num(obj, "total_cost_usd") ?? JsonRead.Num(obj, "cost_usd") ?? 0;
        if (double.IsNaN(cost) || double.IsInfinity(cost) || cost < 0) cost = 0;

        TimeSpan? duration = null;
        var ms = JsonRead.Num(obj, "duration_ms");
        if (ms is double millis && millis >= 0 && millis < 1e10) duration = TimeSpan.FromMilliseconds(millis);

        long inputTokens = 0;
        long outputTokens = 0;
        if (JsonRead.Obj(obj, "usage") is JsonElement usage)
        {
            inputTokens = Tokens(usage, "input_tokens")
                + Tokens(usage, "cache_creation_input_tokens")
                + Tokens(usage, "cache_read_input_tokens");
            outputTokens = Tokens(usage, "output_tokens");
        }

        string? model = null;
        if (JsonRead.Obj(obj, "modelUsage") is JsonElement modelUsage)
        {
            foreach (var property in modelUsage.EnumerateObject())
            {
                model = property.Name;
                break;
            }
        }

        return new ClaudeOutput(isError, text, cost, duration, inputTokens, outputTokens, model);
    }

    private static long Tokens(JsonElement usage, string name)
    {
        var value = JsonRead.Num(usage, name);
        return value is double d && d >= 0 && d < 1e15 ? (long)d : 0;
    }
}

/// <summary>
/// The files one run hands to Claude Code: the system prompt and, with lookup tools, the MCP configuration. Free text
/// never goes on the command line: a multi-line argument is cut at its first line break when <c>claude</c> is the npm
/// <c>.cmd</c> shim (cmd.exe ends the command there), which silently dropped every option after the system prompt,
/// including the tool, turn and budget limits. The folder is private to the run and removed when it ends.
/// </summary>
public sealed class ClaudeRunFiles : IDisposable
{
    private readonly string _folder;

    private ClaudeRunFiles(string folder, string systemPrompt, string? mcpConfig)
    {
        _folder = folder;
        SystemPrompt = systemPrompt;
        McpConfig = mcpConfig;
    }

    public string SystemPrompt { get; }

    public string? McpConfig { get; }

    /// <summary>Paths only, for building arguments in tests. Nothing is written or removed.</summary>
    public static ClaudeRunFiles At(string systemPromptPath, string? mcpConfigPath = null) => new(string.Empty, systemPromptPath, mcpConfigPath);

    public static ClaudeRunFiles Write(string systemPrompt, string? mcpConfigJson, string? root = null)
    {
        var folder = Path.Combine(root ?? Path.Combine(Path.GetTempPath(), "cshubben-claude"), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var encoding = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var promptPath = Path.Combine(folder, "system-prompt.txt");
        File.WriteAllText(promptPath, systemPrompt, encoding);
        string? mcpPath = null;
        if (mcpConfigJson is not null)
        {
            mcpPath = Path.Combine(folder, "mcp.json");
            File.WriteAllText(mcpPath, mcpConfigJson, encoding);
        }

        return new ClaudeRunFiles(folder, promptPath, mcpPath);
    }

    public void Dispose()
    {
        if (_folder.Length == 0) return;

        // A virus scanner or indexer may hold a file that was just written for a moment, so try a few times.
        for (var attempt = 1; attempt <= 4; attempt++)
        {
            try
            {
                if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // After the last try it is left in the temp folder; the token in mcp.json died with the tool server.
                if (attempt < 4) Thread.Sleep(40 * attempt);
            }
        }
    }
}

/// <summary>
/// Runs <c>claude -p</c> headless with no tools. The prompt goes on stdin; the system prompt and the MCP configuration
/// in private files (<see cref="ClaudeRunFiles"/>); only fixed options on the command line. The token (if any) is passed
/// only through the child's environment, never on the command line.
/// </summary>
public sealed class ClaudeRunner
{
    private readonly IProcessRunner _process;
    private readonly Func<string?> _locate;
    private readonly Func<string?> _token;

    public ClaudeRunner(IProcessRunner process, Func<string?> locate, Func<string?>? tokenProvider = null)
    {
        _process = process;
        _locate = locate;
        _token = tokenProvider ?? (() => null);
    }

    /// <summary>The real runner: real processes, binary discovery, and the token from the environment or the secret store.</summary>
    public static ClaudeRunner CreateDefault(ISecretStore? secrets = null) =>
        new(new ProcessRunner(), () => ClaudeLocator.Find(), () => ResolveToken(secrets));

    public static string? ResolveToken(ISecretStore? secrets)
    {
        var fromEnv = ClaudeAuth.CleanToken(Environment.GetEnvironmentVariable(ClaudeAuth.TokenEnvVar));
        if (fromEnv is not null) return fromEnv;
        return ClaudeAuth.CleanToken(secrets?.Get(SecretKeys.ClaudeOAuthToken));
    }

    /// <summary>
    /// The command-line arguments (without the prompt, which goes on stdin). Every limit comes before the two file
    /// paths, and <c>--setting-sources user</c> keeps the settings of the working directory out: with "Review with
    /// code" that directory is the pull request's own files, and a project <c>.claude/settings.json</c> there could
    /// otherwise run a hook as the user (checked with Claude Code 2.1.332: a SessionStart hook in the project ran in
    /// <c>-p</c> mode without the flag and did not run with it).
    /// </summary>
    public static List<string> BuildArguments(ClaudeRunFiles files, string model, string? effort, ClaudeToolAccess? tools = null, ClaudeCodeAccess? code = null)
    {
        if (tools is not null && files.McpConfig is null)
            throw new ArgumentException("Lookup tools need an MCP configuration file.", nameof(files));

        var args = new List<string>
        {
            "-p",
            "--output-format", "json",
            "--model", model,
            "--tools", code is null ? "" : string.Join(",", ClaudeCodeAccess.Tools),
            "--no-session-persistence",
            "--disable-slash-commands",
            "--strict-mcp-config",
            "--setting-sources", "user",
        };
        if (effort is not null)
        {
            args.Add("--effort");
            args.Add(effort);
        }

        if (tools is not null || code is not null)
        {
            // Only what is named here may run: dontAsk refuses everything else instead of asking nobody.
            var allowed = (tools?.AllowedTools ?? Array.Empty<string>())
                .Concat(code is null ? Array.Empty<string>() : ClaudeCodeAccess.AllowRules.Concat(code.ReadAlsoRules()));
            args.Add("--allowedTools");
            args.Add(string.Join(",", allowed));
            args.Add("--max-turns");
            args.Add(Math.Max(tools?.MaxTurns ?? 0, code?.MaxTurns ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        if (code is not null)
        {
            args.Add("--permission-mode");
            args.Add("dontAsk");
            args.Add("--max-budget-usd");
            args.Add(code.MaxBudgetUsd.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture));
            foreach (var folder in code.ReadAlso)
            {
                args.Add("--add-dir");
                args.Add(folder);
            }

            args.Add("--disallowedTools");
            args.Add(string.Join(",", ClaudeCodeAccess.DenyRules()));
        }

        if (tools is not null)
        {
            args.Add("--mcp-config");
            args.Add(files.McpConfig!);
        }

        args.Add("--system-prompt-file");
        args.Add(files.SystemPrompt);
        return args;
    }

    private static readonly char[] ShimBreakers = { '\r', '\n', '"', '%', '&', '|', '<', '>', '^' };

    /// <summary>
    /// A <c>.cmd</c> or <c>.bat</c> launcher is run by cmd.exe, which re-reads the command line: a line break ends it and
    /// <c>% &amp; | &lt; &gt; ^ "</c> change its meaning. Returns the first argument that would not arrive intact, or null
    /// when all are safe (always for a real executable). The run is refused rather than started without its limits.
    /// </summary>
    public static string? UnsafeForLauncher(string executable, IReadOnlyList<string> arguments)
    {
        var extension = Path.GetExtension(executable);
        if (!extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".bat", StringComparison.OrdinalIgnoreCase))
            return null;
        foreach (var argument in arguments)
        {
            if (argument.IndexOfAny(ShimBreakers) >= 0) return argument;
        }

        return null;
    }

    public async Task<ClaudeResult> RunAsync(ClaudeRequest request, CancellationToken cancellationToken = default)
    {
        var model = ClaudeOptions.ResolveModel(request.Model);
        var exe = _locate();
        if (string.IsNullOrEmpty(exe))
        {
            return ClaudeResult.Fail(
                ClaudeErrorKind.NotInstalled,
                "Could not find `claude`. Install Claude Code, or set CSHUBBEN_CLAUDE_PATH to the claude executable.",
                model,
                TimeSpan.Zero);
        }

        Dictionary<string, string>? env = null;
        var token = ClaudeAuth.CleanToken(_token());
        if (token is not null)
        {
            env = new Dictionary<string, string> { [ClaudeAuth.TokenEnvVar] = token };
        }

        ClaudeRunFiles files;
        try
        {
            files = ClaudeRunFiles.Write(request.SystemPrompt, request.Tools?.McpConfigJson());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ClaudeResult.Fail(ClaudeErrorKind.Failed, "Could not write the prompt file for Claude: " + ex.Message, model, TimeSpan.Zero);
        }

        using var runFiles = files;
        var args = BuildArguments(files, model, ClaudeOptions.ResolveEffort(request.Effort), request.Tools, request.Code);
        if (UnsafeForLauncher(exe, args) is not null)
        {
            return ClaudeResult.Fail(
                ClaudeErrorKind.Failed,
                "Claude was not started: " + Path.GetFileName(exe) + " is a script launcher and one of the options would not reach Claude intact, "
                + "so its limits could be lost. Set CSHUBBEN_CLAUDE_PATH to claude.exe.",
                model,
                TimeSpan.Zero);
        }

        // A neutral directory unless code access was asked for; project settings are never loaded (--setting-sources user).
        var process = new ProcessRequest(exe, args, request.UserPrompt, env, request.Timeout)
        {
            WorkingDirectory = request.Code?.Directory ?? Path.GetTempPath(),
        };

        var stopwatch = Stopwatch.StartNew();
        ProcessResult result;
        try
        {
            result = await _process.RunAsync(process, cancellationToken).ConfigureAwait(false);
        }
        catch (Win32Exception)
        {
            return ClaudeResult.Fail(
                ClaudeErrorKind.NotInstalled,
                "Could not start `claude`. Check that the file exists and can run.",
                model,
                stopwatch.Elapsed);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            return ClaudeResult.Fail(ClaudeErrorKind.Failed, "Could not run `claude`: " + SecretRedactor.Scrub(ex.Message, new[] { token }), model, stopwatch.Elapsed);
        }

        var elapsed = stopwatch.Elapsed;
        if (result.TimedOut)
        {
            return ClaudeResult.Fail(
                ClaudeErrorKind.Timeout,
                "Claude did not answer within " + (int)request.Timeout.TotalSeconds + " s.",
                model,
                elapsed);
        }

        var output = ClaudeOutputParser.Parse(result.StdOut);
        if (output is null)
        {
            var detail = ShortText(result.StdErr + " " + result.StdOut, 300, token);
            if (result.ExitCode != 0)
            {
                var message = "claude exited with code " + result.ExitCode + (detail.Length > 0 ? ": " + detail : "");
                return ClaudeAuth.IsAuthError(detail)
                    ? ClaudeResult.Fail(ClaudeErrorKind.AuthFailed, message + "\n" + ClaudeAuth.Hint, model, elapsed)
                    : ClaudeResult.Fail(ClaudeErrorKind.Failed, message, model, elapsed);
            }

            return ClaudeResult.Fail(ClaudeErrorKind.Failed, "claude returned output that could not be read.", model, elapsed);
        }

        if (output.IsError)
        {
            var message = "Claude reported an error: " + ShortText(output.Text, 300, token);
            return ClaudeAuth.IsAuthError(output.Text)
                ? ClaudeResult.Fail(ClaudeErrorKind.AuthFailed, message + "\n" + ClaudeAuth.Hint, model, elapsed)
                : ClaudeResult.Fail(ClaudeErrorKind.Failed, message, model, elapsed);
        }

        var text = output.Text.Trim();
        if (request.KeepOnlyGitHubLinks) text = LinkFilter.StripNonGitHubLinks(text);
        return new ClaudeResult(
            true,
            text,
            output.Model ?? model,
            output.CostUsd,
            output.Duration ?? elapsed,
            ClaudeErrorKind.None,
            null,
            output.InputTokens,
            output.OutputTokens);
    }

    private static string ShortText(string text, int max, string? secret = null)
    {
        text = SecretRedactor.Scrub(text, new[] { secret });
        var collapsed = Regex.Replace(text, @"\s+", " ", RegexOptions.CultureInvariant).Trim();
        return collapsed.Length > max ? collapsed.Substring(0, max) + "…" : collapsed;
    }
}
