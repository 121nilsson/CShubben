using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cshubben.Core.Shared;

namespace Cshubben.Core.Features.Errors;

/// <summary>One commit of a deployment: what it changed and, when its message says so, the pull request it came from.</summary>
public sealed record RangeCommit(string Sha, string Message, string Author, DateTimeOffset? At, IReadOnlyList<CompareFile> Files, int? PullRequest);

/// <summary>A commit that probably caused an error, with why: it changed a file of the stack trace, the failing line, or a file next to it.</summary>
public sealed record SuspectCommit(RangeCommit Commit, int Score, IReadOnlyList<string> Reasons);

/// <summary>
/// The commits of the deployment an error first showed up after, ranked against its stack trace.
/// </summary>
/// <param name="From">The deployment before, null when there was none (then only the deployed commit itself is looked at).</param>
/// <param name="To">The deployment the error first showed up after; null when no deployment was known, then the commits are the default
/// branch's changes to the stack's files in the <see cref="SuspectCommits.HistoryReach"/> before the error.</param>
/// <param name="CommitsInRange">How many commits the deployment brought.</param>
/// <param name="Frames">The application frames of the error that were matched against.</param>
public sealed record SuspectReport(
    DeployedVersion? From,
    DeployedVersion? To,
    IReadOnlyList<SuspectCommit> Suspects,
    int CommitsInRange,
    IReadOnlyList<CodeFrame> Frames);

/// <summary>
/// "Which change probably did this": the commits between the deployment before an error and the deployment it first showed up after,
/// scored by how close they come to the stack trace. Pure, so every rule is tested; the app reads the commits from GitHub.
/// </summary>
public static class SuspectCommits
{
    /// <summary>The most commits of one deployment that are read one by one (each costs a GitHub call).</summary>
    public const int MaxCommits = 15;

    /// <summary>Without a known deployment: how far before the error the default branch's history is read.</summary>
    public static readonly TimeSpan HistoryReach = TimeSpan.FromDays(14);

    /// <summary>A changed line this close to the line of a frame counts as the failing line.</summary>
    public const int NearLines = 3;

    private static readonly Regex Hunk = new(@"^@@ -\d+(?:,\d+)? \+(?<start>\d+)(?:,(?<count>\d+))? @@", RegexOptions.CultureInvariant | RegexOptions.Multiline);
    private static readonly Regex SquashPr = new(@"\(#(?<n>\d{1,7})\)\s*$", RegexOptions.CultureInvariant);
    private static readonly Regex MergePr = new(@"^Merge pull request #(?<n>\d{1,7})\b", RegexOptions.CultureInvariant);

    /// <summary>
    /// When to look for a cause: an error that is new or back started at its first line; a rising error of a spiking application at the
    /// spike; an error first seen shortly after a deployment at its first line. Null otherwise: an error that has been there all along
    /// did not come with a deployment of this window.
    /// </summary>
    public static DateTimeOffset? When(ErrorGroup group, GroupStatus status, DateTimeOffset? onset, DeployLink? firstSeenAfter)
    {
        ArgumentNullException.ThrowIfNull(group);
        if (status is GroupStatus.New or GroupStatus.Returned) return group.FirstSeen;
        if (firstSeenAfter is not null) return group.FirstSeen;
        if (status == GroupStatus.Rising && onset is { } began) return began;
        return null;
    }

    /// <summary>The deployment running at <paramref name="at"/> and the one before it (with another commit). Null when none was running.</summary>
    public static (DeployedVersion? From, DeployedVersion To)? Range(IReadOnlyList<DeployedVersion> deploys, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(deploys);
        var ordered = deploys.OrderBy(d => d.DeployedAt).ToList();
        var toIndex = ordered.FindLastIndex(d => d.DeployedAt <= at);
        if (toIndex < 0) return null;
        var to = ordered[toIndex];
        for (var i = toIndex - 1; i >= 0; i--)
        {
            if (!string.Equals(ordered[i].Sha, to.Sha, StringComparison.OrdinalIgnoreCase)) return (ordered[i], to);
        }

        return (null, to);
    }

    /// <summary>The commits that touch the stack trace, best first, at most <paramref name="max"/>. A commit that touches nothing is left out.</summary>
    public static IReadOnlyList<SuspectCommit> Rank(IReadOnlyList<RangeCommit> commits, IReadOnlyList<CodeFrame> frames, int max = 3)
    {
        ArgumentNullException.ThrowIfNull(commits);
        ArgumentNullException.ThrowIfNull(frames);
        if (frames.Count == 0) return Array.Empty<SuspectCommit>();

        var ranked = new List<(SuspectCommit Suspect, int Order)>();
        for (var order = 0; order < commits.Count; order++)
        {
            var commit = commits[order];
            var score = 0;
            var reasons = new List<string>();
            foreach (var file in commit.Files)
            {
                var hit = false;
                for (var f = 0; f < frames.Count; f++)
                {
                    var frame = frames[f];
                    if (!SamePath(file.Path, frame.File)) continue;
                    hit = true;
                    var top = f == 0;
                    score += top ? 5 : 3;
                    var name = FileName(frame.File);
                    if (frame.Line is { } line && Touches(file.Patch, line))
                    {
                        score += 4;
                        reasons.Add("changed " + name + " near line " + line.ToString(CultureInfo.InvariantCulture) + (top ? ", the failing line" : ", a line in the stack trace"));
                    }
                    else
                    {
                        reasons.Add("changed " + name + (top ? ", where the error is thrown" : ", which is in the stack trace"));
                    }

                    break;
                }

                if (!hit && frames.Count > 0 && SameFolder(file.Path, frames[0].File))
                {
                    score += 1;
                    reasons.Add("changed " + FileName(file.Path) + " next to " + FileName(frames[0].File));
                }
            }

            if (score > 0) ranked.Add((new SuspectCommit(commit, score, reasons.Distinct(StringComparer.Ordinal).Take(3).ToList()), order));
        }

        // Ties: the newer commit first (compare lists oldest first).
        return ranked
            .OrderByDescending(r => r.Suspect.Score)
            .ThenByDescending(r => r.Order)
            .Select(r => r.Suspect)
            .Take(max)
            .ToList();
    }

    /// <summary>True when a patch changes or adds a line within <see cref="NearLines"/> of <paramref name="line"/> (new file numbering).</summary>
    public static bool Touches(string? patch, int line)
    {
        if (string.IsNullOrEmpty(patch)) return false;
        var lines = patch.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var current = 0;
        var inHunk = false;
        foreach (var text in lines)
        {
            var hunk = Hunk.Match(text);
            if (hunk.Success)
            {
                current = int.Parse(hunk.Groups["start"].Value, CultureInfo.InvariantCulture);
                inHunk = true;
                continue;
            }

            if (!inHunk || text.Length == 0) continue;
            switch (text[0])
            {
                case '+':
                    if (Math.Abs(current - line) <= NearLines) return true;
                    current++;
                    break;
                case '-':
                    // A removed line sits between current - 1 and current in the new file.
                    if (Math.Abs(current - line) <= NearLines) return true;
                    break;
                case '\\':
                    break;
                default:
                    current++;
                    break;
            }
        }

        return false;
    }

    /// <summary>The pull request number in a commit message: "Title (#123)" from a squash merge or "Merge pull request #123".</summary>
    public static int? PullRequestOf(string? message)
    {
        var first = (message ?? "").Replace("\r", "", StringComparison.Ordinal).Split('\n')[0].Trim();
        var match = SquashPr.Match(first);
        if (!match.Success) match = MergePr.Match(first);
        return match.Success && int.TryParse(match.Groups["n"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;
    }

    /// <summary>
    /// The paths to ask the commit history for when no deployment is known: the files of the top <paramref name="maxFiles"/> frames, each as
    /// logged and with "src/" in front (build paths lose it), without repeats.
    /// </summary>
    public static IReadOnlyList<string> HistoryPaths(IReadOnlyList<CodeFrame> frames, int maxFiles = 3)
    {
        ArgumentNullException.ThrowIfNull(frames);
        return frames
            .Select(f => f.File.Replace('\\', '/').TrimStart('/'))
            .Where(f => f.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(maxFiles)
            .SelectMany(f => f.StartsWith("src/", StringComparison.OrdinalIgnoreCase) ? new[] { f } : new[] { "src/" + f, f })
            .ToList();
    }

    /// <summary>The commits of a GitHub commit list (<c>GET /commits?path=...</c>), newest first as GitHub gives them, without files.</summary>
    public static IReadOnlyList<RangeCommit> ParseCommitList(JsonElement? answer)
    {
        var list = new List<RangeCommit>();
        if (answer is not { ValueKind: JsonValueKind.Array } array) return list;
        foreach (var c in array.EnumerateArray())
        {
            if (ParseCommit(c, withFiles: false) is { } commit) list.Add(commit);
        }

        return list;
    }

    /// <summary>The commits of a GitHub compare answer, oldest first, without their files (the answer has the files of the whole range only).</summary>
    public static IReadOnlyList<RangeCommit> ParseCompare(JsonElement? compare)
    {
        var list = new List<RangeCommit>();
        if (compare is not { ValueKind: JsonValueKind.Object } json || JsonRead.Arr(json, "commits") is not { } commits) return list;
        foreach (var c in commits.EnumerateArray())
        {
            if (ParseCommit(c, withFiles: false) is { } commit) list.Add(commit);
        }

        return list;
    }

    /// <summary>One commit of a GitHub commit answer, with its files and their patches. Null when it has no sha.</summary>
    public static RangeCommit? ParseCommit(JsonElement? answer, bool withFiles = true)
    {
        if (answer is not { ValueKind: JsonValueKind.Object } c) return null;
        var sha = JsonRead.Str(c, "sha");
        if (string.IsNullOrEmpty(sha)) return null;
        var commit = JsonRead.Obj(c, "commit");
        var message = commit is { } m ? JsonRead.Str(m, "message") ?? "" : "";
        var authorInfo = commit is { } a ? JsonRead.Obj(a, "author") : null;
        var login = JsonRead.Obj(c, "author") is { } user ? JsonRead.Str(user, "login") : null;
        var author = login ?? (authorInfo is { } ai ? JsonRead.Str(ai, "name") : null) ?? "";
        DateTimeOffset? at = authorInfo is { } info && DateTimeOffset.TryParse(JsonRead.Str(info, "date"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;

        var files = new List<CompareFile>();
        if (withFiles && JsonRead.Arr(c, "files") is { } array)
        {
            foreach (var f in array.EnumerateArray())
            {
                var path = JsonRead.Str(f, "filename");
                if (string.IsNullOrEmpty(path)) continue;
                files.Add(new CompareFile(path, JsonRead.Str(f, "status") ?? "modified", Count(f, "additions"), Count(f, "deletions"), JsonRead.Str(f, "patch")));
            }
        }

        return new RangeCommit(sha, FirstLine(message), author, at, files, PullRequestOf(message));
    }

    /// <summary>The report as text for Claude; null without suspects to name.</summary>
    public static string Describe(SuspectReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var range = report.To is not { } to
            ? "the default branch in the " + ((int)HistoryReach.TotalDays).ToString(CultureInfo.InvariantCulture) + " days before the error (no deployment was known)"
            : report.From is { } from
                ? "deployment " + Short(to.Sha) + " (" + report.CommitsInRange.ToString(CultureInfo.InvariantCulture) + " commits since " + Short(from.Sha) + ")"
                : "the deployed commit " + Short(to.Sha);
        if (report.Suspects.Count == 0)
            return "No commit in " + range + " changed a file of the stack trace.";

        var lines = new List<string> { "Commits in " + range + " that touch the stack trace, most likely first:" };
        foreach (var s in report.Suspects)
        {
            lines.Add("- " + Short(s.Commit.Sha) + (s.Commit.PullRequest is { } pr ? " (#" + pr.ToString(CultureInfo.InvariantCulture) + ")" : "")
                + " by " + (s.Commit.Author.Length > 0 ? s.Commit.Author : "unknown") + ": " + s.Commit.Message + " — " + string.Join("; ", s.Reasons));
        }

        return string.Join("\n", lines);
    }

    /// <summary>A repository path matches a log path when it is the same or ends with it ("src/" is lost in build paths).</summary>
    public static bool SamePath(string repoPath, string logPath)
    {
        var a = repoPath.Replace('\\', '/').TrimStart('/');
        var b = logPath.Replace('\\', '/').TrimStart('/');
        return a.Length > 0 && b.Length > 0
            && (string.Equals(a, b, StringComparison.OrdinalIgnoreCase) || a.EndsWith("/" + b, StringComparison.OrdinalIgnoreCase));
    }

    private static bool SameFolder(string repoPath, string logPath)
    {
        var folder = Folder(logPath);
        var repoFolder = Folder(repoPath);
        return folder.Length > 0 && repoFolder.Length > 0 && SamePath(repoFolder, folder);
    }

    private static string Folder(string path)
    {
        var p = path.Replace('\\', '/');
        var slash = p.LastIndexOf('/');
        return slash > 0 ? p[..slash] : "";
    }

    private static string FileName(string path)
    {
        var p = path.Replace('\\', '/');
        return p[(p.LastIndexOf('/') + 1)..];
    }

    private static string FirstLine(string text)
    {
        var line = text.Replace("\r", "", StringComparison.Ordinal).Split('\n')[0].Trim();
        return line.Length <= 120 ? line : line[..119] + "…";
    }

    private static string Short(string sha) => sha.Length > 7 ? sha[..7] : sha;

    private static int Count(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : 0;
}
