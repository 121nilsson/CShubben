using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Cshubben.Core.Shared;

namespace Cshubben.Core.Features.Claude;

/// <summary>One review conversation on the pull request. Comment bodies are untrusted text.</summary>
public sealed record PrThreadInfo(string Path, int? Line, bool Resolved, bool Outdated, IReadOnlyList<ThreadComment> Comments);

/// <summary>A changed file. <paramref name="Status"/> is added, modified, removed or renamed.</summary>
public sealed record PrFileChange(string Path, string Status, int Additions, int Deletions);

public sealed record PrCommitLine(string Sha, string Headline, string Author);

/// <summary>A check that did not pass, with the summary the check wrote and its annotations (file, line, message).</summary>
public sealed record PrCheckFailure(string Name, string Conclusion, string Summary, IReadOnlyList<string> Annotations);

/// <summary>An issue the description refers to.</summary>
public sealed record PrLinkedItem(string Ref, string Title, string Body);

/// <summary>A repository document that tells how to work in the repository (for example CLAUDE.md), read from the base commit.</summary>
public sealed record PrRuleDoc(string Path, string Text);

/// <summary>An issue the description of a pull request points to.</summary>
public sealed record IssueRef(string Repo, int Number)
{
    public string Label => Repo + "#" + Number.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// What a review needs next to the diff: the changed files, the commits, what others already said, what CI says, the issues the
/// description links and the rules of the repository. Everything is best effort; what could not be read is listed in
/// <see cref="Gaps"/> so the answer can say so.
/// </summary>
public sealed record PrContextData(
    string HeadSha,
    string BaseSha,
    IReadOnlyList<PrFileChange> Files,
    IReadOnlyList<PrCommitLine> Commits,
    IReadOnlyList<PrThreadInfo> Threads,
    IReadOnlyList<PrCheckFailure> FailedChecks,
    IReadOnlyList<PrLinkedItem> Linked,
    IReadOnlyList<PrRuleDoc> Rules,
    IReadOnlyList<string> Gaps)
{
    private static readonly Regex TestPath = new(@"(^|/)(tests?|specs?|__tests__)(/|$)|[._](test|spec|tests)\.|Tests?\.[a-z]+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Whether any test file changed. Only meaningful when the file list is known.</summary>
    public bool TestsTouched => Files.Any(f => TestPath.IsMatch(f.Path));

    /// <summary>"Also shown to Claude: …", for the line under the answer.</summary>
    public string Describe()
    {
        var parts = new List<string>();
        if (Files.Count > 0) parts.Add(Count(Files.Count, "changed file"));
        if (Commits.Count > 0) parts.Add(Count(Commits.Count, "commit"));
        if (Threads.Count > 0)
        {
            var open = Threads.Count(t => !t.Resolved);
            parts.Add(Count(Threads.Count, "review thread") + (open > 0 ? " (" + open.ToString(CultureInfo.InvariantCulture) + " unresolved)" : ""));
        }

        if (FailedChecks.Count > 0) parts.Add(Count(FailedChecks.Count, "failing check"));
        if (Linked.Count > 0) parts.Add(Count(Linked.Count, "linked issue"));
        if (Rules.Count > 0) parts.Add("repository rules (" + string.Join(", ", Rules.Select(r => r.Path)) + ")");

        var text = parts.Count == 0 ? "No extra context could be read." : "Also shown to Claude: " + string.Join(", ", parts) + ".";
        if (Gaps.Count > 0) text += " Not available: " + string.Join(", ", Gaps) + ".";
        return text;
    }

    private static string Count(int n, string noun) => n.ToString(CultureInfo.InvariantCulture) + " " + noun + (n == 1 ? "" : "s");
}

/// <summary>Finds the issues a pull request description refers to.</summary>
public static class PrLinks
{
    public const int MaxLinked = 3;

    private static readonly Regex UrlPattern = new(
        @"https://github\.com/([A-Za-z0-9][A-Za-z0-9-]*/[A-Za-z0-9._-]+)/issues/(\d{1,7})\b", RegexOptions.CultureInvariant);

    private static readonly Regex HashPattern = new(@"(?<![\w/&])#(\d{1,7})\b", RegexOptions.CultureInvariant);

    /// <summary>"#12" means the same repository, a github.com issue address means that repository. The pull request itself is left out.</summary>
    public static IReadOnlyList<IssueRef> Find(string? description, string repo, int ownNumber)
    {
        var found = new List<IssueRef>();
        var text = description ?? "";

        void Add(string r, int n)
        {
            if (n <= 0 || (n == ownNumber && string.Equals(r, repo, StringComparison.OrdinalIgnoreCase))) return;
            if (found.Any(f => f.Number == n && string.Equals(f.Repo, r, StringComparison.OrdinalIgnoreCase))) return;
            found.Add(new IssueRef(r, n));
        }

        foreach (Match m in UrlPattern.Matches(text)) Add(m.Groups[1].Value, int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture));
        var withoutUrls = UrlPattern.Replace(text, " ");
        foreach (Match m in HashPattern.Matches(withoutUrls)) Add(repo, int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
        return found.Take(MaxLinked).ToList();
    }
}

/// <summary>Puts <see cref="PrContextData"/> into the DATA section of a prompt. Every line stays marked as untrusted by <see cref="DataSection"/>.</summary>
internal static class PrContextText
{
    public const int MaxFiles = 150;
    public const int MaxCommits = 30;
    public const int MaxThreads = 20;
    public const int MaxChecks = 5;
    public const int MaxRuleChars = 6_000;
    public const int MaxIssueChars = 3_000;
    public const int MaxCheckChars = 2_500;

    public static void AddTo(DataSection data, PrContextData context)
    {
        data.Line("Head commit", Short(context.HeadSha), 20);
        data.Line("Base commit", Short(context.BaseSha), 20);
        if (context.Files.Count > 0) data.Line("Test files changed", context.TestsTouched ? "yes" : "no", 5);

        if (context.Files.Count > 0)
        {
            var sb = new StringBuilder();
            foreach (var f in context.Files.Take(MaxFiles))
                sb.Append(f.Status).Append(" +").Append(f.Additions.ToString(CultureInfo.InvariantCulture))
                    .Append(" -").Append(f.Deletions.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(f.Path).Append('\n');
            if (context.Files.Count > MaxFiles) sb.Append('(').Append((context.Files.Count - MaxFiles).ToString(CultureInfo.InvariantCulture)).Append(" more files)\n");
            data.Block("Changed files (the whole pull request)", sb.ToString(), 9_000, "\n[... the list is truncated]");
        }

        if (context.Commits.Count > 0)
        {
            var sb = new StringBuilder();
            foreach (var c in context.Commits.TakeLast(MaxCommits))
                sb.Append(Short(c.Sha)).Append(' ').Append(PromptText.OneLine(c.Headline, 120)).Append(" (").Append(PromptText.OneLine(c.Author, 40)).Append(")\n");
            if (context.Commits.Count > MaxCommits) sb.Append('(').Append((context.Commits.Count - MaxCommits).ToString(CultureInfo.InvariantCulture)).Append(" older commits not shown)\n");
            data.Block("Commits (oldest first)", sb.ToString(), 6_000, "\n[... the list is truncated]");
        }

        // Open conversations first: they are what the reviewer must not repeat or ignore.
        var threads = context.Threads.OrderBy(t => t.Resolved).ThenBy(t => t.Path, StringComparer.Ordinal).Take(MaxThreads).ToList();
        foreach (var t in threads)
        {
            var where = PromptText.OneLine(t.Path, 160) + (t.Line is { } line ? ":" + line.ToString(CultureInfo.InvariantCulture) : "");
            var state = (t.Resolved ? "resolved" : "unresolved") + (t.Outdated ? ", outdated" : "");
            var sb = new StringBuilder();
            foreach (var c in t.Comments.Take(Prompts.MaxThreadComments))
                sb.Append(PromptText.OneLine(c.Author, 40)).Append(": ").Append(PromptText.Truncate(PromptText.Clean(c.Body).Trim(), Prompts.MaxCommentChars, " [...]")).Append('\n');
            data.Block("Review thread on " + where + " (" + state + ")", sb.ToString(), 6_000, "\n[... the thread is truncated]");
        }

        if (context.Threads.Count > threads.Count)
            data.Line("More review threads not shown", (context.Threads.Count - threads.Count).ToString(CultureInfo.InvariantCulture), 10);

        foreach (var check in context.FailedChecks.Take(MaxChecks))
        {
            var sb = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(check.Summary)) sb.Append(PromptText.Clean(check.Summary).Trim()).Append('\n');
            foreach (var a in check.Annotations) sb.Append(PromptText.OneLine(a, 300)).Append('\n');
            data.Block("Check that did not pass: " + PromptText.OneLine(check.Name, 80) + " (" + PromptText.OneLine(check.Conclusion, 20) + ")", sb.ToString(), MaxCheckChars, "\n[... truncated]");
            if (sb.Length == 0) data.Line("Check that did not pass", check.Name + " (" + check.Conclusion + "), no details were written", 160);
        }

        foreach (var item in context.Linked)
            data.Block("Linked issue " + PromptText.OneLine(item.Ref, 80) + ": " + PromptText.OneLine(item.Title, 160), item.Body, MaxIssueChars, "\n[... the text is truncated]");

        foreach (var rule in context.Rules)
            data.Block("Repository rules from the base commit: " + PromptText.OneLine(rule.Path, 80), rule.Text, MaxRuleChars, "\n[... the text is truncated]");

        if (context.Gaps.Count > 0) data.Line("Could not be read", string.Join(", ", context.Gaps), 300);
    }

    private static string Short(string sha) => sha.Length > 7 ? sha[..7] : sha;
}
