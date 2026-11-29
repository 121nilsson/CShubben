using System.Text.Json;
using System.Text.Json.Nodes;

namespace Cshubben.Core.Features.Errors;

/// <summary>
/// The MCP side of <see cref="ErrorToolSet"/>: turns one JSON-RPC message into the answer to send back (initialize, ping,
/// tools/list, tools/call). Notifications get no answer (null). Pure apart from the tool set, so it is tested without a socket.
/// </summary>
public static class ErrorToolProtocol
{
    private const string FallbackVersion = "2025-06-18";

    public static async Task<string?> HandleAsync(string body, ErrorToolSet tools, CancellationToken cancellationToken)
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
                    ["serverInfo"] = new JsonObject { ["name"] = "cshubben", ["version"] = "1" },
                });
            }
            case "ping":
                return Result(id, new JsonObject());
            case "tools/list":
            {
                var list = new JsonArray();
                foreach (var tool in ErrorToolSet.Definitions)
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
