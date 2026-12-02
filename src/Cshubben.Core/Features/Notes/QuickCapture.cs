namespace Cshubben.Core.Features.Notes;

public enum CaptureKind { Note, Idea }

/// <summary>
/// Turns a line typed in the start page's capture bar into a note. Pure. The first line (trimmed, at most <see cref="MaxTitle"/> characters)
/// is the title and the whole text is the body; an idea gets the "idea" tag so the Notes page can filter on it.
/// Anything that looks like a pull request or Linear reference ("acme/api#12", "ENG-42") becomes a link.
/// </summary>
public static class QuickCapture
{
    public const int MaxTitle = 60;
    public const string IdeaTag = "idea";

    /// <summary>Null when there is nothing but whitespace.</summary>
    public static Note? ToNote(string? text, CaptureKind kind, DateTimeOffset now)
    {
        var body = (text ?? "").Trim();
        if (body.Length == 0) return null;

        var firstLine = body.Split('\n', 2)[0].Trim();
        var title = firstLine.Length <= MaxTitle ? firstLine : firstLine[..(MaxTitle - 1)].TrimEnd() + "…";
        var links = body
            .Split([' ', '\n', '\r', '\t', ',', ';', '(', ')'], StringSplitOptions.RemoveEmptyEntries)
            .Select(w => w.TrimEnd('.', ':', '!', '?'))
            .Select(w => NoteLink.Parse(w))
            .Where(l => l.Kind is NoteLinkKind.Pr or NoteLinkKind.Issue)
            .DistinctBy(l => l.Target, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return Note.Create(title, body, kind == CaptureKind.Idea ? [IdeaTag] : null, links, false, now);
    }
}
