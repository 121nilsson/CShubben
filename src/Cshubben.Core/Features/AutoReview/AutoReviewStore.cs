using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cshubben.Core.Features.AutoReview;

/// <summary>
/// The automatic reviews made so far, in one JSON file (newest <see cref="MaxRecords"/>), one record per request. Tolerant of a
/// missing or damaged file; a store without a path lives in memory (the demo and tests). A failed write is reported to the caller,
/// who must then not post: a review that cannot be remembered could be posted twice.
/// </summary>
public sealed class AutoReviewStore
{
    public const int MaxRecords = 200;

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string? _path;
    private readonly object _gate = new();
    private List<AutoReviewRecord>? _records;

    public AutoReviewStore(string? path) => _path = path;

    public static string DefaultPath(string dataDirectory) => Path.Combine(dataDirectory, "auto-reviews.json");

    /// <summary>Every record, oldest first.</summary>
    public IReadOnlyList<AutoReviewRecord> All()
    {
        lock (_gate) return Load().ToList();
    }

    /// <summary>The newest records first.</summary>
    public IReadOnlyList<AutoReviewRecord> Recent(int max)
    {
        lock (_gate) return Load().OrderByDescending(r => r.At).Take(Math.Max(0, max)).ToList();
    }

    public AutoReviewRecord? Find(string key)
    {
        lock (_gate) return Load().FirstOrDefault(r => string.Equals(r.Key, key, StringComparison.Ordinal));
    }

    /// <summary>Adds the record, or replaces the one with the same key.</summary>
    public void Put(AutoReviewRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        lock (_gate)
        {
            var list = Load();
            list.RemoveAll(r => string.Equals(r.Key, record.Key, StringComparison.Ordinal));
            list.Add(record);
            if (list.Count > MaxRecords) list.RemoveRange(0, list.Count - MaxRecords);
            Save(list);
        }
    }

    private List<AutoReviewRecord> Load()
    {
        if (_records is not null) return _records;
        _records = new List<AutoReviewRecord>();
        if (_path is null) return _records;
        try
        {
            if (File.Exists(_path))
            {
                _records = JsonSerializer.Deserialize<List<AutoReviewRecord>>(File.ReadAllText(_path), Json)?
                    .Where(r => r is not null && !string.IsNullOrEmpty(r.Key) && r.PrId is not null && r.Repo is not null)
                    .Select(r => r with { Title = r.Title ?? "", Url = r.Url ?? "", AskedBy = r.AskedBy ?? "", Detail = r.Detail ?? "", HeadSha = r.HeadSha ?? "" })
                    .ToList() ?? new();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            _records = new List<AutoReviewRecord>();
        }

        return _records;
    }

    private void Save(List<AutoReviewRecord> list)
    {
        if (_path is null) return;
        var folder = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);
        var text = JsonSerializer.Serialize(list, Json);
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
