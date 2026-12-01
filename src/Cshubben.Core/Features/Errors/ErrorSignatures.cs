namespace Cshubben.Core.Features.Errors;

/// <summary>One error signature of one application as the log service counted it (see <see cref="AzureKql.Signatures"/>).</summary>
/// <param name="Signature">The service's key: <c>x|</c> ProblemId, <c>t|</c> message template or <c>m|</c> normalised text.</param>
/// <param name="Sample">The newest row in full, in the shape <see cref="ErrorFingerprints"/> reads.</param>
/// <param name="Counts">Errors per bucket of the window; empty when not asked for.</param>
/// <param name="FirstBefore">Earliest sighting in the days before the window, null when not seen there.</param>
/// <param name="LastBefore">Latest sighting before the window, null when not seen there.</param>
public sealed record SignatureRow(
    string App,
    string Signature,
    int Count,
    DateTimeOffset FirstSeen,
    DateTimeOffset LastSeen,
    IReadOnlyList<string> Pods,
    LogEntry Sample,
    IReadOnlyList<int> Counts,
    DateTimeOffset? FirstBefore,
    DateTimeOffset? LastBefore);

/// <summary>A kind of error that an application had not logged in the days before it appeared.</summary>
/// <param name="Key">The fingerprint (<see cref="ErrorFingerprint.Key"/>), so it matches the group on the Errors page.</param>
/// <param name="LookbackDays">How many days before it the logs were searched.</param>
public sealed record NewSignature(string App, string Key, string Title, int Count, DateTimeOffset FirstSeen, DateTimeOffset LastSeen, int LookbackDays);

/// <summary>Turns signatures counted by the log service into the error groups of the page. Pure, so every rule is tested.</summary>
public static class SignatureGrouping
{
    private const int MaxSamples = 5;

    /// <summary>
    /// The groups of one application: signatures with the same fingerprint are merged (one exception type and frame can have several
    /// ProblemIds), each gets a <see cref="GroupHistory"/> of <paramref name="lookbackDays"/>, and the newest
    /// <paramref name="lines"/> give the samples. Not seen before first, then most frequent, at most <paramref name="max"/>.
    /// </summary>
    public static IReadOnlyList<ErrorGroup> Build(
        IReadOnlyList<SignatureRow> rows, IReadOnlyList<LogEntry> lines, ErrorWindow window, int lookbackDays, int max = GroupSampling.MaxGroups)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(lines);
        var fromLines = ErrorGrouping.Group(lines, window, int.MaxValue).ToDictionary(g => g.Key, StringComparer.Ordinal);

        var merged = new Dictionary<string, Merge>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var fingerprint = ErrorFingerprints.Of(row.Sample.Message);
            if (!merged.TryGetValue(fingerprint.Key, out var merge))
            {
                merge = new Merge(fingerprint, window.Buckets);
                merged[fingerprint.Key] = merge;
            }

            merge.Add(row);
        }

        return merged.Values
            .Select(m => m.Build(fromLines.GetValueOrDefault(m.Fingerprint.Key), lookbackDays))
            .OrderBy(g => g.History is { Known: true, SeenBefore: false } ? 0 : 1)
            .ThenByDescending(g => g.Count)
            .ThenByDescending(g => g.LastSeen)
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .Take(max)
            .ToList();
    }

    /// <summary>
    /// The new signatures of all applications, merged per application and fingerprint, newest first. Empty when the logs do not reach
    /// back two days: with less, an error that comes once a day would look new every day. Expected rejections are left out: no toast for them.
    /// </summary>
    public static IReadOnlyList<NewSignature> New(IReadOnlyList<SignatureRow> rows, int lookbackDays)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (lookbackDays < 2) return Array.Empty<NewSignature>();

        return rows
            .Select(r => (Row: r, Fingerprint: ErrorFingerprints.Of(r.Sample.Message)))
            .Where(x => x.Fingerprint.Kind != ErrorKind.Expected)
            .GroupBy(x => (App: x.Row.App.ToLowerInvariant(), x.Fingerprint.Key))
            .Select(g =>
            {
                var newest = g.OrderByDescending(x => x.Row.LastSeen).First();
                return new NewSignature(
                    newest.Row.App,
                    g.Key.Key,
                    TitleOf(newest.Fingerprint, newest.Row.Sample),
                    g.Sum(x => x.Row.Count),
                    g.Min(x => x.Row.FirstSeen),
                    g.Max(x => x.Row.LastSeen),
                    lookbackDays);
            })
            .OrderByDescending(s => s.FirstSeen)
            .ThenBy(s => s.App, StringComparer.Ordinal)
            .ThenBy(s => s.Key, StringComparer.Ordinal)
            .ToList();
    }

    // As in ErrorGrouping: a message keeps its real text in the title, the key has the placeholders.
    private static string TitleOf(ErrorFingerprint fingerprint, LogEntry newest) =>
        fingerprint.Kind == ErrorKind.Message ? ErrorFingerprints.DisplayMessage(newest.Message) ?? fingerprint.Title : fingerprint.Title;

    private sealed class Merge
    {
        private readonly int[] _counts;
        private readonly HashSet<string> _pods = new(StringComparer.Ordinal);
        private int _count;
        private DateTimeOffset _first = DateTimeOffset.MaxValue;
        private DateTimeOffset _last = DateTimeOffset.MinValue;
        private DateTimeOffset? _firstBefore;
        private DateTimeOffset? _lastBefore;
        private LogEntry? _newest;

        public Merge(ErrorFingerprint fingerprint, int buckets)
        {
            Fingerprint = fingerprint;
            _counts = new int[buckets];
        }

        public ErrorFingerprint Fingerprint { get; }

        public void Add(SignatureRow row)
        {
            _count += row.Count;
            if (row.FirstSeen < _first) _first = row.FirstSeen;
            if (row.LastSeen > _last) _last = row.LastSeen;
            foreach (var pod in row.Pods) if (pod.Length > 0) _pods.Add(pod);
            if (row.Sample.Pod.Length > 0) _pods.Add(row.Sample.Pod);
            for (var i = 0; i < Math.Min(_counts.Length, row.Counts.Count); i++) _counts[i] += row.Counts[i];
            if (row.FirstBefore is { } fb && (_firstBefore is null || fb < _firstBefore)) _firstBefore = fb;
            if (row.LastBefore is { } lb && (_lastBefore is null || lb > _lastBefore)) _lastBefore = lb;
            if (_newest is null || row.Sample.At > _newest.At) _newest = row.Sample;
        }

        public ErrorGroup Build(ErrorGroup? fromLines, int lookbackDays)
        {
            // Without counts per bucket from the service (the series did not come back), the lines are the best there is.
            IReadOnlyList<int> counts = _counts.Sum() == 0 && fromLines is not null ? fromLines.Counts : _counts;
            var samples = fromLines?.Samples is { Count: > 0 } s ? s.Take(MaxSamples).ToList() : new List<LogEntry> { _newest! };
            var history = lookbackDays > 0 ? new GroupHistory(lookbackDays, _firstBefore, _lastBefore) : new GroupHistory(0, null, null);
            return new ErrorGroup(
                Fingerprint.Key,
                TitleOf(Fingerprint, samples[0]),
                Fingerprint.Detail,
                Fingerprint.Hint,
                Fingerprint.Kind,
                _count,
                _first,
                _last,
                _pods.OrderBy(p => p, StringComparer.Ordinal).ToList(),
                counts,
                Fingerprint.Method,
                Fingerprint.File,
                Fingerprint.Line,
                samples,
                history);
        }
    }
}
