using System.Text;
using System.Text.RegularExpressions;
using Cshubben.Core.Shared;

namespace Cshubben.Core.Features.AutoReview;

/// <summary>
/// Decides whether a comment asks the viewer for a review: it mentions them and, in a sentence that does not say no, uses a word
/// for reviewing (English or Swedish). A word rule on purpose: free, predictable and testable. Quoted lines, code and HTML comments
/// do not count, so quoting someone else's request, or a mention inside a code sample, never starts a review.
/// </summary>
public static partial class ReviewAsk
{
    [GeneratedRegex(
        @"\b(re-?review\w*|review\w*|ptal|feedback|thoughts|opinion|(take|have|taking|having)\s+(a|another)\s+look|look\s+(at|over|into|through)"
        + @"|gransk\w*|titta\w*|kika\w*|kolla\w*|synpunkt\w*|se\s+över|ögna\w*)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AskWord();

    [GeneratedRegex(
        @"\b(no\s+need|(don'?t|do\s+not|doesn'?t|does\s+not)\s+(need|have|review|look|bother)|not\s+(yet|ready|needed|necessary)|no\s+(re-?)?review"
        + @"|never\s*mind|hold\s+off|(behöver|ska|skall|måste|bör)\s+(du\s+)?inte|inte\s+(än|ännu|klar|klart|redo|färdig|färdigt)"
        + @"|ingen\s+(review|granskning)|vänta\s+med)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Negation();

    [GeneratedRegex(@"```.*?```|~~~.*?~~~|<!--.*?-->", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex Blocks();

    [GeneratedRegex(@"`[^`\n]*`", RegexOptions.CultureInvariant)]
    private static partial Regex InlineCode();

    /// <summary>True when <paramref name="body"/> mentions <paramref name="viewer"/> and asks for a review.</summary>
    public static bool Matches(string? body, string? viewer)
    {
        if (string.IsNullOrWhiteSpace(body) || string.IsNullOrWhiteSpace(viewer)) return false;
        var text = Spoken(body);
        if (!Mentions.Of(text, viewer)) return false;

        foreach (var sentence in text.Split(new[] { '.', '!', '?', '\n', ';' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (AskWord().IsMatch(sentence) && !Negation().IsMatch(sentence)) return true;
        }

        return false;
    }

    /// <summary>The comment without what the author did not say themselves: fenced and inline code, HTML comments and quoted lines.</summary>
    public static string Spoken(string body)
    {
        var text = Blocks().Replace(body.Replace("\r", ""), " ");
        // A fence that was never closed hides the rest of the comment.
        var open = text.IndexOf("```", StringComparison.Ordinal);
        if (open >= 0) text = text[..open];
        text = InlineCode().Replace(text, " ");

        var sb = new StringBuilder(text.Length);
        foreach (var line in text.Split('\n'))
        {
            if (line.TrimStart().StartsWith('>')) continue;
            sb.Append(line).Append('\n');
        }

        return sb.ToString();
    }
}
