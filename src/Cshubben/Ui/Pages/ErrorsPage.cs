using Cshubben.Core.Features.Errors;
using Cshubben.Core.Features.Settings;
using Cshubben.Core.Logic;
using Cshubben.Services;
using Cshubben.Ui.Assist;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Layout;
using Microsoft.UI.Xaml;
using static Microsoft.UI.Reactor.Factories;

namespace Cshubben.Ui.Pages;

/// <summary>
/// Errors: which applications have errors in the logs, which ones are spiking, and what the errors are. A list of applications
/// on the left (rate, trend, a small chart), the picked application on the right (a bigger chart of the last six hours and the
/// error groups). The page only exists while the module is switched on in Settings. Deployments of the bound repository are marked on
/// the charts, a spike is tied to the deployment before it, error groups show whether they are new or rising and can be sorted,
/// and summaries can be copied. Claude's analysis is in <see cref="ErrorAnalysisPanel"/>.
/// </summary>
/// <summary>Which application the Errors page should open on, set when a spike toast is clicked.</summary>
static class ErrorsFocus
{
    private static string? _pending;

    public static void Request(string app) => _pending = app;

    /// <summary>The requested application, once.</summary>
    public static string? Take()
    {
        var app = _pending;
        _pending = null;
        return app;
    }
}

sealed class ErrorsPage : Component<PageContext>
{
    private const int ListBars = 36;
    private const int ChartBars = 72;

    public static Element Build(PageContext ctx) => Component<ErrorsPage, PageContext>(ctx);

    /// <summary>The sidebar badge: how many applications are spiking, from the last snapshot read (none before the first read).</summary>
    public static PageBadge? Badge(PageContext ctx)
    {
        var resolved = ErrorsServices.SourceFor(ctx.Services, ctx.Settings.Errors);
        var snapshot = resolved is { } r ? PageCaches.Errors.Peek(r.Key) : null;
        return snapshot is { Spiking: > 0 } ? new PageBadge(snapshot.Spiking, Tone.Danger) : null;
    }

    public override Element Render()
    {
        var ctx = Props;
        var errors = ctx.Settings.Errors;

        var (windowWidth, _) = UseWindowSize();
        var narrow = windowWidth < 900;
        var (tick, setTick) = UseState(0, true);
        var focus = ErrorsFocus.Take();
        var (picked, setPicked) = UseState(focus ?? "");
        var (showDetail, setShowDetail) = UseState(focus is not null);
        var (quietOpen, setQuietOpen) = UseState(false);
        var (expanded, setExpanded) = UseState("");
        var (sort, setSort) = UseState(GroupSort.Frequent);

        var resolved = ErrorsServices.SourceFor(ctx.Services, errors);
        var sourceKey = resolved?.Key ?? "";

        var overview = UseResource<ErrorsSnapshot>(
            async ct =>
            {
                if (resolved is not { } r) return ErrorsSnapshot.Empty(DateTimeOffset.UtcNow);
                return await PageCaches.Errors.GetAsync(r.Key, PageCaches.ErrorsTtl, () => r.Source.LoadAsync(ct));
            },
            new object[] { sourceKey, tick });

        var snapshot = Parts.Peek(overview) ?? (resolved is { } cached ? PageCaches.Errors.Peek(cached.Key) : null);
        var selected = Pick(snapshot, picked);

        var groups = UseResource<IReadOnlyList<ErrorGroup>>(
            async ct =>
            {
                if (resolved is not { } r || selected is null) return Array.Empty<ErrorGroup>();
                return await PageCaches.ErrorGroups.GetAsync(
                    ErrorsServices.GroupsKey(r.Key, selected.App), PageCaches.ErrorsTtl, () => r.Source.LoadGroupsAsync(selected.App, ct));
            },
            new object[] { sourceKey, selected?.App ?? "", tick });

        // Deployments are a bonus: without them (not bound, no GitHub) the page is complete, only without markers.
        var deploys = UseResource<IReadOnlyList<DeployedVersion>>(
            async ct =>
            {
                if (resolved is not { } r || selected is null) return Array.Empty<DeployedVersion>();
                return await ErrorsServices.DeploysAsync(ctx.Services, errors, r.Key, selected.App, r.Source.IsDemo, ct);
            },
            new object[] { sourceKey, selected?.App ?? "", tick });

        // Same hour a week ago, for "usual for this time of week". Also a bonus: null when it cannot be read.
        var lastWeek = UseResource<LastWeekLogs?>(
            async ct => resolved is { } r && snapshot is not null ? await ErrorsServices.LastWeekAsync(r.Source, r.Key, snapshot.Window, ct) : null,
            new object[] { sourceKey, tick, snapshot?.Window.End.ToUnixTimeSeconds() ?? 0L });

        // Which errors already have a Linear issue (made from this page before): one query per application, a bonus like the deployments.
        var foundGroups = Parts.Peek(groups);
        var known = UseResource<IReadOnlyDictionary<string, KnownIssue>>(
            async ct => selected is null || foundGroups is null
                ? new Dictionary<string, KnownIssue>()
                : await ErrorLoop.KnownIssuesAsync(selected.App, foundGroups, ct),
            new object[] { sourceKey, selected?.App ?? "", foundGroups?.Count ?? -1, tick });

        void Refresh()
        {
            if (selected is not null) ErrorLoop.ForgetIssues(selected.App);
            if (resolved is { } r)
            {
                PageCaches.Errors.Remove(r.Key);
                if (snapshot is not null) PageCaches.ErrorLastWeek.Remove(ErrorsServices.LastWeekKey(r.Key, snapshot.Window));
                if (selected is not null)
                {
                    PageCaches.ErrorGroups.Remove(ErrorsServices.GroupsKey(r.Key, selected.App));
                    if (RepoBindings.RepoFor(errors, selected.App) is { } bound)
                        PageCaches.ErrorDeploys.Remove(ErrorsServices.DeploysKey(r.Key, bound, ErrorEnvironment.Guess(errors.Workspace, errors.ResourceGroup, errors.Namespace)));
                }
            }

            setTick(tick + 1);
        }

        var loading = Parts.IsLoading(overview) || overview is AsyncValue<ErrorsSnapshot>.Reloading;
        var subtitle = snapshot is null
            ? "Error spikes from your logs"
            : ErrorsText.Summary(snapshot) + " · updated " + ErrorsText.Ago(snapshot.At, DateTimeOffset.UtcNow) + (resolved?.Source.IsDemo == true ? " · demo data" : "");

        var header = Grid(
            columns: [GridSize.Star(), GridSize.Auto],
            rows: [GridSize.Auto],
            Kit.PageHeader("Errors", subtitle).Grid(column: 0),
            // A fixed slot, so the header does not shift when the button turns into a spinner.
            Border((loading
                    ? ProgressRing().IsActive().Width(18).Height(18)
                    : (Element)Button("Refresh", Refresh).SubtleButton().AutomationName("Refresh errors"))
                    .HAlign(HorizontalAlignment.Right).VAlign(VerticalAlignment.Center))
                .Width(96).Height(36).VAlign(VerticalAlignment.Top).Margin(8, 0, 0, 0).Grid(column: 1));

        Element content;
        if (resolved is null)
        {
            var grafana = errors.Source == ErrorsSettings.SourceGrafana;
            content = Kit.Banner(Tone.Accent, grafana ? "Connect Grafana" : "Connect the log service",
                grafana
                    ? "Add the Grafana address and a service account token in Settings to start reading the logs."
                    : "Add the MCP address, workspace and resource group in Settings, then sign in, to start reading the logs.",
                "Open Settings", ctx.OpenSettings);
        }
        else if (snapshot is null)
        {
            content = overview is AsyncValue<ErrorsSnapshot>.Error failed
                ? FailureView.Banner(ErrorText.Classify(failed.Exception, ServiceName(errors)), Refresh, ctx.OpenSettings)
                : Card(Parts.Busy("Reading the logs…"));
        }
        else
        {
            var now = DateTimeOffset.UtcNow;
            if (snapshot.Apps.Count == 0)
            {
                content = Card(Kit.Muted("No applications with errors in the last 24 hours. Bind applications to repositories in Settings to list them here even when they are quiet."));
            }
            else
            {
                void Pick(string app)
                {
                    setPicked(app);
                    setShowDetail(true);
                }

                var list = AppList(snapshot, selected, Pick, quietOpen, setQuietOpen);
                var detail = selected is null
                    ? Card(Kit.Muted("Pick an application."))
                    : Detail(ctx, errors, resolved.Value.Source, resolved.Value.Key, snapshot, selected, groups, deploys, Parts.Peek(lastWeek), Parts.Peek(known), resolved?.Source.LineLimit ?? GroupSampling.MaxLines, resolved?.Source.IsDemo == true, now, Refresh, expanded, setExpanded, sort, setSort);

                if (narrow)
                {
                    // Narrow windows: one pane at a time, the list or the picked application with a Back button.
                    content = showDetail && selected is not null
                        ? VStack(12,
                            Button("← Applications", () => setShowDetail(false)).SubtleButton().HAlign(HorizontalAlignment.Left).AutomationName("Back to the application list"),
                            detail)
                        : list;
                }
                else
                {
                    content = Grid(
                        columns: [GridSize.Px(320), GridSize.Star()],
                        rows: [GridSize.Auto],
                        list.Grid(column: 0),
                        detail.Margin(16, 0, 0, 0).Grid(column: 1));
                }
            }
        }

        return ScrollView(Kit.Capped(
            FlexColumn(header, content).FlexPadding(24, 16), 2400));
    }

    private static string ServiceName(ErrorsSettings errors) => errors.Source == ErrorsSettings.SourceGrafana ? "Grafana" : "The log service";

    /// <summary>The picked application if it is still there, else the worst one (the list is already ordered).</summary>
    private static AppSpike? Pick(ErrorsSnapshot? snapshot, string picked) =>
        snapshot is null
            ? null
            : snapshot.Apps.FirstOrDefault(a => string.Equals(a.App, picked, StringComparison.OrdinalIgnoreCase))
              ?? snapshot.Apps.FirstOrDefault();

    private static Element AppList(ErrorsSnapshot snapshot, AppSpike? selected, Action<string> pick, bool quietOpen, Action<bool> setQuietOpen)
    {
        if (snapshot.Apps.Count == 0)
            return Card(Kit.Muted("No applications with errors in the last 24 hours."));

        // One scale for the whole list, so a quiet application looks quiet next to a spiking one.
        var peak = snapshot.Apps.Max(a => ErrorsKit.Peak(a.Counts, ListBars));
        Element Row(AppSpike app) =>
            AppRow(app, snapshot.Window, string.Equals(app.App, selected?.App, StringComparison.Ordinal), peak, pick);

        var spiking = snapshot.Apps.Where(a => a.IsSpike).ToArray();
        var active = snapshot.Apps.Where(a => !a.IsSpike && a.Now > 0).ToArray();
        var quiet = snapshot.Apps.Where(a => !a.IsSpike && a.Now <= 0).ToArray();
        var quietShown = quietOpen || (selected is not null && quiet.Any(a => a.App == selected.App));

        var parts = new List<Element?>();
        if (spiking.Length > 0)
        {
            parts.Add(Section("Spiking", spiking.Length, Tone.Danger));
            parts.AddRange(spiking.Select(Row));
        }

        if (active.Length > 0)
        {
            parts.Add(Section("Active", active.Length, Tone.Neutral));
            parts.AddRange(active.Select(Row));
        }

        if (quiet.Length > 0)
        {
            parts.Add(Button(
                    Section((quietShown ? "▾ " : "▸ ") + "Quiet last hour", quiet.Length, Tone.Neutral),
                    () => setQuietOpen(!quietShown))
                .SubtleButton().HAlign(HorizontalAlignment.Stretch).HorizontalContentAlignment(HorizontalAlignment.Left)
                .AutomationName((quietShown ? "Hide" : "Show") + " quiet applications"));
            if (quietShown) parts.AddRange(quiet.Select(Row));
        }

        return VStack(4, parts.Where(p => p is not null).Select(p => p!).ToArray());
    }

    private static Element Section(string label, int count, Tone tone) =>
        HStack(6,
            TextBlock(label).FontSize(12).SemiBold().Foreground(Kit.Fg(tone)),
            TextBlock(count.ToString()).FontSize(12).Foreground(Theme.SecondaryText))
            .Margin(4, 12, 0, 2);

    private static Element AppRow(AppSpike app, ErrorWindow window, bool isSelected, int peak, Action<string> pick)
    {
        var level = SpikeLevels.Of(app.Factor);
        var rate = app.Total == 0 ? "no errors" : ErrorsText.PerHour(app, window);
        var quiet = app.Total == 0;

        var name = TextBlock(app.App).SemiBold().TextTrimming(TextTrimming.CharacterEllipsis);
        var title = Grid(
            columns: [GridSize.Star(), GridSize.Auto],
            rows: [GridSize.Auto],
            (quiet ? name.Foreground(Theme.SecondaryText) : name).Grid(column: 0),
            // The multiplier is the number that matters, so it is the biggest thing in the row, and grows with the spike.
            (app.IsSpike
                ? TextBlock(ErrorsText.Factor(app.Factor)).FontSize(SpikeLevels.FontSize(level)).SemiBold().Foreground(Kit.Fg(Tone.Danger))
                    .AutomationName("spiking " + ErrorsText.Factor(app.Factor) + " above usual")
                : Empty()).Margin(8, 0, 0, 0).Grid(column: 1));

        var glyph = TextBlock(ErrorsText.TrendGlyph(app.Trend)).Foreground(Theme.SecondaryText)
            .AutomationName(ErrorsText.TrendWord(app.Trend));
        var rateText = Kit.Muted(rate);

        // A flat line says nothing, so an application whose bars would be under an eighth of the list's scale gets none.
        var showBars = app.IsSpike || isSelected || ErrorsKit.Peak(app.Counts, ListBars) * 8 >= peak;
        var body = VStack(6,
            title,
            HStack(6, glyph, rateText),
            showBars ? ErrorsKit.Bars(app.Counts, ListBars, 22, Tone.Neutral, peak) : null);

        // Red is kept for the multiplier and a thin edge; the card stays graphite. The picked row is filled and its strip is the
        // one blue thing in the list (blue means "picked").
        var fill = isSelected ? Theme.SubtleFill : Theme.CardBackground;
        var stripColor = isSelected ? Theme.Accent : app.IsSpike ? Kit.Fg(Tone.Danger) : Theme.CardBackground;
        var strip = Border(Empty()).Width(3).Margin(0, 6, 0, 6).CornerRadius(2).Background(stripColor);
        var row = Border(Grid(
                columns: [GridSize.Px(3), GridSize.Star()],
                rows: [GridSize.Auto],
                strip.Grid(column: 0),
                body.Margin(10, 6, 8, 6).Grid(column: 1)))
            .Background(fill).CornerRadius(6);

        return Button(row, () => pick(app.App))
            .SubtleButton()
            .HAlign(HorizontalAlignment.Stretch).HorizontalContentAlignment(HorizontalAlignment.Stretch)
            .AutomationName(app.App + ", " + rate + ", " + ErrorsText.TrendWord(app.Trend) + (app.IsSpike ? ", spiking" : "") + (isSelected ? ", selected" : ""))
            .WithKey(app.App);
    }

    private static Element Detail(
        PageContext ctx,
        ErrorsSettings errors,
        IErrorSource source,
        string sourceKey,
        ErrorsSnapshot snapshot,
        AppSpike app,
        AsyncValue<IReadOnlyList<ErrorGroup>> groups,
        AsyncValue<IReadOnlyList<DeployedVersion>> deployments,
        LastWeekLogs? lastWeek,
        IReadOnlyDictionary<string, KnownIssue>? known,
        int lineLimit,
        bool demo,
        DateTimeOffset now,
        Action refresh,
        string expanded,
        Action<string> setExpanded,
        GroupSort sort,
        Action<GroupSort> setSort)
    {
        var window = snapshot.Window;
        var repo = RepoBindings.RepoFor(errors, app.App);
        var found = Parts.Peek(groups);
        var deploys = Parts.Peek(deployments) ?? (IReadOnlyList<DeployedVersion>)Array.Empty<DeployedVersion>();
        var running = DeployCorrelation.Before(deploys, now);
        Element? bindBanner = repo is null
            ? Kit.Banner(Tone.Accent, "Not bound to a repository",
                "Bind " + app.App + " to a repository to tie a spike to recent deploys and code.",
                "Bind in Settings", ctx.OpenSettings)
            : null;
        var repoLine = repo is null ? null : Kit.Muted("Repository: " + repo);

        // When the spike began and which deployment came just before it.
        var onset = app.IsSpike ? SpikeOnset.Find(app.Counts, window) : null;

        // One time range for the chart and the numbers next to it: the last ChartBars buckets.
        var shown = Math.Min(ChartBars, window.Buckets);
        var rangeLabel = ErrorsText.Span(TimeSpan.FromTicks(window.Step.Ticks * shown));
        var inRange = ErrorChart.Tail(app.Counts, shown).Sum();

        var facts = FlexRow(
            app.IsSpike
                ? Kit.Pill("Spiking " + ErrorsText.Factor(app.Factor) + (onset is { } since ? " since " + since.ToLocalTime().ToString("HH:mm") : ""), Tone.Danger)
                : null,
            Kit.Pill(ErrorsText.TrendGlyph(app.Trend) + " " + ErrorsText.TrendWord(app.Trend), Tone.Neutral),
            Kit.Pill(inRange + (inRange == 1 ? " error" : " errors") + " in " + rangeLabel, Tone.Neutral)) with { Wrap = FlexWrap.Wrap, ColumnGap = 8, RowGap = 6 };

        var weekly = WeeklyBaseline.Compare(app, window, lastWeek);
        var weeklyLine = app.Total == 0
            ? null
            : lastWeek is { LogsReachBack: false } ? WeeklyBaseline.Unavailable : WeeklyBaseline.Line(weekly);

        // Deployments on the chart: a thin line in the bucket of each one.
        var markers = ErrorMarkers.Indices(
            ErrorMarkers.TailFrom(window, ChartBars), window.Step, Math.Min(ChartBars, window.Buckets), deploys.Select(d => d.DeployedAt));

        // The shaded part of the chart starts where the spike began.
        var shadeFrom = onset is { } begin ? ErrorChart.TailIndex(window.IndexOf(begin), app.Counts.Count, shown) : -1;

        var chart = app.Total == 0
            ? (Element)Kit.Muted("No errors in the last 24 hours.")
            : VStack(4,
                ErrorsKit.GridBars(app.Counts, ChartBars, 110, app.IsSpike ? Tone.Danger : Tone.Neutral, markers, shadeFrom >= 0 ? shadeFrom : null),
                ErrorsKit.TimeAxis(window, ChartBars),
                Kit.Muted("Last " + rangeLabel + " · peak " + ErrorsKit.Peak(app.Counts, ChartBars) + " errors per " + (int)window.Step.TotalMinutes + " min"
                        + (app.Total > inRange ? " · " + app.Total + " in 24 h" : "")
                        + (shadeFrom >= 0 ? " · shaded since the spike began" : "")
                        + (markers.Count > 0 ? " · vertical lines mark deploys" : ""))
                    .TextWrapping()
                    .AutomationName(ErrorsText.ChartSummary(app.Counts, window, ChartBars) + (markers.Count > 0 ? " Deployments are marked on the chart." : "")));

        var startLink = onset is { } begun ? DeployCorrelation.Link(deploys, begun, DeployCorrelation.SpikeWindow, window.Step) : null;
        Element? startCard = onset is { } startedAt
            ? Border(TextBlock(ErrorsText.StartLine(startedAt, now, startLink)).FontSize(13).TextWrapping())
                .Background(startLink is null ? Theme.SubtleFill : Kit.Bg(Tone.Warning)).CornerRadius(6).Padding(10, 6)
            : null;

        // Claude's automatic first look (when it is switched on and has made one in the last day). The demo shows a sample.
        TriageRecord? triage = demo
            ? (app.IsSpike && app.App == "binders-api" ? DemoErrorSource.SampleTriage(now) : null)
            : app.IsSpike ? ErrorTriageService.Store.Latest(app.App, now.AddHours(-24)) : null;
        Element? triageCard = triage is null ? null : ErrorTriageCard.Build(new ErrorTriageCardProps(triage, repo, demo));

        var commitUrl = startLink is null ? null : ErrorLinks.CommitUrl(repo, startLink.Deploy.Sha);
        var overviewActions = FlexRow(
            commitUrl is null ? null : Button("Open deploy on GitHub", () => ExternalActions.OpenUrl(commitUrl)).SubtleButton().AutomationName("Open the deployed commit on GitHub"),
            Button("Copy app summary", () => ExternalActions.Copy(ErrorReport.App(app, window, found ?? Array.Empty<ErrorGroup>(), onset, startLink, repo, now, weekly)))
                .SubtleButton().AutomationName("Copy a summary of " + app.App))
            with { Wrap = FlexWrap.Wrap, ColumnGap = 8, RowGap = 4 };

        var releases = Releases(ReleaseHealth.Build(app.Counts, window, deploys, found, now), repo, now);

        var timings = Component<ErrorPerformanceCard, ErrorPerformanceProps>(
            new ErrorPerformanceProps(ctx.Services, errors, source, sourceKey, app.App, demo, ctx.OpenSettings)).WithKey("perf|" + app.App);

        var overview = Card(VStack(12,
            Title(app.App).TextTrimming(TextTrimming.CharacterEllipsis),
            repoLine,
            facts,
            weeklyLine is null ? null : Kit.Muted(weeklyLine).TextWrapping(),
            startCard,
            triageCard,
            bindBanner,
            chart.Margin(0, 4, 0, 0),
            releases,
            app.Total == 0 ? null : overviewActions));

        Element list;
        if (found is null)
        {
            list = groups is AsyncValue<IReadOnlyList<ErrorGroup>>.Error failed
                ? FailureView.Banner(ErrorText.Classify(failed.Exception, ServiceName(errors)), refresh, ctx.OpenSettings)
                : Card(Parts.Busy("Reading the errors of " + app.App + "…"));
        }
        else if (found.Count == 0)
        {
            list = Card(Kit.Muted(app.Total == 0 ? "Nothing to show." : "The log lines are no longer available for this period."));
        }
        else
        {
            // The groups come from the newest log lines only; when that cut off older ones, "new" cannot be told from "old".
            var complete = GroupSampling.IsComplete(found, lineLimit);
            var ordered = GroupOrdering.Order(found, sort, window, now, complete);

            // What Claude is shown next to one error: how the application is doing, when the spike began and after which deployment.
            var evidence = new ErrorEvidence(app, window, onset, startLink, weeklyLine, complete, found, deploys);

            var items = new List<Element?>
            {
                found.Count > 1 ? SortBar(sort, setSort) : null,
                complete
                    ? null
                    : Kit.Muted("ⓘ Showing the newest " + lineLimit + " log lines. Older errors are counted in the chart but not listed here, and \"new\" is not shown.").TextWrapping(),
            };
            items.AddRange(ordered.Select(g => (Element?)GroupCard(
                ctx.Services, errors, source, demo, app, g, window, now, deploys, running, complete, evidence,
                known is not null && known.TryGetValue(g.Key, out var issue) ? issue : null,
                expanded == g.Key, () => setExpanded(expanded == g.Key ? "" : g.Key)).WithKey(g.Key)));
            list = VStack(8, items.Where(i => i is not null).Select(i => i!).ToArray());
        }

        return VStack(12, overview, timings, list);
    }

    /// <summary>
    /// "Deployments": errors per hour before and after each deployment of the window, with a verdict and how many new kinds of error it
    /// brought. Null without deployments in the window.
    /// </summary>
    private static Element? Releases(IReadOnlyList<ReleaseRow> rows, string? repo, DateTimeOffset now)
    {
        if (rows.Count == 0) return null;
        Element Row(ReleaseRow r)
        {
            var tone = r.Verdict switch { ReleaseVerdict.Worse => Tone.Danger, ReleaseVerdict.Better => Tone.Success, _ => Tone.Neutral };
            var sha = r.Deploy.Sha.Length > 7 ? r.Deploy.Sha[..7] : r.Deploy.Sha;
            var url = ErrorLinks.CommitUrl(repo, r.Deploy.Sha);
            var verdict = TextBlock(ReleaseHealth.Label(r.Verdict)).FontSize(12).SemiBold()
                .Foreground(r.Verdict is ReleaseVerdict.Worse or ReleaseVerdict.Better ? Kit.Fg(tone) : Theme.SecondaryText);
            return FlexRow(
                url is null ? Kit.Muted(sha) : Button(sha, () => ExternalActions.OpenUrl(url)).SubtleButton().Padding(4, 0).AutomationName("Open deployed commit " + sha),
                Kit.Muted((r.Deploy.Creator.Length > 0 ? r.Deploy.Creator + " · " : "") + ErrorsText.Ago(r.Deploy.DeployedAt, now)),
                Kit.Muted(ReleaseHealth.Rates(r)),
                verdict,
                r.NewErrors > 0
                    ? TextBlock(r.NewErrors + (r.NewErrors == 1 ? " new error" : " new errors")).FontSize(12).SemiBold().Foreground(Kit.Fg(Tone.Warning))
                    : null) with { Wrap = FlexWrap.Wrap, ColumnGap = 12, RowGap = 2 };
        }

        return VStack(4,
            TextBlock("Deployments").FontSize(13).SemiBold(),
            Kit.Muted("Errors per hour in the " + ErrorsText.Span(ReleaseHealth.Span) + " before and after each deploy.").TextWrapping(),
            VStack(2, rows.Select(r => Row(r).WithKey("release|" + r.Deploy.Sha + "|" + r.Deploy.DeployedAt.ToUnixTimeSeconds())).ToArray()));
    }

    /// <summary>"Sort: Most frequent · Last seen · First seen · Trending up". The chosen one is a plain bordered button: blue is kept for selection of an application.</summary>
    private static Element SortBar(GroupSort sort, Action<GroupSort> setSort)
    {
        Element Chip(GroupSort option)
        {
            var label = GroupOrdering.Label(option);
            var name = "Sort errors by " + label.ToLowerInvariant() + (option == sort ? ", selected" : "");
            Element chip = option == sort
                ? Button(label, () => setSort(option)).AutomationName(name)
                : Button(label, () => setSort(option)).SubtleButton().AutomationName(name);
            return chip.WithKey("sort|" + option);
        }

        return FlexRow(
            Kit.Muted("Sort").VAlign(VerticalAlignment.Center),
            Chip(GroupSort.Frequent),
            Chip(GroupSort.Latest),
            Chip(GroupSort.Newest),
            Chip(GroupSort.Rising)) with { Wrap = FlexWrap.Wrap, ColumnGap = 6, RowGap = 4 };
    }

    private static Element GroupCard(
        AppServices services,
        ErrorsSettings errors,
        IErrorSource source,
        bool demo,
        AppSpike app,
        ErrorGroup group,
        ErrorWindow window,
        DateTimeOffset now,
        IReadOnlyList<DeployedVersion> deploys,
        DeployedVersion? running,
        bool complete,
        ErrorEvidence evidence,
        KnownIssue? issue,
        bool open,
        Action toggle)
    {
        var status = GroupStatuses.Of(group, window, now, complete);
        var firstSeenAfter = DeployCorrelation.FirstSeenLink(deploys, group, window, complete);
        var warning = group.Kind == ErrorKind.MissingBackendRole;
        var expected = group.Kind == ErrorKind.Expected;
        var tone = expected ? Tone.Neutral : warning ? Tone.Warning : Tone.Danger;
        var repo = RepoBindings.RepoForNamespace(errors, group.Method);
        var mono = "Cascadia Mono, Consolas";

        // "ExceptionType · File.cs:40" becomes a bold name with the location as code text under it. Lines without an
        // exception (no " · ") keep the whole text as the name and show the logger as the location.
        var split = group.Title.IndexOf(" · ", StringComparison.Ordinal);
        var name = split > 0 ? group.Title[..split] : group.Title;
        var location = split > 0 ? group.Title[(split + 3)..] : (group.Detail.Length > 0 ? group.Detail : null);
        var showDetail = split > 0 && group.Detail.Length > 0;

        var head = Grid(
            columns: [GridSize.Star(), GridSize.Auto],
            rows: [GridSize.Auto],
            VStack(2,
                TextBlock(name).FontSize(16).SemiBold().TextWrapping().MaxLines(open ? 6 : 2).TextTrimming(TextTrimming.CharacterEllipsis),
                location is null
                    ? null
                    : TextBlock(location).FontFamily(mono).FontSize(12).Foreground(Theme.SecondaryText)).Grid(column: 0),
            HStack(12, Badges(status, group.Count, issue, expected)).VAlign(VerticalAlignment.Top).Margin(12, 0, 0, 0).Grid(column: 1));

        // The chart zooms in on when this error happened, so a short burst is not one bar among 72.
        var zoom = ErrorZoom.Around(group.Counts, window, group.FirstSeen, group.LastSeen);
        var zoomMarkers = ErrorMarkers.Indices(zoom.From, window.Step, zoom.Counts.Count, deploys.Select(d => d.DeployedAt));
        var chart = zoom.Counts.Count == 0
            ? null
            : VStack(2,
                ErrorsKit.GridBars(zoom.Counts, zoom.Counts.Count, 28, tone, zoomMarkers),
                ErrorsKit.RangeAxis(zoom.From, zoom.To));

        var meta = FlexRow(
            Kit.Muted("first " + ErrorsText.Ago(ErrorsText.FirstSighting(group), now) + " · last " + ErrorsText.Ago(group.LastSeen, now)),
            ErrorsText.HistoryLine(group) is { } history && complete ? Kit.Muted(history) : null,
            (status is GroupStatus.Fading or GroupStatus.Stopped) ? Kit.Muted(GroupStatuses.Label(status).ToLowerInvariant()) : null,
            group.Pods.Count == 0 ? null : Kit.Muted(group.Pods.Count + (group.Pods.Count == 1 ? " pod" : " pods")),
            repo is null ? null : Kit.Pill(repo, Tone.Neutral)) with { Wrap = FlexWrap.Wrap, ColumnGap = 12, RowGap = 4 };

        var toggleButton = Button(open ? "Hide details ▴" : "Show details ▾", toggle)
            .SubtleButton().HAlign(HorizontalAlignment.Left)
            .AutomationName((open ? "Hide" : "Show") + " details of " + name);

        var body = Card(VStack(10,
            head,
            showDetail ? TextBlock(group.Detail).FontSize(13).TextWrapping().MaxLines(open ? 8 : 3).TextTrimming(TextTrimming.CharacterEllipsis) : null,
            group.Hint is null
                ? null
                : Border(TextBlock(group.Hint).FontSize(12).TextWrapping())
                    .Background(expected ? Theme.SubtleFill : Kit.Bg(Tone.Warning)).CornerRadius(6).Padding(10, 6),
            chart,
            firstSeenAfter is null ? null : Kit.Muted(ErrorsText.DeployLine("First seen", firstSeenAfter)).TextWrapping(),
            meta,
            toggleButton,
            open ? Details(services, errors, source, demo, app, group, now, status, firstSeenAfter, running, deploys, issue, evidence.ForGroup(status, firstSeenAfter, issue)) : null));

        return body.WithKey(group.Key);
    }

    /// <summary>The pills at the top right of an error: "New", "Back" or "Rising" when that is so (quiet otherwise), and how many errors.</summary>
    private static Element[] Badges(GroupStatus status, int count, KnownIssue? issue, bool expected = false)
    {
        // Plain text, not pills: only "Rising" and "New" carry a color, and the count is muted.
        var badges = new List<Element>();
        if (issue is not null)
        {
            // A closed issue with the error still there is worth a color: the fix did not work or is not deployed.
            badges.Add(Button(ErrorIssueMarker.Label(issue), () => ExternalActions.OpenUrl(issue.Url)).SubtleButton().Padding(6, 0)
                .Foreground(issue.Done ? Kit.Fg(Tone.Warning) : Theme.SecondaryText)
                .ToolTip(issue.Done ? "The issue is closed, but the error is still happening." : issue.Title)
                .AutomationName("Linear issue " + issue.Identifier + ", " + issue.State + (issue.Done ? ", closed while the error goes on" : "")));
        }

        if (expected) badges.Add(Kit.Muted("Expected").ToolTip("A business rule, validation or missing item refused a request: not a crash."));
        else if (status is GroupStatus.New or GroupStatus.Returned) badges.Add(TextBlock(GroupStatuses.Label(status)).FontSize(12).SemiBold().Foreground(Kit.Fg(Tone.Warning)));
        else if (status == GroupStatus.Rising) badges.Add(TextBlock("Rising").FontSize(12).SemiBold().Foreground(Kit.Fg(Tone.Danger)));
        badges.Add(Kit.Muted(count + (count == 1 ? " error" : " errors")));
        return badges.ToArray();
    }

    /// <summary>The digging part of an error: where in the code, the latest full log line with its stack trace, and recent occurrences.</summary>
    private static Element Details(
        AppServices services,
        ErrorsSettings errors,
        IErrorSource source,
        bool demo,
        AppSpike app,
        ErrorGroup group,
        DateTimeOffset now,
        GroupStatus status,
        DeployLink? firstSeenAfter,
        DeployedVersion? running,
        IReadOnlyList<DeployedVersion> deploys,
        KnownIssue? known,
        ErrorEvidence evidence)
    {
        const string mono = "Cascadia Mono, Consolas";
        var repo = RepoBindings.RepoForNamespace(errors, group.Method) ?? RepoBindings.RepoFor(errors, app.App);
        var samples = group.Samples ?? Array.Empty<LogEntry>();
        var latest = samples.Count > 0 ? samples[0] : null;

        Element Label(string text) => TextBlock(text).FontSize(12).SemiBold().Foreground(Theme.SecondaryText);
        Element Code(string text) => TextBlock(text).FontFamily(mono).FontSize(12).TextWrapping().IsTextSelectionEnabled();

        // At the commit that is deployed when that is known, so the line numbers of the stack trace match the code.
        var url = ErrorLinks.FileUrl(repo, group.File, group.Line, running?.Sha);

        var where = FlexColumn(
            Label("Where"),
            group.Method is null ? Kit.Muted("No stack trace in the log line.") : Code(group.Method),
            group.File is null ? null : Code(group.File + (group.Line is { } l ? ":" + l : ""))) with { RowGap = 4 };

        var actions = FlexRow(
            url is null
                ? null
                : Button(running is null ? "Open in GitHub" : "Open as deployed", () => ExternalActions.OpenUrl(url))
                    .AutomationName(running is null ? "Open the file in GitHub" : "Open the file in GitHub at the deployed commit"),
            latest is null ? null : Button("Copy log line", () => ExternalActions.Copy(latest.Message)).SubtleButton().AutomationName("Copy the full log line"),
            Button("Copy error summary", () => ExternalActions.Copy(ErrorReport.Group(app.App, group, status, repo, running, firstSeenAfter, now)))
                .SubtleButton().AutomationName("Copy a summary of this error"),
            group.Method is null ? null : Button("Copy location", () => ExternalActions.Copy(group.Method + (group.File is null ? "" : " (" + group.File + (group.Line is { } n ? ":" + n : "") + ")"))).SubtleButton().AutomationName("Copy the code location"))
            with { Wrap = FlexWrap.Wrap, ColumnGap = 8, RowGap = 4 };

        var issueDraft = ErrorIssue.Draft(app.App, group, status, repo, running, firstSeenAfter, now);
        var issue = Component<ErrorIssueButton, ErrorIssueProps>(new ErrorIssueProps(issueDraft, app.App + "|" + group.Key, known, app.App)).WithKey("issue|" + app.App + "|" + group.Key);

        // The change that probably caused it, when the error came with a deployment; and the whole request of the latest line.
        var suspectsAt = SuspectCommits.When(group, status, evidence.Onset, firstSeenAfter);
        var suspects = suspectsAt is { } at
            ? Component<ErrorSuspectsPanel, ErrorSuspectsProps>(new ErrorSuspectsProps(services, errors, app.App, group, at, deploys, demo)).WithKey("suspects|" + group.Key)
            : null;
        var request = latest?.OperationId is { } operation
            ? Component<ErrorOperationPanel, ErrorOperationProps>(new ErrorOperationProps(source, operation, latest.At)).WithKey("operation|" + operation)
            : null;

        Element? trace = null;
        if (latest is not null)
        {
            var text = latest.Message.Replace("\r\n", "\n").Trim();
            trace = FlexColumn(
                Label("Latest log line · " + latest.At.ToLocalTime().ToString("HH:mm:ss") + (latest.Pod.Length > 0 ? " · " + latest.Pod : "")),
                Border(ScrollView(Code(text)).MaxHeight(320))
                    .Background(Theme.SubtleFill).CornerRadius(6).Padding(10, 8)) with { RowGap = 4 };
        }

        Element? occurrences = null;
        if (samples.Count > 1)
        {
            occurrences = FlexColumn(
                Label("Recent occurrences"),
                VStack(2, samples.Select(s => Grid(
                    columns: [GridSize.Px(130), GridSize.Star()],
                    rows: [GridSize.Auto],
                    Kit.Muted(s.At.ToLocalTime().ToString("HH:mm:ss") + " · " + ErrorsText.Ago(s.At, now)).Grid(column: 0),
                    Kit.Muted(s.Pod.Length > 0 ? s.Pod : "-").TextTrimming(TextTrimming.CharacterEllipsis).Grid(column: 1)).WithKey(s.At.Ticks.ToString() + "|" + s.Pod)).ToArray())) with { RowGap = 4 };
        }

        var pods = group.Pods.Count == 0
            ? null
            : FlexColumn(Label("Pods"), Code(string.Join("\n", group.Pods))) with { RowGap = 4 };

        var analysis = ErrorAnalysisPanel.Build(new ErrorAnalysisProps(services, errors, app, group, evidence)).WithKey("analysis|" + group.Key);

        return Border(FlexColumn(analysis, suspects, where, actions, issue, request, trace, occurrences, pods) with { RowGap = 12 })
            .Padding(0, 6, 0, 0);
    }
}
