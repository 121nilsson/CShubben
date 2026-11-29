using System.Globalization;

namespace Cshubben.Core.Features.Errors;

/// <summary>The text of a note about an analysis. The app turns it into a note (features do not reference each other).</summary>
public sealed record ErrorNoteDraft(string Title, string Body, IReadOnlyList<string> Tags);

/// <summary>
/// The note made from a saved error analysis: Claude's answer plus what it was based on, so the note can be judged later
/// ("was it right?") without the app. Pure; the text of the answer was already redacted before it went to Claude.
/// </summary>
public static class ErrorNote
{
    public static ErrorNoteDraft Build(
        string app, ErrorGroup group, string answer, string basis, string? lookups, string model, DateTimeOffset at)
    {
        var title = "Error: " + Cut(group.Title, 80) + " (" + app + ")";
        var lines = new List<string>
        {
            answer.Trim(),
            "",
            "---",
            "Application: " + app,
            "Error: " + group.Title,
            "Seen: " + group.Count.ToString(CultureInfo.InvariantCulture) + " times, first " + Utc(group.FirstSeen) + ", last " + Utc(group.LastSeen) + " (UTC)",
            "Analysed: " + Utc(at) + " (UTC)" + (model.Length > 0 ? " by " + model : ""),
            "Based on: " + basis,
        };
        if (!string.IsNullOrWhiteSpace(lookups)) lines.Add(lookups!);

        return new ErrorNoteDraft(title, string.Join("\n", lines), new[] { "claude", "errors" });
    }

    private static string Utc(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    private static string Cut(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";
}
