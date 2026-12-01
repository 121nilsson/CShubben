namespace Cshubben.Core.Features.Errors;

/// <summary>What the page reads errors from. Grafana in real use, generated data for demos and screenshots.</summary>
public interface IErrorSource
{
    /// <summary>True when the data is made up.</summary>
    bool IsDemo { get; }

    /// <summary>
    /// The most log lines <see cref="LoadGroupsAsync"/> reads for one application (newest first). When the groups add up to this many,
    /// older lines were cut off (see <see cref="GroupSampling"/>).
    /// </summary>
    int LineLimit { get; }

    /// <summary>Counts per application for the last 24 hours, analysed.</summary>
    Task<ErrorsSnapshot> LoadAsync(CancellationToken cancellationToken = default);

    /// <summary>The error groups of one application for the last 24 hours, most frequent first.</summary>
    Task<IReadOnlyList<ErrorGroup>> LoadGroupsAsync(string app, CancellationToken cancellationToken = default);

    /// <summary>
    /// Counts per application for the two hours that start where the latest hour of <paramref name="current"/> started one week ago
    /// (see <see cref="WeeklyBaseline"/>), after checking that the logs reach back that far.
    /// </summary>
    Task<LastWeekLogs> LoadLastWeekAsync(ErrorWindow current, CancellationToken cancellationToken = default);

    /// <summary>
    /// The log lines of any level that one pod (the whole application when <paramref name="pod"/> is empty) wrote between
    /// <paramref name="from"/> and <paramref name="to"/>, oldest first, at most <paramref name="limit"/>. What the application did just
    /// before an error is often the cause. A source that cannot read them returns nothing.
    /// </summary>
    Task<IReadOnlyList<LogEntry>> LoadAroundAsync(
        string app, string pod, DateTimeOffset from, DateTimeOffset to, int limit, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<LogEntry>>(Array.Empty<LogEntry>());

    /// <summary>
    /// Slow database queries and other calls, slow endpoints and calls repeated inside one request, for the last 24 hours. A source
    /// without timing data (Loki) returns <see cref="PerformanceReport.NotSupported"/>.
    /// </summary>
    Task<PerformanceReport> LoadPerformanceAsync(string app, CancellationToken cancellationToken = default) =>
        Task.FromResult(PerformanceReport.NotSupported);

    /// <summary>
    /// Kinds of error, in any application, first seen within <paramref name="recent"/> that the logs did not show in the days before
    /// (see <see cref="SignatureGrouping.New"/>): a new bug is found while it is still rare. A source that cannot look back (Loki) returns nothing.
    /// </summary>
    Task<IReadOnlyList<NewSignature>> LoadNewSignaturesAsync(TimeSpan recent, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<NewSignature>>(Array.Empty<NewSignature>());

    /// <summary>
    /// Everything recorded for one operation (a request and the calls, exceptions and log lines it caused, in every application) near
    /// <paramref name="around"/>. Null when the source cannot follow operations (Loki).
    /// </summary>
    Task<OperationTrace?> LoadOperationAsync(string operationId, DateTimeOffset around, CancellationToken cancellationToken = default) =>
        Task.FromResult<OperationTrace?>(null);
}

/// <summary>What to read from Grafana. The caller builds it from the settings (this slice does not know about settings).</summary>
/// <param name="Namespace">Value of the namespace label, for example "default".</param>
/// <param name="IncludeWarnings">Also read warnings, not only errors.</param>
/// <param name="LokiDatasource">uid of the Loki data source, or empty to use the first one.</param>
/// <param name="KnownApps">Applications to show even when they had no errors.</param>
public sealed record ErrorsQuery(string Namespace, bool IncludeWarnings, string LokiDatasource, IReadOnlyList<string> KnownApps);

/// <summary>Reads errors from Grafana (Loki).</summary>
public sealed class GrafanaErrorSource : IErrorSource
{
    private readonly GrafanaClient _client;
    private readonly ErrorsQuery _query;
    private readonly Func<DateTimeOffset> _clock;
    private LokiDatasource? _source;

    public GrafanaErrorSource(GrafanaClient client, ErrorsQuery query, Func<DateTimeOffset>? clock = null)
    {
        _client = client;
        _query = query;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public bool IsDemo => false;

    public int LineLimit => GroupSampling.MaxLines;

    public async Task<ErrorsSnapshot> LoadAsync(CancellationToken cancellationToken = default)
    {
        var source = await SourceAsync(cancellationToken).ConfigureAwait(false);
        var now = _clock();
        var window = ErrorWindow.Default(now);
        var series = await _client.GetErrorSeriesAsync(source, window, _query.Namespace, _query.IncludeWarnings, cancellationToken)
            .ConfigureAwait(false);
        return ErrorsOverview.Build(window, series, _query.KnownApps, now);
    }

    public async Task<IReadOnlyList<ErrorGroup>> LoadGroupsAsync(string app, CancellationToken cancellationToken = default)
    {
        var source = await SourceAsync(cancellationToken).ConfigureAwait(false);
        var window = ErrorWindow.Default(_clock());
        var lines = await _client.GetErrorLinesAsync(source, window, _query.Namespace, app, _query.IncludeWarnings, LineLimit, cancellationToken)
            .ConfigureAwait(false);
        return ErrorGrouping.Group(lines, window);
    }

    public async Task<LastWeekLogs> LoadLastWeekAsync(ErrorWindow current, CancellationToken cancellationToken = default)
    {
        var source = await SourceAsync(cancellationToken).ConfigureAwait(false);
        var window = WeeklyBaseline.WindowFor(current);
        if (!await _client.HasLogsAsync(source, window, _query.Namespace, cancellationToken).ConfigureAwait(false))
            return new LastWeekLogs(Array.Empty<ErrorSeries>(), false);

        var series = await _client.GetErrorSeriesAsync(source, window, _query.Namespace, _query.IncludeWarnings, cancellationToken).ConfigureAwait(false);
        return new LastWeekLogs(series, true);
    }

    public async Task<IReadOnlyList<LogEntry>> LoadAroundAsync(
        string app, string pod, DateTimeOffset from, DateTimeOffset to, int limit, CancellationToken cancellationToken = default)
    {
        var source = await SourceAsync(cancellationToken).ConfigureAwait(false);
        return await _client.GetLinesBetweenAsync(source, from, to, _query.Namespace, app, pod, limit, cancellationToken).ConfigureAwait(false);
    }

    private async Task<LokiDatasource> SourceAsync(CancellationToken cancellationToken) =>
        _source ??= await _client.ResolveAsync(_query.LokiDatasource, cancellationToken).ConfigureAwait(false);
}
