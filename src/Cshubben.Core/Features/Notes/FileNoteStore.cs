using System.Text;

namespace Cshubben.Core.Features.Notes;

/// <summary>
/// Notes on disk: one "&lt;id&gt;.md" per note (front matter plus markdown) and attachments in "&lt;id&gt;.files/".
/// A deleted note is moved to ".trash/" in the same folder, where it can be restored for <see cref="TrashDays"/> days
/// (older ones are removed at the next delete). All tasks complete synchronously.
/// The list is kept in memory: the pages ask for it on every render, and reading every file each time made typing slow
/// with a few hundred notes. It is read again after a change made through this store, and when the folder looks different
/// (a note edited in another program, a sync client), which is checked at most every <see cref="ExternalCheckEvery"/>.
/// </summary>
public sealed class FileNoteStore : INoteStore
{
    /// <summary>How long a deleted note is kept in the trash folder.</summary>
    public const int TrashDays = 30;

    private const string TrashFolder = ".trash";
    private static readonly UTF8Encoding Utf8 = new(false);
    private readonly string _root;
    private readonly Func<DateTimeOffset> _now;
    private readonly object _gate = new();
    private long _version;

    public FileNoteStore(string rootDirectory, Func<DateTimeOffset>? clock = null)
    {
        _root = Path.GetFullPath(rootDirectory);
        _now = clock ?? (() => DateTimeOffset.UtcNow);
        Directory.CreateDirectory(_root);
    }

    public string RootDirectory => _root;

    /// <summary>How often the folder is looked at for changes made outside the app. Zero checks on every call.</summary>
    public TimeSpan ExternalCheckEvery { get; init; } = TimeSpan.FromSeconds(1);

    private IReadOnlyList<Note>? _list;
    private string _listStamp = string.Empty;
    private long _listCheckedAt;

    public long Version => Interlocked.Read(ref _version);

    public event Action? Changed;

    public Task<IReadOnlyList<Note>> ListAsync() => Run<IReadOnlyList<Note>>(() =>
    {
        lock (_gate)
        {
            var at = Environment.TickCount64;
            if (_list is not null && at - _listCheckedAt < ExternalCheckEvery.TotalMilliseconds) return _list;

            var stamp = FolderStamp();
            if (_list is null || !string.Equals(stamp, _listStamp, StringComparison.Ordinal))
            {
                var notes = new List<Note>();
                var complete = true;
                foreach (var file in Directory.GetFiles(_root, "*.md"))
                {
                    var id = Path.GetFileNameWithoutExtension(file)!;
                    if (!NoteNames.IsValidId(id)) continue;
                    try
                    {
                        var note = Load(id, file);
                        if (note is not null) notes.Add(note);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // One file that cannot be read right now (locked by a sync client or a scanner) must not hide all the others.
                        complete = false;
                    }
                }

                _list = notes.OrderByDescending(n => n.UpdatedAt).ThenBy(n => n.Id, StringComparer.Ordinal).ToList();
                // A list with a note missing is read again at the next check: releasing a lock does not change the folder's stamp.
                _listStamp = complete ? stamp : "incomplete";
            }

            _listCheckedAt = at;
            return _list;
        }
    });

    /// <summary>
    /// What the folder looks like without opening a file: name, time and size of every note, and name and time of every
    /// attachment folder (its time changes when a file is added or removed). One directory listing.
    /// </summary>
    private string FolderStamp()
    {
        var parts = new List<string>();
        foreach (var entry in new DirectoryInfo(_root).EnumerateFileSystemInfos())
        {
            if (entry is FileInfo file && file.Extension.Equals(".md", StringComparison.OrdinalIgnoreCase))
                parts.Add(file.Name + "|" + file.LastWriteTimeUtc.Ticks + "|" + file.Length);
            else if (entry is DirectoryInfo dir && dir.Extension.Equals(".files", StringComparison.OrdinalIgnoreCase))
                parts.Add(dir.Name + "|" + dir.LastWriteTimeUtc.Ticks);
        }

        parts.Sort(StringComparer.Ordinal);
        return string.Join("\n", parts);
    }

    public Task<Note?> GetAsync(string id) => Run(() =>
    {
        NoteNames.RequireId(id);
        lock (_gate) return Load(id, NotePath(id));
    });

    public Task SaveAsync(Note note) => Run(() =>
    {
        NoteNames.RequireId(note.Id);
        var path = NotePath(note.Id);
        var temp = path + ".tmp";
        lock (_gate)
        {
            File.WriteAllText(temp, NoteFormat.Serialize(note), Utf8);
            File.Move(temp, path, true);
        }
        Bump();
    });

    public Task DeleteAsync(string id) => Run(() =>
    {
        NoteNames.RequireId(id);
        lock (_gate)
        {
            var path = NotePath(id);
            var dir = FilesPath(id);
            if (!File.Exists(path) && !Directory.Exists(dir)) return;

            var trash = Path.Combine(_root, TrashFolder);
            Directory.CreateDirectory(trash);
            PurgeTrash(trash);

            // An earlier deleted copy with this id (deleted, restored, deleted again) is replaced.
            var trashedNote = Path.Combine(trash, id + ".md");
            var trashedFiles = Path.Combine(trash, id + ".files");
            if (File.Exists(trashedNote)) File.Delete(trashedNote);
            if (Directory.Exists(trashedFiles)) Directory.Delete(trashedFiles, true);

            if (File.Exists(path))
            {
                File.Move(path, trashedNote);
                File.SetLastWriteTimeUtc(trashedNote, _now().UtcDateTime); // when it was deleted, for the purge
            }
            if (Directory.Exists(dir)) Directory.Move(dir, trashedFiles);
        }
        Bump();
    });

    public Task<bool> RestoreAsync(string id) => Run(() =>
    {
        NoteNames.RequireId(id);
        lock (_gate)
        {
            var trash = Path.Combine(_root, TrashFolder);
            var trashedNote = Path.Combine(trash, id + ".md");
            var path = NotePath(id);
            if (!File.Exists(trashedNote) || File.Exists(path)) return false;

            File.Move(trashedNote, path);
            var trashedFiles = Path.Combine(trash, id + ".files");
            var dir = FilesPath(id);
            if (Directory.Exists(trashedFiles) && !Directory.Exists(dir)) Directory.Move(trashedFiles, dir);
        }
        Bump();
        return true;
    });

    /// <summary>Removes deleted notes (and their attachments) that have been in the trash longer than <see cref="TrashDays"/>.</summary>
    private void PurgeTrash(string trash)
    {
        var cutoff = _now().UtcDateTime.AddDays(-TrashDays);
        foreach (var file in Directory.GetFiles(trash, "*.md"))
        {
            if (File.GetLastWriteTimeUtc(file) >= cutoff) continue;
            var files = Path.Combine(trash, Path.GetFileNameWithoutExtension(file) + ".files");
            try
            {
                File.Delete(file);
                if (Directory.Exists(files)) Directory.Delete(files, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A locked file stays until the next delete; it must not stop this one.
            }
        }
    }

    public Task AddAttachmentAsync(string noteId, string fileName, Stream content) => Run(() =>
    {
        NoteNames.RequireId(noteId);
        NoteNames.RequireFileName(fileName);
        lock (_gate)
        {
            if (!File.Exists(NotePath(noteId))) throw new FileNotFoundException("The note does not exist.", noteId);
            var dir = FilesPath(noteId);
            Directory.CreateDirectory(dir);
            var target = SafeChild(dir, fileName);
            using var output = new FileStream(target, FileMode.Create, FileAccess.Write);
            content.CopyTo(output);
        }
        Bump();
    });

    public Task RemoveAttachmentAsync(string noteId, string fileName) => Run(() =>
    {
        NoteNames.RequireId(noteId);
        NoteNames.RequireFileName(fileName);
        lock (_gate)
        {
            var target = SafeChild(FilesPath(noteId), fileName);
            if (File.Exists(target)) File.Delete(target);
        }
        Bump();
    });

    public Task<string> OpenAttachmentPathAsync(string noteId, string fileName) => Run(() =>
    {
        NoteNames.RequireId(noteId);
        NoteNames.RequireFileName(fileName);
        var target = SafeChild(FilesPath(noteId), fileName);
        if (!File.Exists(target)) throw new FileNotFoundException("The attachment does not exist.", fileName);
        return target;
    });

    private string NotePath(string id) => Path.Combine(_root, id + ".md");

    private string FilesPath(string id) => Path.Combine(_root, id + ".files");

    /// <summary>Combines folder and name and double-checks that the result stays inside the folder.</summary>
    private static string SafeChild(string directory, string fileName)
    {
        var dir = Path.GetFullPath(directory);
        var full = Path.GetFullPath(Path.Combine(dir, fileName));
        var prefix = dir.EndsWith(Path.DirectorySeparatorChar) ? dir : dir + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.Ordinal))
            throw new ArgumentException("Invalid attachment file name.", nameof(fileName));
        return full;
    }

    private Note? Load(string id, string path)
    {
        if (!File.Exists(path)) return null;
        var text = File.ReadAllText(path, Utf8);
        var modified = new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero);
        var note = NoteFormat.Parse(id, text, modified);
        var dir = FilesPath(id);
        if (!Directory.Exists(dir)) return note;
        var names = Directory.GetFiles(dir)
            .Select(f => Path.GetFileName(f)!)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return note with { Attachments = names };
    }

    private void Bump()
    {
        lock (_gate) _list = null;
        Interlocked.Increment(ref _version);
        Changed?.Invoke();
    }

    private static Task Run(Action action)
    {
        try
        {
            action();
            return Task.CompletedTask;
        }
        catch (Exception ex)
        {
            return Task.FromException(ex);
        }
    }

    private static Task<T> Run<T>(Func<T> func)
    {
        try
        {
            return Task.FromResult(func());
        }
        catch (Exception ex)
        {
            return Task.FromException<T>(ex);
        }
    }
}
