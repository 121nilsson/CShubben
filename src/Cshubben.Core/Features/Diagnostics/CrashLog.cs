using System.Globalization;
using System.Text;
using Cshubben.Core.Shared;

namespace Cshubben.Core.Features.Diagnostics;

/// <summary>One saved crash report: where it is and when it was written.</summary>
public sealed record CrashEntry(string Path, DateTimeOffset At, string Summary);

/// <summary>
/// Writes what went wrong to a text file in the data folder, so an unexpected error leaves something to look at (the app
/// used to just disappear). One file per error, tokens removed, only the newest few kept. Nothing here throws: a crash
/// handler that fails helps nobody.
/// </summary>
public static class CrashLog
{
    public const int Keep = 10;
    private const int MaxChars = 60_000;
    private const string Prefix = "crash-";

    public static string DirectoryIn(string dataDirectory) => Path.Combine(dataDirectory, "logs");

    /// <summary>The text of one report. Pure.</summary>
    public static string Format(string source, Exception? exception, DateTimeOffset now, string appInfo, IEnumerable<string?>? knownSecrets = null)
    {
        var text = new StringBuilder();
        text.Append("Cshubben error report\n");
        text.Append("Time: ").Append(now.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)).Append(" UTC\n");
        text.Append("Where: ").Append(source).Append('\n');
        if (!string.IsNullOrWhiteSpace(appInfo)) text.Append(appInfo.Trim()).Append('\n');
        text.Append('\n');
        var detail = exception?.ToString() ?? "No exception object was given.";
        if (detail.Length > MaxChars) detail = detail.Substring(0, MaxChars) + "\n[cut]";
        text.Append(detail).Append('\n');
        return SecretRedactor.Scrub(text.ToString(), knownSecrets);
    }

    /// <summary>Writes a report and removes the oldest ones. Returns the file, or null when it could not be written.</summary>
    public static string? Write(
        string directory, string source, Exception? exception, DateTimeOffset now, string appInfo, IEnumerable<string?>? knownSecrets = null)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var stamp = now.ToUniversalTime().ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
            var path = Path.Combine(directory, Prefix + stamp + ".txt");
            for (var n = 2; File.Exists(path); n++)
                path = Path.Combine(directory, Prefix + stamp + "-" + n.ToString(CultureInfo.InvariantCulture) + ".txt");
            File.WriteAllText(path, Format(source, exception, now, appInfo, knownSecrets));
            Prune(directory);
            return path;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>The newest report, or null when there is none (or the folder cannot be read).</summary>
    public static CrashEntry? Latest(string directory)
    {
        try
        {
            var newest = Files(directory).FirstOrDefault();
            if (newest is null) return null;
            var head = File.ReadLines(newest.FullName).Take(4).ToList();
            string Field(string label) => head.FirstOrDefault(l => l.StartsWith(label, StringComparison.Ordinal))?.Substring(label.Length).Trim() ?? "unknown";
            // The time is in the name, so a copied or touched file still says when it happened.
            var stamp = newest.Name.Length >= Prefix.Length + 19 ? newest.Name.Substring(Prefix.Length, 19) : "";
            var at = DateTimeOffset.TryParseExact(stamp, "yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
                ? parsed
                : new DateTimeOffset(newest.LastWriteTimeUtc, TimeSpan.Zero);
            return new CrashEntry(newest.FullName, at, "in " + Field("Where: ") + ", " + Field("Time: "));
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static int Count(string directory)
    {
        try
        {
            return Files(directory).Count;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private static List<FileInfo> Files(string directory) =>
        !Directory.Exists(directory)
            ? new List<FileInfo>()
            : new DirectoryInfo(directory).GetFiles(Prefix + "*.txt").OrderByDescending(f => f.Name, StringComparer.Ordinal).ToList();

    private static void Prune(string directory)
    {
        foreach (var old in Files(directory).Skip(Keep))
        {
            try
            {
                old.Delete();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Left for the next prune.
            }
        }
    }
}

/// <summary>
/// Whether the app keeps running after an error on the UI thread. One failing click handler should not take the window
/// (and unsaved text) with it, so a single error is logged and survived. Errors that keep coming are a loop, for example a
/// page that fails every time it is drawn: then it is better to stop than to spin. Pure.
/// </summary>
public static class CrashPolicy
{
    public const int MaxInWindow = 3;
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(10);

    /// <param name="earlier">When earlier UI errors of this run happened.</param>
    public static bool KeepRunning(IEnumerable<DateTimeOffset> earlier, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(earlier);
        return earlier.Count(t => now - t < Window && t <= now) < MaxInWindow;
    }
}
