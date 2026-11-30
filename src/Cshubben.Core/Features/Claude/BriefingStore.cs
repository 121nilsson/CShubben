using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cshubben.Core.Features.Claude;

/// <summary>A generated briefing as it is kept on disk, with who it was for.</summary>
/// <param name="Viewer">The GitHub user the briefing was written for; a briefing for someone else is never shown.</param>
/// <param name="At">When it was generated.</param>
public sealed record SavedBriefing(string Viewer, BriefingResult Result, DateTimeOffset At, string Model, double CostUsd);

/// <summary>
/// Keeps the last "Today's briefing" in one JSON file, so it is still there after the app restarts and nobody pays for it twice.
/// Tolerant of a missing or damaged file (nothing is shown, nothing throws on read). A failed write is reported to the caller.
/// </summary>
public sealed class BriefingStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _path;

    public BriefingStore(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = path;
    }

    public static string DefaultPath(string dataDirectory) => Path.Combine(dataDirectory, "briefing.json");

    /// <summary>The saved briefing, when there is one and it was written for <paramref name="viewer"/>; otherwise null.</summary>
    public SavedBriefing? Load(string viewer)
    {
        try
        {
            if (!File.Exists(_path)) return null;
            var saved = JsonSerializer.Deserialize<SavedBriefing>(File.ReadAllText(_path), Json);
            if (saved?.Result is null || saved.Result.Items is null || saved.Viewer is null) return null;
            if (!string.Equals(saved.Viewer, viewer, StringComparison.OrdinalIgnoreCase)) return null;
            return saved;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return null;
        }
    }

    public void Save(SavedBriefing briefing)
    {
        ArgumentNullException.ThrowIfNull(briefing);
        var folder = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);
        var text = JsonSerializer.Serialize(briefing, Json);
        var temp = _path + ".tmp";
        File.WriteAllText(temp, text);
        try
        {
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Windows refuses a replace while a scanner or indexer has the file open for a moment: write in place instead.
            File.WriteAllText(_path, text);
            try { File.Delete(temp); } catch (Exception) { /* a leftover temp file is harmless */ }
        }
    }
}
