namespace Cshubben.Core.Features.ChangeMap;

public enum DiffLineKind
{
    Context,
    Added,
    Removed,

    /// <summary>Unchanged lines left out; <see cref="MemberDiffLine.Number"/> is how many.</summary>
    Gap,
}

/// <summary>One line of a member's diff. The number is the head's for context and added lines, the base's for removed ones.</summary>
public sealed record MemberDiffLine(DiffLineKind Kind, int Number, string Text);

/// <summary>
/// What a change does inside one member: its lines on the base against its lines on the head, cut down to the changed lines and a little
/// around them. The spans come from the declarations, so the diff follows the member even when it moved in the file. Pure.
/// </summary>
public static class MemberDiff
{
    /// <summary>Longer members are compared on their first lines only; the table is quadratic.</summary>
    private const int MaxCompared = 400;

    public static IReadOnlyList<MemberDiffLine> Build(
        string? baseText, LineSpan? baseSpan, string? headText, LineSpan? headSpan, int context = 3, int maxLines = 80)
    {
        var before = Cut(baseText, baseSpan);
        var after = Cut(headText, headSpan);
        if (before.Count == 0 && after.Count == 0) return Array.Empty<MemberDiffLine>();

        // lcs[i, j]: the longest common run of lines of before[i..] and after[j..].
        var lcs = new int[before.Count + 1, after.Count + 1];
        for (var i = before.Count - 1; i >= 0; i--)
            for (var j = after.Count - 1; j >= 0; j--)
                lcs[i, j] = before[i].Text == after[j].Text ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);

        var lines = new List<MemberDiffLine>();
        int a = 0, b = 0;
        while (a < before.Count || b < after.Count)
        {
            if (a < before.Count && b < after.Count && before[a].Text == after[b].Text)
            {
                lines.Add(new MemberDiffLine(DiffLineKind.Context, after[b].Number, after[b].Text));
                a++;
                b++;
            }
            else if (a < before.Count && (b == after.Count || lcs[a + 1, b] >= lcs[a, b + 1]))
            {
                lines.Add(new MemberDiffLine(DiffLineKind.Removed, before[a].Number, before[a].Text));
                a++;
            }
            else
            {
                lines.Add(new MemberDiffLine(DiffLineKind.Added, after[b].Number, after[b].Text));
                b++;
            }
        }

        return Unindent(Limit(Hunks(lines, context), maxLines));
    }

    private static List<(int Number, string Text)> Cut(string? text, LineSpan? span)
    {
        var cut = new List<(int, string)>();
        if (text is null || span is not { } s) return cut;
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        for (var n = Math.Max(1, s.Start); n <= Math.Min(lines.Length, s.End) && cut.Count < MaxCompared; n++) cut.Add((n, lines[n - 1].TrimEnd()));
        return cut;
    }

    /// <summary>Keeps the changed lines and <paramref name="context"/> lines around them; a member with no changed line is kept whole.</summary>
    private static List<MemberDiffLine> Hunks(List<MemberDiffLine> lines, int context)
    {
        if (lines.All(l => l.Kind == DiffLineKind.Context)) return lines;
        var keep = new bool[lines.Count];
        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i].Kind == DiffLineKind.Context) continue;
            for (var k = Math.Max(0, i - context); k <= Math.Min(lines.Count - 1, i + context); k++) keep[k] = true;
        }

        var result = new List<MemberDiffLine>();
        var skipped = 0;
        for (var i = 0; i < lines.Count; i++)
        {
            if (!keep[i])
            {
                skipped++;
                continue;
            }

            if (skipped > 0) result.Add(new MemberDiffLine(DiffLineKind.Gap, skipped, ""));
            skipped = 0;
            result.Add(lines[i]);
        }

        if (skipped > 0) result.Add(new MemberDiffLine(DiffLineKind.Gap, skipped, ""));
        return result;
    }

    private static List<MemberDiffLine> Limit(List<MemberDiffLine> lines, int maxLines)
    {
        if (lines.Count <= maxLines) return lines;
        var rest = lines.Skip(maxLines).Sum(l => l.Kind == DiffLineKind.Gap ? l.Number : 1);
        return lines.Take(maxLines).Append(new MemberDiffLine(DiffLineKind.Gap, rest, "")).ToList();
    }

    private static IReadOnlyList<MemberDiffLine> Unindent(List<MemberDiffLine> lines)
    {
        var indent = lines.Where(l => l.Kind != DiffLineKind.Gap && l.Text.Trim().Length > 0)
            .Select(l => l.Text.Length - l.Text.TrimStart().Length).DefaultIfEmpty(0).Min();
        return lines.Select(l => l.Kind == DiffLineKind.Gap ? l : l with { Text = l.Text.Length >= indent ? l.Text[indent..] : l.Text.TrimStart() }).ToArray();
    }
}
