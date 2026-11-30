namespace Cshubben.Core.Shared;

/// <summary>
/// The line under an answer that says whether Claude could look things up and what it did. Three different situations look the same
/// without it ("no lookups"): the tools could not start, Claude Code never connected to them, or Claude could have used them and did not.
/// </summary>
public static class ToolStatus
{
    /// <summary>
    /// Null when no tools were tried (demo, nothing bound). <paramref name="callsText"/> is the description of the lookups that were made, when there were any.
    /// </summary>
    /// <param name="attempted">The app tried to offer lookup tools in this run.</param>
    /// <param name="startFailure">Why the local tool server could not start; null when it did.</param>
    /// <param name="connections">How many requests the tool server got from Claude Code.</param>
    public static string? Describe(bool attempted, string? startFailure, int connections, string? callsText)
    {
        if (!attempted) return null;
        if (startFailure is not null) return "Lookup tools were not available: " + startFailure + " Claude only saw what the app gave it.";
        if (!string.IsNullOrEmpty(callsText)) return callsText;
        if (connections <= 0)
            return "Lookup tools were offered, but Claude Code never connected to them, so Claude could not look anything up. Check that your Claude Code accepts --mcp-config with an http server.";
        return "Claude could look things up and chose not to.";
    }
}
