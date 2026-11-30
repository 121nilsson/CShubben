using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cshubben.Core.Features.Notifications;

/// <summary>A notification that was shown, kept so it can be read again after the toast is gone.</summary>
/// <param name="Url">What a click opens (a pull request, or the Errors page on one application); null when it only brings the app forward.</param>
/// <param name="Kind">The kind for a single-event notification; null for a digest or a test.</param>
/// <param name="Count">How many events the notification stands for.</param>
public sealed record HistoryEntry(DateTimeOffset At, string Title, string Body, string? Url, NotificationKind? Kind, int Count);

/// <summary>
/// The last <see cref="MaxEntries"/> notifications in one JSON file, with when the user last looked at them (so a badge can say how many are new).
/// Tolerant of a missing or damaged file; a store without a path lives in memory (the demo). A failed write is reported to the caller.
/// </summary>
public sealed class NotificationHistoryStore
{
    public const int MaxEntries = 200;

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
    };

    private sealed class HistoryFile
    {
        public DateTimeOffset SeenAt { get; set; }

        public List<HistoryEntry> Items { get; set; } = new();
    }

    private readonly string? _path;
    private readonly object _gate = new();
    private HistoryFile? _file;

    public NotificationHistoryStore(string? path) => _path = path;

    public static string DefaultPath(string dataDirectory) => Path.Combine(dataDirectory, "notification-history.json");

    public void Add(ToastMessage message, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(message);
        lock (_gate)
        {
            var file = Load();
            file.Items.Add(new HistoryEntry(at, message.Title, message.Body, message.Url, message.Kind, message.Count));
            if (file.Items.Count > MaxEntries) file.Items.RemoveRange(0, file.Items.Count - MaxEntries);
            Save(file);
        }
    }

    /// <summary>Newest first.</summary>
    public IReadOnlyList<HistoryEntry> Recent(int max = MaxEntries)
    {
        lock (_gate) return Load().Items.OrderByDescending(i => i.At).Take(max).ToList();
    }

    /// <summary>How many were shown after the user last looked.</summary>
    public int UnreadCount()
    {
        lock (_gate)
        {
            var file = Load();
            return file.Items.Count(i => i.At > file.SeenAt);
        }
    }

    /// <summary>When the user last looked, to mark what is new in the list.</summary>
    public DateTimeOffset SeenAt()
    {
        lock (_gate) return Load().SeenAt;
    }

    public void MarkAllSeen(DateTimeOffset now)
    {
        lock (_gate)
        {
            var file = Load();
            if (file.SeenAt >= now) return;
            file.SeenAt = now;
            Save(file);
        }
    }

    public void Clear(DateTimeOffset now)
    {
        lock (_gate)
        {
            var file = Load();
            file.Items.Clear();
            file.SeenAt = now;
            Save(file);
        }
    }

    private HistoryFile Load()
    {
        if (_file is not null) return _file;
        _file = new HistoryFile();
        if (_path is null) return _file;
        try
        {
            if (File.Exists(_path))
            {
                var read = JsonSerializer.Deserialize<HistoryFile>(File.ReadAllText(_path), Json);
                if (read?.Items is not null)
                {
                    read.Items = read.Items.Where(i => i is not null && i.Title is not null && i.Body is not null).ToList();
                    _file = read;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            _file = new HistoryFile();
        }

        return _file;
    }

    private void Save(HistoryFile file)
    {
        if (_path is null) return;
        var folder = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);
        var text = JsonSerializer.Serialize(file, Json);
        var temp = _path + ".tmp";
        File.WriteAllText(temp, text);
        try
        {
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            File.WriteAllText(_path, text);
            try { File.Delete(temp); } catch (Exception) { /* a leftover temp file is harmless */ }
        }
    }

    /// <summary>"Today", "Yesterday" or the date, for the groups of the list.</summary>
    public static string DayLabel(DateTimeOffset at, DateTimeOffset now, TimeZoneInfo zone)
    {
        var day = TimeZoneInfo.ConvertTime(at, zone).Date;
        var today = TimeZoneInfo.ConvertTime(now, zone).Date;
        if (day == today) return "Today";
        if (day == today.AddDays(-1)) return "Yesterday";
        return day.ToString("d MMMM yyyy", CultureInfo.InvariantCulture);
    }
}
