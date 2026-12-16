namespace Cshubben.Core.Shared;

/// <summary>Finds "@login" in text someone wrote on GitHub.</summary>
public static class Mentions
{
    /// <summary>True when the text contains "@login" as a whole word (case-insensitive).</summary>
    public static bool Of(string? text, string? login)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrWhiteSpace(login)) return false;
        var needle = "@" + login.Trim();
        var start = 0;
        while (start < text.Length)
        {
            var i = text.IndexOf(needle, start, StringComparison.OrdinalIgnoreCase);
            if (i < 0) return false;
            var end = i + needle.Length;
            var boundary = end >= text.Length || !(char.IsLetterOrDigit(text[end]) || text[end] == '-' || text[end] == '_');
            var leftOk = i == 0 || !char.IsLetterOrDigit(text[i - 1]);
            if (boundary && leftOk) return true;
            start = i + 1;
        }

        return false;
    }
}
