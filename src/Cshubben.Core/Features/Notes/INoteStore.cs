namespace Cshubben.Core.Features.Notes;

/// <summary>
/// Storage for notes. Implementations in this repo complete their tasks synchronously (local disk or memory),
/// which lets UI code read the result of an already completed task without blocking.
/// </summary>
public interface INoteStore
{
    /// <summary>Increases on every change. Cheap to poll from the UI.</summary>
    long Version { get; }

    /// <summary>Raised after every change, possibly on any thread.</summary>
    event Action? Changed;

    /// <summary>All notes, most recently updated first.</summary>
    Task<IReadOnlyList<Note>> ListAsync();

    Task<Note?> GetAsync(string id);

    /// <summary>Creates or replaces a note. Attachments are managed only through AddAttachmentAsync.</summary>
    Task SaveAsync(Note note);

    /// <summary>Removes the note and its attachments from the list. They are kept aside so <see cref="RestoreAsync"/> can bring them back.</summary>
    Task DeleteAsync(string id);

    /// <summary>
    /// Brings back a deleted note with its attachments. False when there is nothing kept for this id, or when a note
    /// with the id exists again (nothing is overwritten).
    /// </summary>
    Task<bool> RestoreAsync(string id);

    /// <summary>Stores a file next to the note. The file name must be a plain name without folders.</summary>
    Task AddAttachmentAsync(string noteId, string fileName, Stream content);

    /// <summary>Deletes one attached file. Removing a file that is not there is not an error.</summary>
    Task RemoveAttachmentAsync(string noteId, string fileName);

    /// <summary>A local file path for the attachment, suitable for opening in the default app.</summary>
    Task<string> OpenAttachmentPathAsync(string noteId, string fileName);
}
