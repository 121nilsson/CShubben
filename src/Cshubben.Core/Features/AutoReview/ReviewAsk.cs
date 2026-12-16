using System.Text;
using System.Text.RegularExpressions;
using Cshubben.Core.Shared;

namespace Cshubben.Core.Features.AutoReview;

/// <summary>
/// Decides whether a comment asks the viewer for a review. A word rule on purpose: free, predictable and testable. The comment must
/// mention the viewer, and one of its sentences must use a word for reviewing (English or Swedish) as a request: with a question mark
/// or a word such as "please", "can you", "kan du", "gärna", or as next to nothing but the word itself ("@alex PTAL"). A sentence
/// that says no ("no need to review") does not count, and neither does talk about a review that exists ("thanks for the review",
/// "your review comments"). Quoted lines, code and HTML comments are not the author's own words and are ignored. It errs on the side
/// of not asking: a missed request costs a manual click, a false one posts a review nobody wanted.
/// </summary>
public static partial class ReviewAsk
{
    [GeneratedRegex(
        @"\b(re-?review\w*|review\w*|ptal|feedback|thoughts|opinion|(take|have|taking|having)\s+(a|another)\s+look|look\s+(at|over|into|through)"
        + @"|gransk\w*|titta\w*|kika\w*|kolla\w*|synpunkt\w*|se\s+över|ögna\w*)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AskWord();

    [GeneratedRegex(
        @"\b(please|pls|plz|can\s+you|could\s+you|would\s+you|will\s+you|would\s+love|love\s+your|need\s+(a|an|your|another)|want\s+your|appreciate"
        + @"|kan\s+du|kunde\s+du|skulle\s+du|vill\s+du|hinner\s+du|orkar\s+du|snälla|gärna|behöver|önskar)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RequestWord();

    [GeneratedRegex(
        @"\b(no\s+need|(don'?t|do\s+not|doesn'?t|does\s+not)\s+(need|have|review|look|bother)|not\s+(yet|ready|needed|necessary)|no\s+(re-?)?review"
        + @"|never\s*mind|hold\s+off|(behöver|ska|skall|måste|bör)\s+(du\s+)?inte|inte\s+(än|ännu|klar|klart|redo|färdig|färdigt)"
        + @"|ingen\s+(review|granskning)|vänta\s+med)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Negation();

    /// <summary>Talk about a review that exists, which is not a request for one.</summary>
    [GeneratedRegex(
        @"\b((his|her|their|your|my|din|dina|min|hans|hennes)\s+(re-?)?reviews?|(re-?)?review\s+(comments?|feedback|notes|remarks)|(re-?)?reviewed"
        + @"|granskat|granskade|thanks\s+for\s+(the|a)\s+(\w+\s+)?review|thank\s+you\s+for\s+(the|a)\s+(\w+\s+)?review|tack\s+för\s+(\w+\s+)?(review\w*|granskning\w*))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AboutAReview();

    [GeneratedRegex(@"```.*?```|~~~.*?~~~|<!--.*?-->", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex Blocks();

    [GeneratedRegex(@"`[^`\n]*`", RegexOptions.CultureInvariant)]
    private static partial Regex InlineCode();

    [GeneratedRegex(@"[^.!?\n;]+[.!?;]?", RegexOptions.CultureInvariant)]
    private static partial Regex Sentences();

    [GeneratedRegex(@"@[A-Za-z0-9-]+(\[bot\])?", RegexOptions.CultureInvariant)]
    private static partial Regex AnyMention();

    [GeneratedRegex(@"[\p{L}\p{N}]+", RegexOptions.CultureInvariant)]
    private static partial Regex Words();

    /// <summary>True when <paramref name="body"/> mentions <paramref name="viewer"/> and asks for a review.</summary>
    public static bool Matches(string? body, string? viewer)
    {
        if (string.IsNullOrWhiteSpace(body) || string.IsNullOrWhiteSpace(viewer)) return false;
        var text = Spoken(body);
        if (!Mentions.Of(text, viewer)) return false;

        foreach (Match match in Sentences().Matches(text))
        {
            var sentence = AboutAReview().Replace(match.Value, " ");
            var ask = AskWord().Match(sentence);
            if (!ask.Success || Negation().IsMatch(sentence)) continue;
            if (sentence.Contains('?') || RequestWord().IsMatch(sentence) || IsBare(sentence, ask)) return true;
        }

        return false;
    }

    /// <summary>True when the sentence is the review word and at most one more word, mentions aside: "@alex PTAL", "cc @alex review".</summary>
    private static bool IsBare(string sentence, Match ask)
    {
        var rest = sentence.Remove(ask.Index, ask.Length);
        rest = AnyMention().Replace(rest, " ");
        return Words().Matches(rest).Count <= 1;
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
