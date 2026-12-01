using System.Globalization;
using Cshubben.Core.Features.Claude;
using Cshubben.Core.Features.Errors;
using Cshubben.Core.Features.Settings;
using Cshubben.Core.Logic;
using Cshubben.Core.Shared;
using Cshubben.Services;
using Cshubben.Ui.Assist;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Layout;
using Microsoft.UI.Xaml;
using static Microsoft.UI.Reactor.Factories;

namespace Cshubben.Ui.Pages;

/// <param name="Source">Where the timings come from.</param>
/// <param name="SourceKey">Identifies the source, for the cache.</param>
sealed record ErrorPerformanceProps(AppServices Services, ErrorsSettings Errors, IErrorSource Source, string SourceKey, string App, bool Demo, Action OpenSettings);

/// <summary>
/// Slow calls of one application: database queries and other calls that take long or much time in total, endpoints with a slow tail,
/// and the same call made many times inside one request (a loop). Collapsed by default and read only when opened, because it is
/// three more queries to the log service. Hidden when the source has no timing data (Grafana/Loki).
/// </summary>
sealed class ErrorPerformanceCard : Component<ErrorPerformanceProps>
{
    private const string Mono = "Cascadia Mono, Consolas";
    private const int Shown = 8;

    /// <summary>Answers kept for the session, so closing and opening the card does not lose one that cost money.</summary>
    private static readonly Dictionary<string, ErrorAnalysisCache> Answers = new(StringComparer.Ordinal);

    public override Element Render()
    {
        var props = Props;
        var (open, setOpen) = UseState(false);
        var (tick, setTick) = UseState(0, true);
        var key = props.SourceKey + "|perf|" + props.App;

        var resource = UseResource<PerformanceReport?>(
            async ct => open
                ? await PageCaches.ErrorPerformance.GetAsync(key, PageCaches.ErrorsTtl, () => props.Source.LoadPerformanceAsync(props.App, ct))
                : null,
            new object[] { key, open, tick });

        var report = Parts.Peek(resource);

        var claude = IntegrationServices.Claude;
        var answerKey = key + "|answer";
        Answers.TryGetValue(answerKey, out var answer);
        var (running, setRunning) = UseState(false, true);
        var (analysisError, setAnalysisError) = UseState("", true);
        var (answerTick, setAnswerTick) = UseState(0, true);
        var (stage, setStage) = UseState("", true);
        var (all, setAll) = UseState(false);
        var boundRepo = RepoBindings.RepoFor(props.Errors, props.App);
        var deepAvailable = !claude.IsDemo && boundRepo is not null && CodeCheckout.Available(props.Services.Settings.ClonesFolder, boundRepo);

        async Task Analyse(bool deep)
        {
            if (report is null) return;
            setRunning(true);
            setAnalysisError("");
            try
            {
                var errors = props.Errors;
                var repo = boundRepo;
                setStage("Claude is analysing the timings…");
                var prompt = PerformancePrompts.Analyze(props.App, report, repo);
                var request = new ClaudeRequest(prompt.SystemPrompt, prompt.UserPrompt) { Feature = ClaudeFeature.ErrorAnalysis };

                // Lookup tools (code search, files, timings) through this app's loopback server, so every answer is redacted and cut.
                ErrorToolSet? tools = null;
                McpToolHost? host = null;
                string? startFailure = null;
                var connections = 0;
                if (!claude.IsDemo)
                {
                    var repos = errors.Bindings.Select(b => b.Repo).Concat(errors.Namespaces.Select(n => n.Repo))
                        .Where(r => !string.IsNullOrEmpty(r)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

                    // No deployed commit is known here, so code is read at HEAD, the default branch.
                    var backend = new ErrorToolBackend(
                        props.Source, props.Services.GitHub?.Rest, props.App, errors.Bindings.Select(b => b.App).ToList(), DateTimeOffset.UtcNow,
                        repo, repos, null, "HEAD");
                    tools = new ErrorToolSet(backend);
                    host = McpToolHost.TryStart(tools, ErrorToolSet.ServerName, ErrorToolSet.QualifiedNames, ErrorToolSet.MaxCalls + 3, out startFailure);
                    if (host is not null)
                    {
                        prompt = PerformancePrompts.WithTools(prompt);
                        request = new ClaudeRequest(prompt.SystemPrompt, prompt.UserPrompt)
                        {
                            Feature = ClaudeFeature.ErrorAnalysis,
                            Tools = host.Access,
                            Timeout = ClaudeRequest.ReviewTimeout,
                        };
                    }
                }

                // Analysis with code: the deployed commit in a temporary worktree that Claude may read (Read, Grep, Glob; nothing else).
                CodeCheckout? checkout = null;
                var basis = repo is null ? "Only the timings: no repository is bound, so Claude could not read code." : "The timings, and the code of " + repo + " on its default branch.";
                if (deep)
                {
                    try
                    {
                        if (repo is null) throw new CodeCheckoutException("No repository is bound to this application, so there is no code to check out.");
                        setStage("Finding the deployed version of " + repo + "…");
                        var deploys = await ErrorsServices.DeploysAsync(props.Services, errors, props.SourceKey, props.App, props.Demo, CancellationToken.None);
                        var sha = DeployCorrelation.Before(deploys, DateTimeOffset.UtcNow)?.Sha;
                        var latest = sha is null;
                        if (latest)
                        {
                            setStage("No deployment found: finding the latest commit of " + repo + "…");
                            sha = await ErrorLoop.LatestCommitAsync(props.Services, repo, null, CancellationToken.None);
                        }

                        checkout = await CodeCheckout.OpenAsync(props.Services.Settings.ClonesFolder, repo, sha, setStage, CancellationToken.None);
                        request = request with
                        {
                            SystemPrompt = request.SystemPrompt + "\n\n" + CodeWorktree.PromptRules(repo, checkout.Sha, ClaudeCodeAccess.DefaultMaxTurns, deployed: !latest),
                            Code = new ClaudeCodeAccess(checkout.Folder),
                            Timeout = ClaudeRequest.ReviewTimeout,
                        };
                        basis = "The timings, and the code of " + repo + " at " + (latest ? "the latest commit " : "the deployed commit ") + checkout.Sha[..7] + " (Read, Grep and Glob in a temporary checkout; at most "
                            + ClaudeCodeAccess.DefaultMaxTurns + " steps and $" + ClaudeCodeAccess.DefaultBudgetUsd.ToString("0.00", CultureInfo.InvariantCulture) + ").";
                        setStage("Claude is reading the code and analysing the timings…");
                    }
                    catch (CodeCheckoutException ex)
                    {
                        host?.Dispose();
                        setAnalysisError(ex.Message);
                        setRunning(false);
                        setAnswerTick(answerTick + 1);
                        return;
                    }
                }

                ClaudeResult result;
                try
                {
                    result = await claude.RunAsync(request, CancellationToken.None);
                }
                finally
                {
                    connections = host?.Connections ?? 0;
                    host?.Dispose();
                    checkout?.Dispose();
                }

                if (!result.Success)
                    setAnalysisError(result.Error == ClaudeErrorKind.AuthFailed ? ClaudeAuth.Hint : (result.ErrorMessage ?? "Claude could not analyse the timings."));
                else
                    Answers[answerKey] = new ErrorAnalysisCache(
                        result, basis, DateTimeOffset.UtcNow, 0,
                        ToolStatus.Describe(tools is not null, startFailure, connections, tools is null ? null : ErrorToolSet.Describe(tools.Calls)));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                setAnalysisError(ex.Message);
            }

            setRunning(false);
            setAnswerTick(answerTick + 1);
        }

        // Loki has no timings; the card would only say so, so it is left out once that is known. (Opened state keeps it until then.)
        if (open && report is { Supported: false }) return Empty();

        void Refresh()
        {
            PageCaches.ErrorPerformance.Remove(key);
            setTick(tick + 1);
        }

        var title = TextBlock("Slow calls").FontSize(16).SemiBold();
        var toggle = Button(open ? "Hide ▴" : "Show ▾", () => setOpen(!open)).SubtleButton()
            .AutomationName((open ? "Hide" : "Show") + " slow calls of " + props.App);
        var head = Grid(
            columns: [GridSize.Star(), GridSize.Auto],
            rows: [GridSize.Auto],
            VStack(2, title, Kit.Muted("Slow queries, slow endpoints, calls repeated inside one request and what got slower than a week ago, last 24 hours").TextWrapping()).Grid(column: 0),
            toggle.VAlign(VerticalAlignment.Top).Margin(12, 0, 0, 0).Grid(column: 1));

        if (!open) return Card(head);

        Element body;
        if (report is null)
        {
            body = resource is AsyncValue<PerformanceReport?>.Error failed
                ? FailureView.Banner(ErrorText.Classify(failed.Exception, "The log service"), Refresh, props.OpenSettings)
                : Parts.Busy("Reading timings of " + props.App + "…");
        }
        else if (report.IsEmpty)
        {
            body = Kit.Muted("Nothing slow in the last 24 hours: no call with a p95 of " + PerformanceText.Duration(AzureKql.SlowCallMs)
                + " or more, no endpoint with a p95 of " + PerformanceText.Duration(AzureKql.SlowRequestMs)
                + " or more and no call repeated " + AzureKql.RepeatThreshold + " times or more in one request. "
                + "If you expect results, check that the application sends dependency telemetry to Application Insights.").TextWrapping();
        }
        else
        {
            var cap = all ? int.MaxValue : Shown;
            var hidden = Math.Max(0, report.Repeats.Count - Shown) + Math.Max(0, report.Calls.Count - Shown) + Math.Max(0, report.Requests.Count - Shown)
                + Math.Max(0, report.Slower.Count - Shown);
            body = VStack(14,
                Section("Slower than a week ago", "Calls and endpoints whose slowest 5 % grew compared with the same 24 hours last week, most time added first.", report.Slower.Take(cap).Select(Slower)),
                Section("Repeated inside one request", "A loop or a missing batch: the same call made again and again.", report.Repeats.Take(cap).Select(Repeat)),
                Section("Slow or heavy calls", "Database queries and other calls, most total time first.", report.Calls.Take(cap).Select(Call)),
                Section("Slow endpoints", "Requests whose slowest 5 % take long. \"In calls\" is the time they spent waiting for calls they made themselves.", report.Requests.Take(cap).Select(Request)),
                hidden == 0 ? null
                    : Button(all ? "Show fewer" : "Show " + hidden + " more", () => setAll(!all)).SubtleButton().HAlign(HorizontalAlignment.Left)
                        .AutomationName(all ? "Show fewer rows" : "Show the remaining rows"),
                report.Problems.Count == 0 ? null : Kit.Muted("Could not read: " + string.Join("; ", report.Problems)).TextWrapping(),
                claude.IsAvailable
                    ? Button(running ? "Working…" : answer is null ? "✦ Ask Claude to analyse" : "Analyse again", () => _ = Analyse(false))
                        .AccentButton().IsEnabled(!running).HAlign(HorizontalAlignment.Left)
                        .ToolTip("Claude ranks what costs the most and, when a repository is bound, looks for the code behind it (read only).")
                        .AutomationName("Ask Claude to analyse the slow calls of " + props.App)
                    : null,
                claude.IsAvailable && deepAvailable
                    ? Button("Analyse with code", () => _ = Analyse(true)).SubtleButton().IsEnabled(!running).HAlign(HorizontalAlignment.Left)
                        .ToolTip("Checks the deployed commit out in a temporary folder and lets Claude read it (read only). Slower and costs more.")
                        .AutomationName("Analyse the slow calls with Claude reading the deployed code")
                    : null,
                running ? Parts.Busy(stage.Length > 0 ? stage : "Claude is analysing the timings…") : null,
                analysisError.Length > 0 ? Parts.Banner("No analysis", analysisError, Tone.Danger) : null,
                running || answer is null ? null : AnswerView(answer, claude.IsDemo),
                FlexRow(
                    Button("Copy summary", () => ExternalActions.Copy(PerformanceText.Report(report, props.App))).SubtleButton()
                        .AutomationName("Copy the slow calls of " + props.App),
                    Button("Refresh", Refresh).SubtleButton().AutomationName("Read the timings again"))
                    with { Wrap = FlexWrap.Wrap, ColumnGap = 8, RowGap = 4 });
        }

        return Card(VStack(12, head, body));
    }

    private static Element AnswerView(ErrorAnalysisCache c, bool demo)
    {
        var meta = new List<string>();
        if (c.Result.Model.Length > 0) meta.Add(c.Result.Model);
        meta.Add(c.Result.Duration.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture) + " s");
        if (c.Result.CostUsd > 0) meta.Add("$" + c.Result.CostUsd.ToString("0.000", CultureInfo.InvariantCulture));
        if (demo) meta.Add("demo answer");

        return VStack(8,
            Border(Kit.Md(c.Result.Text)).Padding(12).CornerRadius(6).Background(Theme.SubtleFill),
            Kit.Muted("Based on: " + c.Basis).TextWrapping(),
            c.Lookups is { } lookups ? Kit.Muted(lookups).TextWrapping() : null,
            Kit.Muted(string.Join(" · ", meta)),
            Button("Copy answer", () => ExternalActions.Copy(c.Result.Text)).SubtleButton().HAlign(HorizontalAlignment.Left)
                .AutomationName("Copy the analysis"));
    }

    private static Element? Section(string label, string hint, IEnumerable<Element> rows)
    {
        var list = rows.ToArray();
        if (list.Length == 0) return null;
        return VStack(6,
            VStack(0, TextBlock(label).FontSize(13).SemiBold(), Kit.Muted(hint).TextWrapping()),
            VStack(10, list));
    }

    private static Element Code(string text) =>
        TextBlock(PerformanceText.Query(text)).FontFamily(Mono).FontSize(12).TextWrapping().MaxLines(3)
            .TextTrimming(TextTrimming.CharacterEllipsis).IsTextSelectionEnabled();

    private static Element Call(SlowCall c)
    {
        var hint = PerformanceText.PerRequestHint(c);
        return VStack(2,
            TextBlock(PerformanceText.Duration(c.TotalMs) + " in total · p95 " + PerformanceText.Duration(c.P95Ms) + " · "
                + PerformanceText.Count(c.Count, "call")).FontSize(13).SemiBold(),
            Kit.Muted(PerformanceText.Kind(c.Type, c.Target) + " · p50 " + PerformanceText.Duration(c.P50Ms) + " · in " + PerformanceText.Count(c.Requests, "request")),
            Kit.Muted("Listed because: " + PerformanceText.Reason(c)).TextWrapping(),
            hint is null ? null : TextBlock(hint).FontSize(12).Foreground(Kit.Fg(Tone.Warning)).TextWrapping(),
            Code(c.Text)).WithKey("call|" + c.Type + "|" + c.Target + "|" + c.Text);
    }

    private static Element Slower(SlowRegression r) =>
        VStack(2,
            TextBlock("p95 " + PerformanceText.Duration(r.P95BeforeMs) + " → " + PerformanceText.Duration(r.P95NowMs) + " · +" + PerformanceText.Duration(r.AddedMs) + " in total")
                .FontSize(13).SemiBold().Foreground(Kit.Fg(Tone.Warning)),
            Kit.Muted((r.Kind == "endpoint" ? r.Name : PerformanceText.Kind(r.Type, r.Target)) + " · " + PerformanceText.Count(r.CountNow, r.Kind == "endpoint" ? "request" : "call")
                + " (" + r.CountBefore.ToString("N0") + " a week ago) · average " + PerformanceText.Duration(r.AvgBeforeMs) + " → " + PerformanceText.Duration(r.AvgNowMs)).TextWrapping(),
            r.Kind == "endpoint" ? null : Code(r.Name)).WithKey("slower|" + r.Kind + "|" + r.Type + "|" + r.Target + "|" + r.Name);

    private static Element Request(SlowRequest r) =>
        VStack(2,
            TextBlock(r.Name).FontSize(13).SemiBold().TextTrimming(TextTrimming.CharacterEllipsis),
            Kit.Muted("p95 " + PerformanceText.Duration(r.P95Ms) + " · p50 " + PerformanceText.Duration(r.P50Ms) + " · "
                + PerformanceText.Count(r.Count, "request") + " · " + PerformanceText.Duration(r.TotalMs) + " in total"
                + (r.DepMs > 0 ? " · " + PerformanceText.Duration(r.DepMs) + " in calls" : ""))).WithKey("request|" + r.Name);

    private static Element Repeat(RepeatedCall r) =>
        VStack(2,
            TextBlock(r.Request + " · about " + Math.Round(r.AvgCalls).ToString("N0") + " calls per request").FontSize(13).SemiBold().TextWrapping(),
            Kit.Muted(PerformanceText.Kind(r.Type, r.Target) + " · worst " + r.MaxCalls.ToString("N0") + " · "
                + PerformanceText.Duration(r.AvgMs) + " per request · in " + r.Requests.ToString("N0") + " requests"),
            Code(r.Text)).WithKey("repeat|" + r.Request + "|" + r.Text);
}
