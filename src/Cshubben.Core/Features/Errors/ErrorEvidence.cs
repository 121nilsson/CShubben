using System.Globalization;
using System.Text;

namespace Cshubben.Core.Features.Errors;

/// <summary>
/// What the Errors page already knows about an error and its surroundings, handed to Claude next to the code: how the application
/// is doing, when the spike began and which deployment came just before it, the other errors of the application, the recent
/// deployments and the log lines around the error. Without it Claude only sees one log line and one file.
/// </summary>
/// <param name="App">The application and how its latest hour compares with normal.</param>
/// <param name="Window">The time range the counts and groups belong to.</param>
/// <param name="Onset">When the spike of the application began; null when it is not spiking.</param>
/// <param name="SpikeDeploy">The deployment shortly before the spike began, when there is one.</param>
/// <param name="WeeklyLine">The sentence that compares now with the same time last week (or says that it cannot); null when there is nothing to say.</param>
/// <param name="GroupsComplete">False when older log lines were cut off, so a first appearance is not known (see <see cref="GroupSampling"/>).</param>
/// <param name="Groups">Every error group of the application, including the one being analysed.</param>
/// <param name="Deploys">The recent deployments of the repository the application is bound to; empty when none are known.</param>
public sealed record ErrorEvidence(
    AppSpike App,
    ErrorWindow Window,
    DateTimeOffset? Onset,
    DeployLink? SpikeDeploy,
    string? WeeklyLine,
    bool GroupsComplete,
    IReadOnlyList<ErrorGroup> Groups,
    IReadOnlyList<DeployedVersion> Deploys)
{
    /// <summary>The status of the error group that is analysed.</summary>
    public GroupStatus Status { get; init; } = GroupStatus.Ongoing;

    /// <summary>The deployment the error group first showed up after, when there is one.</summary>
    public DeployLink? FirstSeenDeploy { get; init; }

    /// <summary>
    /// The log lines of the same pod around the error, oldest first. Null when they could not be read; empty when there were none.
    /// </summary>
    public IReadOnlyList<LogEntry>? LogContext { get; init; }

    /// <summary>The commits of the deployment the error came with, ranked against its stack trace; null when not looked for.</summary>
    public SuspectReport? Suspects { get; init; }

    /// <summary>The issue made for this error, when there is one.</summary>
    public KnownIssue? Issue { get; init; }

    /// <summary>The same evidence for one error group of the application.</summary>
    public ErrorEvidence ForGroup(GroupStatus status, DeployLink? firstSeenDeploy, KnownIssue? issue = null) =>
        this with { Status = status, FirstSeenDeploy = firstSeenDeploy, Issue = issue, Suspects = null };
}

/// <summary>Which log lines around an error are read and how many of them are kept. Pure, so the choice is tested.</summary>
public static class LogContextWindow
{
    /// <summary>How long before the error to read: what led up to it matters most.</summary>
    public static readonly TimeSpan Before = TimeSpan.FromSeconds(90);

    /// <summary>How long after the error to read.</summary>
    public static readonly TimeSpan After = TimeSpan.FromSeconds(30);

    /// <summary>The most lines asked from the log source.</summary>
    public const int FetchLimit = 200;

    /// <summary>The most lines that go into the prompt.</summary>
    public const int MaxLines = 60;

    /// <summary>A log line is cut to this many characters in the prompt.</summary>
    public const int MaxLineChars = 300;

    /// <summary>
    /// At most <paramref name="max"/> lines: the ones closest in time to <paramref name="at"/>, without duplicates, oldest first.
    /// </summary>
    public static IReadOnlyList<LogEntry> Select(IReadOnlyList<LogEntry> lines, DateTimeOffset at, int max = MaxLines)
    {
        if (lines.Count == 0) return lines;

        return lines
            .Distinct()
            .OrderBy(l => Math.Abs((l.At - at).Ticks))
            .ThenBy(l => l.At)
            .Take(Math.Max(1, max))
            .OrderBy(l => l.At)
            .ToList();
    }

    /// <summary>The first non-empty line of a log message, cut to <paramref name="max"/> characters.</summary>
    public static string FirstLine(string? message, int max = MaxLineChars)
    {
        if (string.IsNullOrEmpty(message)) return "";

        foreach (var raw in message.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            return line.Length <= max ? line : line[..(max - 1)] + "…";
        }

        return "";
    }
}

/// <summary>The part of the error prompt that comes from <see cref="ErrorEvidence"/>, and the sentence that says what was included.</summary>
public static class ErrorEvidenceText
{
    private const int MaxOtherGroups = 8;
    private const int MaxDeploys = 6;
    private const int MaxEarlierLines = 4;
    private const int EarlierLineChars = 240;

    /// <summary>
    /// The sections of the prompt, each starting with a "--- title ---" line and ending with a line break. Everything that comes from
    /// logs goes through <paramref name="safe"/> (the redaction), the rest is built from numbers and names the app knows.
    /// </summary>
    public static string Render(ErrorEvidence evidence, ErrorGroup group, DateTimeOffset now, Func<string?, string> safe)
    {
        var sb = new StringBuilder();
        Timeline(sb, evidence, group, now);
        Tracking(sb, evidence, safe);
        Suspects(sb, evidence, safe);
        OtherErrors(sb, evidence, group, now, safe);
        RecentDeploys(sb, evidence);
        EarlierLines(sb, group, safe);
        LogLines(sb, evidence, group, safe);
        return sb.ToString();
    }

    /// <summary>"Also shown to Claude: the spike timeline, 3 other errors of the application and 42 log lines around the error."</summary>
    public static string Describe(ErrorEvidence evidence, ErrorGroup group)
    {
        var parts = new List<string> { "the spike timeline" };

        var others = evidence.Groups.Count(g => !string.Equals(g.Key, group.Key, StringComparison.Ordinal));
        if (others > 0) parts.Add(Count(others, "other error", "other errors") + " of the application");
        if (evidence.Deploys.Count > 0) parts.Add(Count(Math.Min(evidence.Deploys.Count, MaxDeploys), "recent deployment", "recent deployments"));
        if (evidence.Suspects is { } suspects) parts.Add(suspects.Suspects.Count == 0 ? "the commits of the deployment (none touch the stack trace)" : Count(suspects.Suspects.Count, "suspect commit", "suspect commits"));
        if (evidence.Issue is { } issue) parts.Add("Linear issue " + issue.Identifier);
        if (evidence.LogContext is { Count: > 0 } lines) parts.Add(Count(lines.Count, "log line", "log lines") + " around the error");

        var text = "Also shown to Claude: " + Join(parts) + ".";
        return evidence.LogContext is null ? text + " The log lines around the error could not be read." : text;
    }

    private static void Timeline(StringBuilder sb, ErrorEvidence e, ErrorGroup group, DateTimeOffset now)
    {
        var app = e.App;
        sb.Append("\n--- Spike and timeline (times are UTC) ---\n");
        sb.Append("Application ").Append(app.App).Append(": ")
            .Append(PerHour(app.Now, e.Window)).Append(" errors/h in the latest hour against a typical ")
            .Append(PerHour(app.Baseline, e.Window)).Append(" errors/h before it (")
            .Append(ErrorsText.Factor(app.Factor)).Append(", ").Append(ErrorsText.TrendWord(app.Trend)).Append("); ")
            .Append(app.IsSpike ? "counted as a spike" : "not counted as a spike").Append(".\n");

        if (e.WeeklyLine is { Length: > 0 } weekly) sb.Append(weekly).Append('\n');

        if (e.Onset is { } onset)
        {
            sb.Append("The spike began ").Append(Utc(onset)).Append(" (").Append(ErrorsText.Ago(onset, now)).Append(')');
            if (e.SpikeDeploy is { } link) sb.Append(", ").Append(ErrorsText.AfterDeploy(link));
            else if (e.Deploys.Count == 0) sb.Append("; no deployments are known for this application");
            else sb.Append("; no deployment in the ").Append(ErrorsText.Span(DeployCorrelation.SpikeWindow)).Append(" before it");
            sb.Append(".\n");
        }

        sb.Append("This error is ").Append(GroupStatuses.Label(e.Status).ToLowerInvariant()).Append(". ");
        if (e.GroupsComplete && ErrorsText.HistorySentence(group, e.Window) is { } history) sb.Append(history).Append(' ');
        if (group.Kind == ErrorKind.Expected)
            sb.Append(ExpectedErrors.Sentence(ErrorFingerprints.Of(group.Samples is { Count: > 0 } s ? s[0].Message : null).ExceptionType)).Append(' ');
        if (!e.GroupsComplete)
        {
            sb.Append("Its first appearance is not known: older log lines were cut off.");
        }
        else if (e.FirstSeenDeploy is { } first)
        {
            sb.Append(ErrorsText.DeployLine("It was first seen", first)).Append('.');
        }
        else if (group.FirstSeen < e.Window.Start + TimeSpan.FromHours(1))
        {
            sb.Append("It was already there when the 24 h window began, so it did not start with a deployment.");
        }
        else
        {
            sb.Append("It was first seen ").Append(Utc(group.FirstSeen));
            sb.Append(e.Deploys.Count == 0
                ? "; no deployments are known for this application."
                : "; no deployment in the " + ErrorsText.Span(DeployCorrelation.NewErrorWindow) + " before it.");
        }

        sb.Append('\n');
    }

    private static void OtherErrors(StringBuilder sb, ErrorEvidence e, ErrorGroup group, DateTimeOffset now, Func<string?, string> safe)
    {
        var others = e.Groups
            .Where(g => !string.Equals(g.Key, group.Key, StringComparison.Ordinal))
            .OrderByDescending(g => g.Count)
            .ToList();

        sb.Append("\n--- Other errors in ").Append(e.App.App).Append(" (24 h) ---\n");
        if (others.Count == 0)
        {
            sb.Append("No other kind of error in the log lines that were read.\n");
            return;
        }

        foreach (var other in others.Take(MaxOtherGroups))
        {
            var status = GroupStatuses.Label(GroupStatuses.Of(other, e.Window, now, e.GroupsComplete)).ToLowerInvariant();
            sb.Append("- ").Append(safe(other.Title).Replace('\n', ' ').Trim()).Append(": ")
                .Append(other.Count.ToString(CultureInfo.InvariantCulture)).Append(other.Count == 1 ? " error" : " errors")
                .Append(", first ").Append(Utc(other.FirstSeen)).Append(", last ").Append(Utc(other.LastSeen))
                .Append(", ").Append(status).Append('\n');
        }

        if (others.Count > MaxOtherGroups)
            sb.Append("(and ").Append((others.Count - MaxOtherGroups).ToString(CultureInfo.InvariantCulture)).Append(" more)\n");
    }

    private static void RecentDeploys(StringBuilder sb, ErrorEvidence e)
    {
        if (e.Deploys.Count == 0) return;

        var health = ReleaseHealth.Build(e.App.Counts, e.Window, e.Deploys, e.Groups, e.Window.End);
        sb.Append("\n--- Recent deployments of the bound repository (newest first) ---\n");
        foreach (var d in e.Deploys.OrderByDescending(x => x.DeployedAt).Take(MaxDeploys))
        {
            sb.Append("- ").Append(Utc(d.DeployedAt)).Append(' ').Append(Short(d.Sha)).Append(" to ").Append(d.Environment);
            if (d.Ref.Length > 0) sb.Append(" from ").Append(d.Ref);
            if (d.Creator.Length > 0) sb.Append(" by ").Append(d.Creator);
            if (health.FirstOrDefault(r => r.Deploy == d) is { } row) sb.Append(": ").Append(ReleaseHealth.Describe(row));
            sb.Append('\n');
        }
    }

    private static void Tracking(StringBuilder sb, ErrorEvidence e, Func<string?, string> safe)
    {
        if (e.Issue is not { } issue) return;
        sb.Append("\n--- Issue tracker ---\n");
        sb.Append("This error is tracked in Linear as ").Append(issue.Identifier).Append(" (").Append(issue.State).Append("): ")
            .Append(safe(issue.Title).Replace('\n', ' ').Trim()).Append('.');
        if (issue.Done) sb.Append(" The issue is closed, but the error is still happening: the fix may not work or not be deployed.");
        sb.Append('\n');
    }

    private static void Suspects(StringBuilder sb, ErrorEvidence e, Func<string?, string> safe)
    {
        if (e.Suspects is not { } report) return;
        sb.Append("\n--- Suspect commits (matched against the stack trace by file and line) ---\n");
        sb.Append(safe(SuspectCommits.Describe(report))).Append('\n');
    }

    private static void EarlierLines(StringBuilder sb, ErrorGroup group, Func<string?, string> safe)
    {
        if (group.Samples is not { Count: > 1 } samples) return;

        sb.Append("\n--- Earlier lines of this error (newest first, first line of each) ---\n");
        foreach (var line in samples.Skip(1).Take(MaxEarlierLines))
        {
            sb.Append("- ").Append(Utc(line.At));
            if (line.Pod.Length > 0) sb.Append(" pod ").Append(line.Pod);
            sb.Append(": ").Append(LogContextWindow.FirstLine(safe(line.Message), EarlierLineChars)).Append('\n');
        }
    }

    private static void LogLines(StringBuilder sb, ErrorEvidence e, ErrorGroup group, Func<string?, string> safe)
    {
        var anchor = group.Samples is { Count: > 0 } samples ? samples[0] : null;

        sb.Append("\n--- Log lines around the error");
        if (anchor is not null)
        {
            sb.Append(" (").Append(anchor.Pod.Length > 0 ? "pod " + anchor.Pod + ", " : "")
                .Append("around ").Append(Utc(anchor.At)).Append(')');
        }

        sb.Append(" ---\n");

        if (e.LogContext is null)
        {
            sb.Append("These lines could not be read, so what the application logged just before the error is not known.\n");
            return;
        }

        if (e.LogContext.Count == 0)
        {
            sb.Append("No log lines were found for that pod in that time, or the log source cannot read them.\n");
            return;
        }

        sb.Append("A line starting with > is the error itself. Each line is cut after its first line of text.\n");
        foreach (var line in e.LogContext)
        {
            var mark = anchor is not null && line.At == anchor.At ? "> " : "  ";
            sb.Append(mark)
                .Append(line.At.UtcDateTime.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture)).Append("Z ")
                .Append(line.Level.Length > 0 ? line.Level : "-").Append(' ')
                .Append(LogContextWindow.FirstLine(safe(line.Message))).Append('\n');
        }
    }

    private static string Utc(DateTimeOffset at) => at.UtcDateTime.ToString("u", CultureInfo.InvariantCulture);

    private static string Short(string sha) => sha.Length > 7 ? sha[..7] : sha;

    private static string PerHour(double perBucket, ErrorWindow window)
    {
        var perHour = perBucket * TimeSpan.FromHours(1).TotalSeconds / window.Step.TotalSeconds;
        return perHour < 10
            ? perHour.ToString("0.#", CultureInfo.InvariantCulture)
            : Math.Round(perHour).ToString("0", CultureInfo.InvariantCulture);
    }

    private static string Count(int n, string one, string many) => n.ToString(CultureInfo.InvariantCulture) + " " + (n == 1 ? one : many);

    private static string Join(IReadOnlyList<string> parts) =>
        parts.Count == 1 ? parts[0] : string.Join(", ", parts.Take(parts.Count - 1)) + " and " + parts[^1];
}
