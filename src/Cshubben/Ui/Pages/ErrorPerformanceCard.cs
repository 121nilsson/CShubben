using Cshubben.Core.Features.Errors;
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
sealed record ErrorPerformanceProps(IErrorSource Source, string SourceKey, string App, bool Demo, Action OpenSettings);

/// <summary>
/// Slow calls of one application: database queries and other calls that take long or much time in total, endpoints with a slow tail,
/// and the same call made many times inside one request (a loop). Collapsed by default and read only when opened, because it is
/// three more queries to the log service. Hidden when the source has no timing data (Grafana/Loki).
/// </summary>
sealed class ErrorPerformanceCard : Component<ErrorPerformanceProps>
{
    private const string Mono = "Cascadia Mono, Consolas";
    private const int Shown = 8;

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
            VStack(2, title, Kit.Muted("Slow queries, slow endpoints and calls repeated inside one request, last 24 hours").TextWrapping()).Grid(column: 0),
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
            body = VStack(14,
                Section("Repeated inside one request", "A loop or a missing batch: the same call made again and again.", report.Repeats.Take(Shown).Select(Repeat)),
                Section("Slow or heavy calls", "Database queries and other calls, most total time first.", report.Calls.Take(Shown).Select(Call)),
                Section("Slow endpoints", "Requests whose slowest 5 % take long.", report.Requests.Take(Shown).Select(Request)),
                report.Problems.Count == 0 ? null : Kit.Muted("Could not read: " + string.Join("; ", report.Problems)).TextWrapping(),
                FlexRow(
                    Button("Copy summary", () => ExternalActions.Copy(PerformanceText.Report(report, props.App))).SubtleButton()
                        .AutomationName("Copy the slow calls of " + props.App),
                    Button("Refresh", Refresh).SubtleButton().AutomationName("Read the timings again"))
                    with { Wrap = FlexWrap.Wrap, ColumnGap = 8, RowGap = 4 });
        }

        return Card(VStack(12, head, body));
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

    private static Element Call(SlowCall c) =>
        VStack(2,
            TextBlock(PerformanceText.Duration(c.TotalMs) + " in total · p95 " + PerformanceText.Duration(c.P95Ms) + " · "
                + c.Count.ToString("N0") + " calls").FontSize(13).SemiBold(),
            Kit.Muted(PerformanceText.Kind(c.Type, c.Target) + " · p50 " + PerformanceText.Duration(c.P50Ms) + " · in " + c.Requests.ToString("N0") + " requests"),
            Code(c.Text)).WithKey("call|" + c.Type + "|" + c.Target + "|" + c.Text);

    private static Element Request(SlowRequest r) =>
        VStack(2,
            TextBlock(r.Name).FontSize(13).SemiBold().TextTrimming(TextTrimming.CharacterEllipsis),
            Kit.Muted("p95 " + PerformanceText.Duration(r.P95Ms) + " · p50 " + PerformanceText.Duration(r.P50Ms) + " · "
                + r.Count.ToString("N0") + " requests · " + PerformanceText.Duration(r.TotalMs) + " in total")).WithKey("request|" + r.Name);

    private static Element Repeat(RepeatedCall r) =>
        VStack(2,
            TextBlock(r.Request + " · about " + Math.Round(r.AvgCalls).ToString("N0") + " calls per request").FontSize(13).SemiBold().TextWrapping(),
            Kit.Muted(PerformanceText.Kind(r.Type, r.Target) + " · worst " + r.MaxCalls.ToString("N0") + " · "
                + PerformanceText.Duration(r.AvgMs) + " per request · in " + r.Requests.ToString("N0") + " requests"),
            Code(r.Text)).WithKey("repeat|" + r.Request + "|" + r.Text);
}
