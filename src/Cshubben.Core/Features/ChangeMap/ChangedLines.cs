using System.Globalization;
using System.Text.RegularExpressions;

namespace Cshubben.Core.Features.ChangeMap;

public enum FileChangeStatus { Modified, Added, Deleted, Renamed }

/// <summary>
/// The lines a diff touches in one file, per side. A hunk that only adds lines has no base lines of its own; it is recorded on the base
/// side as the line it was inserted after (and the same for a pure deletion on the head side), so the declaration around it still counts as changed.
/// </summary>
public sealed record FileLines(
    string Path,
    string? OldPath,
    FileChangeStatus Status,
    IReadOnlyList<LineSpan> BaseLines,
    IReadOnlyList<LineSpan> HeadLines,
    IReadOnlyList<LineSpan>? Removed = null,
    IReadOnlyList<LineSpan>? Added = null)
{
    /// <summary>Lines of <paramref name="span"/> the diff removed (base side) or added (head side). Unlike <see cref="On"/>, no stand-in lines.</summary>
    public int Count(Side side, LineSpan span) =>
        ((side == Side.Base ? Removed : Added) ?? Array.Empty<LineSpan>())
            .Sum(l => Math.Max(0, Math.Min(l.End, span.End) - Math.Max(l.Start, span.Start) + 1));

    public string BasePath => OldPath ?? Path;

    public IReadOnlyList<LineSpan> On(Side side) => side == Side.Base ? BaseLines : HeadLines;
}

/// <summary>Reads the changed lines out of <c>git diff -U0 -M</c> output. Pure.</summary>
public static partial class ChangedLines
{
    [GeneratedRegex(@"^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@", RegexOptions.CultureInvariant)]
    private static partial Regex HunkHeader();

    public static IReadOnlyList<FileLines> Parse(string diff)
    {
        var files = new List<FileLines>();
        string? path = null, oldPath = null;
        var status = FileChangeStatus.Modified;
        var baseLines = new List<LineSpan>();
        var headLines = new List<LineSpan>();
        var removed = new List<LineSpan>();
        var added = new List<LineSpan>();

        void Flush()
        {
            if (path is null) return;
            files.Add(new FileLines(path, oldPath != path ? oldPath : null, status, baseLines.ToArray(), headLines.ToArray(), removed.ToArray(), added.ToArray()));
            path = null;
            oldPath = null;
            status = FileChangeStatus.Modified;
            baseLines.Clear();
            headLines.Clear();
            removed.Clear();
            added.Clear();
        }

        foreach (var raw in diff.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                Flush();
                var (a, b) = SplitDiffGit(line["diff --git ".Length..]);
                oldPath = a;
                path = b;
            }
            else if (path is null)
            {
                continue;
            }
            else if (line.StartsWith("new file mode", StringComparison.Ordinal))
            {
                status = FileChangeStatus.Added;
            }
            else if (line.StartsWith("deleted file mode", StringComparison.Ordinal))
            {
                status = FileChangeStatus.Deleted;
            }
            else if (line.StartsWith("rename from ", StringComparison.Ordinal))
            {
                oldPath = Unquote(line["rename from ".Length..]);
                status = FileChangeStatus.Renamed;
            }
            else if (line.StartsWith("rename to ", StringComparison.Ordinal))
            {
                path = Unquote(line["rename to ".Length..]);
            }
            else if (line.StartsWith("@@ ", StringComparison.Ordinal) && HunkHeader().Match(line) is { Success: true } m)
            {
                var oldStart = Number(m.Groups[1].Value);
                var oldCount = m.Groups[2].Success ? Number(m.Groups[2].Value) : 1;
                var newStart = Number(m.Groups[3].Value);
                var newCount = m.Groups[4].Success ? Number(m.Groups[4].Value) : 1;
                baseLines.Add(Span(oldStart, oldCount));
                headLines.Add(Span(newStart, newCount));
                if (oldCount > 0) removed.Add(Span(oldStart, oldCount));
                if (newCount > 0) added.Add(Span(newStart, newCount));
            }
        }

        Flush();
        return files;
    }

    private static LineSpan Span(int start, int count) =>
        count == 0 ? new LineSpan(Math.Max(1, start), Math.Max(1, start)) : new LineSpan(start, start + count - 1);

    private static int Number(string text) => int.Parse(text, NumberStyles.None, CultureInfo.InvariantCulture);

    private static (string A, string B) SplitDiffGit(string rest)
    {
        // "a/x b/y" without quotes (core.quotepath=off); the paths of a rename come from "rename from/to" lines anyway.
        if (rest.StartsWith('"'))
        {
            var close = rest.IndexOf('"', 1);
            var first = Unquote(rest[..(close + 1)]);
            var second = Unquote(rest[(close + 1)..].Trim());
            return (Strip(first), Strip(second));
        }

        var split = rest.IndexOf(" b/", StringComparison.Ordinal);
        return split < 0 ? (Strip(rest), Strip(rest)) : (Strip(rest[..split]), Strip(rest[(split + 1)..]));
    }

    private static string Strip(string path) => path.Length > 2 && path[1] == '/' && (path[0] == 'a' || path[0] == 'b') ? path[2..] : path;

    private static string Unquote(string text) =>
        text.Length >= 2 && text[0] == '"' && text[^1] == '"' ? text[1..^1].Replace("\\\"", "\"", StringComparison.Ordinal).Replace("\\\\", "\\", StringComparison.Ordinal) : text;
}
