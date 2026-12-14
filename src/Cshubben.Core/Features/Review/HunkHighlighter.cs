using System.Runtime.CompilerServices;
using TextMateSharp.Grammars;

namespace Cshubben.Core.Features.Review;

/// <summary>
/// Highlights every line of a hunk with grammar state carried from line to line, so block comments, raw strings
/// and template literals colour correctly. The old and the new side are tokenized as two separate streams.
/// A hunk is assumed to start outside any multi-line construct, which a diff cannot tell us otherwise.
/// </summary>
public static class HunkHighlighter
{
    private const int MaxLineLength = 400;

    /// <summary>
    /// A hunk with at least this many lines is highlighted on the thread pool. A new or rewritten file is one hunk of thousands
    /// of lines, and tokenizing it when its first row was drawn froze the window for as long as that took.
    /// </summary>
    public const int BackgroundFromLines = 200;

    /// <summary>The lines of one (hunk, path): ready, or being computed with the callbacks to run when they are.</summary>
    private sealed class Entry
    {
        public IReadOnlyList<CodeToken>[]? Lines;
        public List<Action>? Waiting;
    }

    private static readonly ConditionalWeakTable<DiffHunk, Dictionary<string, Entry>> Cache = new();

    /// <summary>
    /// The tokens for one line of the hunk, computed here and now if they are not ready. Falls back to stateless
    /// highlighting for an out-of-range index.
    /// </summary>
    public static IReadOnlyList<CodeToken> TokensFor(DiffHunk hunk, int lineIndex, string path)
    {
        var all = Cache.GetValue(hunk, _ => new Dictionary<string, Entry>(StringComparer.Ordinal));
        IReadOnlyList<CodeToken>[]? lines;
        lock (all) lines = all.TryGetValue(path, out var entry) ? entry.Lines : null;
        if (lines is null)
        {
            lines = Compute(hunk, path);
            Publish(all, path, lines);
        }

        return Line(hunk, lines, lineIndex, path);
    }

    /// <summary>
    /// The tokens for one line when they are ready, for a caller that must not wait (the UI thread). A small hunk is
    /// highlighted at once. A large one (<see cref="BackgroundFromLines"/>) returns null and is highlighted on the thread
    /// pool: draw the line plain, and draw again when <paramref name="whenReady"/> is called (once per hunk and path, on a
    /// thread-pool thread; the same delegate asked for many lines is called once).
    /// </summary>
    public static IReadOnlyList<CodeToken>? TokensIfReady(DiffHunk hunk, int lineIndex, string path, Action whenReady)
    {
        ArgumentNullException.ThrowIfNull(whenReady);
        var all = Cache.GetValue(hunk, _ => new Dictionary<string, Entry>(StringComparer.Ordinal));
        if (hunk.Lines.Count < BackgroundFromLines) return TokensFor(hunk, lineIndex, path);

        lock (all)
        {
            if (all.TryGetValue(path, out var entry))
            {
                if (entry.Lines is not null) return Line(hunk, entry.Lines, lineIndex, path);
                if (entry.Waiting is not null && !entry.Waiting.Contains(whenReady)) entry.Waiting.Add(whenReady);
                return null;
            }

            all[path] = new Entry { Waiting = new List<Action> { whenReady } };
        }

        _ = Task.Run(() =>
        {
            IReadOnlyList<CodeToken>[] lines;
            try
            {
                lines = Compute(hunk, path);
            }
            catch (Exception)
            {
                // Never leave the rows waiting: plain, stateless tokens are better than none.
                lines = hunk.Lines.Select(l => SyntaxHighlighter.TokenizeBasic(l.Text, path)).ToArray();
            }

            foreach (var callback in Publish(all, path, lines))
            {
                try
                {
                    callback();
                }
                catch (Exception)
                {
                    // A view that went away must not stop the others.
                }
            }
        });
        return null;
    }

    /// <summary>Stores the result and returns the callbacks that were waiting for it.</summary>
    private static IReadOnlyList<Action> Publish(Dictionary<string, Entry> all, string path, IReadOnlyList<CodeToken>[] lines)
    {
        lock (all)
        {
            if (!all.TryGetValue(path, out var entry))
            {
                all[path] = new Entry { Lines = lines };
                return Array.Empty<Action>();
            }

            var waiting = entry.Waiting;
            entry.Lines ??= lines;
            entry.Waiting = null;
            return waiting is null ? Array.Empty<Action>() : waiting;
        }
    }

    private static IReadOnlyList<CodeToken> Line(DiffHunk hunk, IReadOnlyList<CodeToken>[] lines, int lineIndex, string path) =>
        lineIndex >= 0 && lineIndex < lines.Length
            ? lines[lineIndex]
            : SyntaxHighlighter.Tokenize(hunk.Lines[Math.Clamp(lineIndex, 0, hunk.Lines.Count - 1)].Text, path);

    internal static IReadOnlyList<CodeToken>[] Compute(DiffHunk hunk, string path)
    {
        var result = new IReadOnlyList<CodeToken>[hunk.Lines.Count];
        IStateStack? oldState = null;
        IStateStack? newState = null;

        for (var i = 0; i < hunk.Lines.Count; i++)
        {
            var line = hunk.Lines[i];
            if (line.Kind == DiffLineKind.NoNewline || line.Text.Length == 0 || line.Text.Length > MaxLineLength)
            {
                result[i] = SyntaxHighlighter.Tokenize(line.Text, path);
                continue;
            }

            switch (line.Kind)
            {
                case DiffLineKind.Remove:
                    result[i] = Run(line.Text, path, ref oldState);
                    break;
                case DiffLineKind.Add:
                    result[i] = Run(line.Text, path, ref newState);
                    break;
                default:
                    // A context line exists on both sides, so both streams advance; the new side is what we show.
                    Run(line.Text, path, ref oldState);
                    result[i] = Run(line.Text, path, ref newState);
                    break;
            }
        }

        return result;
    }

    private static IReadOnlyList<CodeToken> Run(string text, string path, ref IStateStack? state) =>
        TextMateTokenizer.Tokenize(text, path, ref state) ?? SyntaxHighlighter.TokenizeBasic(text, path);
}
