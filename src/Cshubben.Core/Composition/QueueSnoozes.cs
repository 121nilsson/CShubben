using System.Text.Json;

namespace Cshubben.Core.Composition;

/// <summary>
/// Things the user pushed off the "Do next" queue until later, kept in one JSON file (key of the item to the time it comes back).
/// A snoozed item is hidden, not dismissed: it returns when its time has passed. Tolerant of a missing or damaged file; a store without a path
/// lives in memory only (the demo). Never throws on read.
/// </summary>
public sealed class QueueSnoozeStore
{
    public const int MaxEntries = 500;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly string? _path;
    private readonly object _gate = new();
    private Dictionary<string, DateTimeOffset>? _until;

    public QueueSnoozeStore(string? path) => _path = path;

    public static string DefaultPath(string dataDirectory) => Path.Combine(dataDirectory, "queue-snoozes.json");

    /// <summary>Tomorrow at 08:00 in <paramref name="zone"/>, whatever the time is now.</summary>
    public static DateTimeOffset TomorrowMorning(DateTimeOffset now, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(now, zone);
        var date = local.Date.AddDays(1).AddHours(8);
        return new DateTimeOffset(date, zone.GetUtcOffset(date));
    }

    public bool IsSnoozed(string key, DateTimeOffset now)
    {
        lock (_gate) return Load().TryGetValue(key, out var until) && until > now;
    }

    /// <summary>Hides <paramref name="key"/> until <paramref name="until"/>. Old entries that have passed are dropped on the way.</summary>
    public void Snooze(string key, DateTimeOffset until, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        lock (_gate)
        {
            var map = Load();
            foreach (var old in map.Where(p => p.Value <= now).Select(p => p.Key).ToList()) map.Remove(old);
            map[key] = until;
            if (map.Count > MaxEntries)
                foreach (var drop in map.OrderBy(p => p.Value).Take(map.Count - MaxEntries).Select(p => p.Key).ToList()) map.Remove(drop);
            Save(map);
        }
    }

    /// <summary>Brings everything back at once.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _until = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
            Save(_until);
        }
    }

    /// <summary>The items that are not snoozed right now.</summary>
    public IReadOnlyList<NeedItem> Filter(IReadOnlyList<NeedItem> items, DateTimeOffset now)
    {
        lock (_gate)
        {
            var map = Load();
            return items.Where(i => !(map.TryGetValue(i.Key, out var until) && until > now)).ToList();
        }
    }

    private Dictionary<string, DateTimeOffset> Load()
    {
        if (_until is not null) return _until;
        _until = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        if (_path is null) return _until;
        try
        {
            if (File.Exists(_path))
            {
                var read = JsonSerializer.Deserialize<Dictionary<string, DateTimeOffset>>(File.ReadAllText(_path), Json);
                if (read is not null) foreach (var pair in read) _until[pair.Key] = pair.Value;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            _until = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        }

        return _until;
    }

    private void Save(Dictionary<string, DateTimeOffset> map)
    {
        if (_path is null) return;
        var folder = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);
        var text = JsonSerializer.Serialize(map, Json);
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
}
