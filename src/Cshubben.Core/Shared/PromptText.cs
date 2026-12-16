using System.Text;
using System.Text.RegularExpressions;

namespace Cshubben.Core.Shared;

/// <summary>Cleaning and size limiting for untrusted text that goes into a prompt.</summary>
public static class PromptText
{
    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.CultureInvariant);

    /// <summary>
    /// Removes carriage returns, control characters, zero-width and bidirectional-override characters.
    /// Keeps newlines and tabs. Unicode line separators become newlines.
    /// </summary>
    public static string Clean(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var sb = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (c == '\n' || c == '\t') sb.Append(c);
            else if (c == '\u2028' || c == '\u2029') sb.Append('\n');
            else if (char.IsControl(c)) continue;
            else if (c is >= '\u200B' and <= '\u200F') continue;
            else if (c is >= '\u202A' and <= '\u202E') continue;
            else if (c is >= '\u2066' and <= '\u2069') continue;
            else if (c == '\uFEFF') continue;
            else sb.Append(c);
        }

        return sb.ToString();
    }

    /// <summary>Cleans, collapses all whitespace to single spaces and limits the length.</summary>
    public static string OneLine(string? text, int max)
    {
        var collapsed = Whitespace.Replace(Clean(text), " ").Trim();
        if (collapsed.Length <= max) return collapsed;
        var cut = max;
        if (cut > 0 && char.IsHighSurrogate(collapsed[cut - 1])) cut--;
        return collapsed.Substring(0, cut).TrimEnd() + "…";
    }

    /// <summary>Limits the length, preferring to cut at a line break, and appends <paramref name="note"/> when cut.</summary>
    public static string Truncate(string text, int max, string note)
    {
        if (text.Length <= max) return text;
        var cut = max;
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1])) cut--;
        if (cut > 0)
        {
            var lineBreak = text.LastIndexOf('\n', cut - 1);
            if (lineBreak > cut / 2) cut = lineBreak;
        }

        return text.Substring(0, cut) + note;
    }
}
