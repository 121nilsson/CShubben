namespace Cshubben.Core.Features.Notes;

/// <summary>
/// The text in the note editor compared with the note as stored. The editor saves by itself (a pause in typing,
/// opening another note, leaving the page), so these rules decide when there is something to save and what is written.
/// </summary>
public static class NoteDraft
{
    /// <summary>How long typing must pause before the draft is saved.</summary>
    public static readonly TimeSpan AutosaveDelay = TimeSpan.FromMilliseconds(1200);

    /// <summary>The title as it is stored: trimmed, and "Untitled" when empty.</summary>
    public static string TitleOf(string title)
    {
        var trimmed = title.Trim();
        return trimmed.Length == 0 ? "Untitled" : trimmed;
    }

    /// <summary>
    /// True when saving would change the stored note. Titles are compared as stored, so an empty title box on an
    /// "Untitled" note, or spaces around the title, are not a change (and never cause a save on their own).
    /// </summary>
    public static bool IsDirty(Note saved, string title, string body, string tagsText) =>
        !string.Equals(TitleOf(title), TitleOf(saved.Title), StringComparison.Ordinal)
        || !string.Equals(body, saved.Body, StringComparison.Ordinal)
        || !NoteSearch.ParseTags(tagsText).SequenceEqual(saved.Tags);

    /// <summary>The note to store for this draft. Links, attachments and the pin are kept from the stored note.</summary>
    public static Note Apply(Note saved, string title, string body, string tagsText, DateTimeOffset now) =>
        saved with
        {
            Title = TitleOf(title),
            Body = body,
            Tags = NoteSearch.ParseTags(tagsText),
            UpdatedAt = now,
        };
}
