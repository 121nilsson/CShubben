namespace Cshubben.Core.Features.ChangeMap;

/// <summary>One numbered line of a source peek.</summary>
public sealed record SourceLine(int Number, string Text, bool IsTarget);

/// <summary>Cuts the lines around a location out of a file, for the peek next to the map. Pure.</summary>
public static class SourceSlice
{
    public static IReadOnlyList<SourceLine> Around(string text, int line, int before = 4, int after = 6)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        if (line < 1 || line > lines.Length) return Array.Empty<SourceLine>();
        var first = Math.Max(1, line - before);
        var last = Math.Min(lines.Length, line + after);
        var slice = Enumerable.Range(first, last - first + 1).Select(n => new SourceLine(n, lines[n - 1].TrimEnd(), n == line)).ToList();
        var indent = slice.Where(l => l.Text.Trim().Length > 0).Select(l => l.Text.Length - l.Text.TrimStart().Length).DefaultIfEmpty(0).Min();
        return slice.Select(l => l with { Text = l.Text.Length >= indent ? l.Text[indent..] : l.Text.TrimStart() }).ToArray();
    }
}
