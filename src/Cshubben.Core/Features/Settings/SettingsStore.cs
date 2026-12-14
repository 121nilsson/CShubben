using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cshubben.Core.Features.Settings;

/// <summary>Why the settings file could not be used at start.</summary>
public enum SettingsLoadProblem
{
    /// <summary>The file is there but is not valid settings JSON.</summary>
    Damaged,

    /// <summary>The file is there but could not be opened (locked, no access).</summary>
    Unreadable,
}

/// <summary>What happened to the settings file at start, in words for the user, and where its content was kept.</summary>
public sealed record SettingsLoadIssue(SettingsLoadProblem Problem, string Message, string? KeptCopy);

/// <summary>
/// Where the app settings live. Load never throws: a missing, damaged or unreadable file gives the defaults, and
/// <see cref="LoadIssue"/> then says so (a missing file is not a problem).
/// </summary>
public interface ISettingsStore
{
    AppSettings Load();

    void Save(AppSettings settings);

    /// <summary>Set by <see cref="Load"/> when a file was there but its settings could not be used.</summary>
    SettingsLoadIssue? LoadIssue => null;
}

/// <summary>
/// Settings in one JSON file, written atomically (temp file, then move). A file that cannot be used is never lost: the
/// defaults it is replaced with would otherwise be saved over it at the first change (followed repos, mutes, folders, all
/// gone without a word). A damaged file is copied aside when it is read; an unreadable one just before it is saved over.
/// </summary>
public sealed class FileSettingsStore : ISettingsStore
{
    /// <summary>How many copies of each kind are kept next to the settings file.</summary>
    public const int KeepCopies = 5;

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        PropertyNameCaseInsensitive = true,
    };

    private readonly string _path;
    private readonly Func<DateTimeOffset> _clock;
    private bool _copyBeforeSave;

    public FileSettingsStore(string path, Func<DateTimeOffset>? clock = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        _path = path;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public static string DefaultPath(string dataDirectory) => Path.Combine(dataDirectory, "settings.json");

    public string FilePath => _path;

    public SettingsLoadIssue? LoadIssue { get; private set; }

    public AppSettings Load()
    {
        LoadIssue = null;
        _copyBeforeSave = false;
        string json;
        try
        {
            if (!File.Exists(_path)) return new AppSettings();
            json = ReadWithRetry();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _copyBeforeSave = true;
            LoadIssue = new SettingsLoadIssue(SettingsLoadProblem.Unreadable,
                "The settings file could not be opened (" + ex.Message.Trim() + "), so the defaults are in use. "
                + "It is copied aside before a change is saved over it.", null);
            return new AppSettings();
        }

        try
        {
            if (JsonSerializer.Deserialize<AppSettings>(json, Options) is { } loaded) return loaded.Sanitized();
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            // Reported below, together with a file that holds only "null".
        }

        // An empty file has nothing worth keeping.
        var kept = string.IsNullOrWhiteSpace(json) ? null : KeepCopy("damaged");
        LoadIssue = new SettingsLoadIssue(SettingsLoadProblem.Damaged,
            "The settings file is damaged and could not be read, so the defaults are in use."
            + (kept is null ? "" : " Its content was kept as " + Path.GetFileName(kept) + " in the same folder."),
            kept);
        return new AppSettings();
    }

    public void Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        if (_copyBeforeSave)
        {
            // The file could not be read at start, so what is about to be written does not come from it.
            _copyBeforeSave = false;
            if (File.Exists(_path) && KeepCopy("unread") is { } kept && LoadIssue is { } issue)
                LoadIssue = issue with { KeptCopy = kept };
        }

        var temp = _path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(settings.Sanitized(), Options));
        File.Move(temp, _path, overwrite: true);
    }

    /// <summary>A sync client or scanner may hold the file for a moment, so a failed read is tried again.</summary>
    private string ReadWithRetry()
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return File.ReadAllText(_path);
            }
            catch (IOException) when (attempt < 3)
            {
                Thread.Sleep(60 * attempt);
            }
        }
    }

    /// <summary>
    /// Copies the settings file to <c>settings.&lt;kind&gt;-&lt;time&gt;.json</c> beside it and returns the copy. The same content
    /// is not copied twice (a damaged file stays until the next save, so every start would add one). Null when it failed.
    /// </summary>
    private string? KeepCopy(string kind)
    {
        try
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(_path))!;
            var stem = Path.GetFileNameWithoutExtension(_path) + "." + kind + "-";
            var existing = new DirectoryInfo(directory).GetFiles(stem + "*.json").OrderByDescending(f => f.Name, StringComparer.Ordinal).ToList();
            var bytes = File.ReadAllBytes(_path);
            if (existing.Count > 0 && existing[0].Length == bytes.Length && File.ReadAllBytes(existing[0].FullName).AsSpan().SequenceEqual(bytes))
                return existing[0].FullName;

            var stamp = _clock().ToUniversalTime().ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
            var copy = Path.Combine(directory, stem + stamp + ".json");
            for (var n = 2; File.Exists(copy); n++)
                copy = Path.Combine(directory, stem + stamp + "-" + n.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".json");
            File.WriteAllBytes(copy, bytes);
            foreach (var old in existing.Skip(KeepCopies - 1))
            {
                try
                {
                    old.Delete();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Left for next time.
                }
            }

            return copy;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }
}

/// <summary>Keeps settings in memory only. Used for demo mode and tests.</summary>
public sealed class InMemorySettingsStore : ISettingsStore
{
    private AppSettings _current;

    public InMemorySettingsStore(AppSettings? initial = null)
    {
        _current = initial ?? new AppSettings();
    }

    public AppSettings Load() => _current;

    public void Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _current = settings.Sanitized();
    }
}
