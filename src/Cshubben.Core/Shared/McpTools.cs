using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Cshubben.Core.Shared;

/// <summary>A tool Claude may call: its name, what it does and the JSON schema of its arguments.</summary>
public sealed record ToolDefinition(string Name, string Description, string InputSchema);

/// <summary>The answer of a tool call. Errors are told to Claude as text so it can carry on without the lookup.</summary>
public sealed record ToolResult(string Text, bool IsError);

/// <summary>One lookup Claude made, for the line under the answer.</summary>
public sealed record ToolCallRecord(string Tool, string Summary, int Chars, bool IsError);

/// <summary>A file read from a repository.</summary>
public sealed record RepoFile(string Path, string Text);

/// <summary>One entry of a repository folder.</summary>
public sealed record RepoTreeEntry(string Name, bool IsDirectory);

/// <summary>A set of tools served over MCP (see <see cref="McpProtocol"/>). Reads only.</summary>
public interface IMcpToolSet
{
    IReadOnlyList<ToolDefinition> Tools { get; }

    Task<ToolResult> CallAsync(string name, JsonElement arguments, CancellationToken cancellationToken);
}

/// <summary>
/// Counts the lookups of one run and enforces the limits: number of lookups, characters per answer and characters in total.
/// A refused lookup is still recorded, so the line under the answer shows it.
/// </summary>
public sealed class ToolLedger
{
    private readonly object _gate = new();
    private readonly List<ToolCallRecord> _calls = new();
    private readonly int _maxCalls;
    private readonly int _maxResultChars;
    private readonly int _maxTotalChars;
    private int _totalChars;

    public ToolLedger(int maxCalls, int maxResultChars, int maxTotalChars)
    {
        _maxCalls = maxCalls;
        _maxResultChars = maxResultChars;
        _maxTotalChars = maxTotalChars;
    }

    public IReadOnlyList<ToolCallRecord> Calls
    {
        get
        {
            lock (_gate) return _calls.ToList();
        }
    }

    /// <summary>Why the next lookup is refused (told to Claude), or null when it may go ahead.</summary>
    public string? Refusal()
    {
        lock (_gate)
        {
            if (_calls.Count >= _maxCalls)
                return "The lookup budget is used up (" + _maxCalls.ToString(CultureInfo.InvariantCulture) + " lookups). Answer with what you have and say what is still open.";
            if (_totalChars >= _maxTotalChars)
                return "The lookups have returned as much text as is allowed. Answer with what you have and say what is still open.";
        }

        return null;
    }

    /// <summary>Cuts the answer to the size limit and records the call.</summary>
    public ToolResult Record(string tool, string summary, ToolResult result)
    {
        var text = result.Text.Length <= _maxResultChars ? result.Text : result.Text[.._maxResultChars] + "\n[cut]";
        lock (_gate)
        {
            _totalChars += text.Length;
            _calls.Add(new ToolCallRecord(tool, summary, text.Length, result.IsError));
        }

        return result with { Text = text };
    }
}

/// <summary>Reading tool arguments and shaping file text the same way for every tool set.</summary>
public static class ToolArgs
{
    public const int MaxFileLines = 400;
    public const int DefaultFileLines = 200;

    public static string? Str(JsonElement args, string name)
    {
        var value = JsonRead.Str(args, name)?.Trim();
        return string.IsNullOrEmpty(value) ? null : value;
    }

    public static int Int(JsonElement args, string name, int fallback, int min, int max)
    {
        if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n))
            return (int)Math.Clamp(n, min, max);
        return Math.Clamp(fallback, min, max);
    }

    public static string Cut(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";

    /// <summary>The path with forward slashes and no leading slash; null when it tries to leave the repository.</summary>
    public static string? CleanPath(string? path)
    {
        if (path is null) return null;
        var parts = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Any(p => p == ".." || p == ".")) return null;
        var clean = string.Join("/", parts);
        return clean.Length <= 300 ? clean : null;
    }

    /// <summary>A window of a file with line numbers, as the arguments start_line and end_line ask for it (at most 400 lines).</summary>
    public static string Numbered(RepoFile file, string label, string repo, JsonElement args)
    {
        var all = file.Text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var start = Int(args, "start_line", 1, 1, Math.Max(1, all.Length));
        var end = Int(args, "end_line", start + DefaultFileLines - 1, start, int.MaxValue);
        end = Math.Min(Math.Min(end, start + MaxFileLines - 1), all.Length);

        var width = end.ToString(CultureInfo.InvariantCulture).Length;
        var sb = new StringBuilder();
        sb.Append(file.Path).Append(" at ").Append(label).Append(" (").Append(repo).Append("), lines ")
            .Append(start.ToString(CultureInfo.InvariantCulture)).Append('-').Append(end.ToString(CultureInfo.InvariantCulture))
            .Append(" of ").Append(all.Length.ToString(CultureInfo.InvariantCulture)).Append(":\n");
        for (var i = start; i <= end; i++)
            sb.Append(i.ToString(CultureInfo.InvariantCulture).PadLeft(width)).Append(" | ").Append(all[i - 1]).Append('\n');
        if (end < all.Length) sb.Append('(').Append((all.Length - end).ToString(CultureInfo.InvariantCulture)).Append(" more lines; ask with start_line.)\n");
        return sb.ToString();
    }
}

/// <summary>
/// Turns one JSON-RPC message into the answer to send back (initialize, ping, tools/list, tools/call). Notifications get no
/// answer (null). Pure apart from the tool set, so it is tested without a socket.
/// </summary>
public static class McpProtocol
{
    private const string FallbackVersion = "2025-06-18";

    public static async Task<string?> HandleAsync(string body, IMcpToolSet tools, string serverName, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tools);

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(body);
        }
        catch (JsonException)
        {
            return Error(null, -32700, "Parse error");
        }

        if (root is not JsonObject message) return Error(null, -32600, "Invalid request");

        var id = message["id"]?.DeepClone();
        var method = message["method"]?.GetValue<string>();
        if (method is null) return null; // a response to us, nothing to answer
        if (id is null) return null; // a notification (for example notifications/initialized)

        switch (method)
        {
            case "initialize":
            {
                var asked = message["params"]?["protocolVersion"]?.GetValue<string>();
                return Result(id, new JsonObject
                {
                    ["protocolVersion"] = asked ?? FallbackVersion,
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                    ["serverInfo"] = new JsonObject { ["name"] = serverName, ["version"] = "1" },
                });
            }
            case "ping":
                return Result(id, new JsonObject());
            case "tools/list":
            {
                var list = new JsonArray();
                foreach (var tool in tools.Tools)
                {
                    list.Add(new JsonObject
                    {
                        ["name"] = tool.Name,
                        ["description"] = tool.Description,
                        ["inputSchema"] = JsonNode.Parse(tool.InputSchema),
                    });
                }

                return Result(id, new JsonObject { ["tools"] = list });
            }
            case "tools/call":
            {
                var name = message["params"]?["name"]?.GetValue<string>();
                if (string.IsNullOrEmpty(name)) return Error(id, -32602, "Missing tool name");
                var args = message["params"]?["arguments"] ?? new JsonObject();
                using var doc = JsonDocument.Parse(args.ToJsonString());
                var result = await tools.CallAsync(name, doc.RootElement.Clone(), cancellationToken).ConfigureAwait(false);
                return Result(id, new JsonObject
                {
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = result.Text }),
                    ["isError"] = result.IsError,
                });
            }
            default:
                return Error(id, -32601, "Method not found");
        }
    }

    private static string Result(JsonNode id, JsonNode result) =>
        new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result }.ToJsonString();

    private static string Error(JsonNode? id, int code, string text) =>
        new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["error"] = new JsonObject { ["code"] = code, ["message"] = text },
        }.ToJsonString();
}
