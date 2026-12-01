using Cshubben.Core.Features.Errors;
using Cshubben.Core.Logic;
using Cshubben.Services;
using Cshubben.Ui.Assist;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Layout;
using Microsoft.UI.Xaml;
using static Microsoft.UI.Reactor.Factories;

namespace Cshubben.Ui.Pages;

/// <param name="At">When the error happened; the request is looked for near it.</param>
sealed record ErrorOperationProps(IErrorSource Source, string OperationId, DateTimeOffset At);

/// <summary>
/// "Show the whole request": everything Application Insights recorded for the operation of the latest error line, across applications,
/// oldest first, with the time since the start. Read only when asked for (one more query).
/// </summary>
sealed class ErrorOperationPanel : Component<ErrorOperationProps>
{
    private const string Mono = "Cascadia Mono, Consolas";

    public override Element Render()
    {
        var p = Props;
        var (open, setOpen) = UseState(false);
        var resource = UseResource<OperationTrace?>(
            async ct => open ? await p.Source.LoadOperationAsync(p.OperationId, p.At, ct) : null,
            new object[] { p.OperationId, open });

        var label = TextBlock("The request").FontSize(12).SemiBold().Foreground(Theme.SecondaryText);
        if (!open)
        {
            return FlexColumn(label,
                Button("Show the whole request", () => setOpen(true)).SubtleButton().HAlign(HorizontalAlignment.Left)
                    .ToolTip("Every call, exception and log line of the request this error happened in, across applications.")
                    .AutomationName("Show the whole request of this error")) with { RowGap = 4 };
        }

        if (Parts.IsLoading(resource)) return FlexColumn(label, Parts.Busy("Reading the request…")) with { RowGap = 4 };
        if (resource is AsyncValue<OperationTrace?>.Error failed)
            return FlexColumn(label, Kit.Muted("Could not read the request: " + failed.Exception.Message).TextWrapping()) with { RowGap = 4 };

        var trace = Parts.Peek(resource);
        if (trace is null) return FlexColumn(label, Kit.Muted("This log source cannot follow a request across applications.")) with { RowGap = 4 };
        if (trace.IsEmpty) return FlexColumn(label, Kit.Muted("Nothing was recorded for this request within an hour of the error.")) with { RowGap = 4 };

        var start = trace.Steps[0].At;
        var rows = trace.Steps.Take(80).Select((s, i) =>
        {
            var failed = s.Kind == "exception" || (s.Success == false && s.Kind is "request" or "dependency");
            var detail = OperationText.Detail(s);
            return Grid(
                columns: [GridSize.Px(76), GridSize.Star()],
                rows: [GridSize.Auto],
                TextBlock(OperationText.Offset(s, start)).FontFamily(Mono).FontSize(12).Foreground(Theme.SecondaryText).Grid(column: 0),
                VStack(0,
                    TextBlock(OperationText.Line(s)).FontSize(12).TextWrapping().Foreground(failed ? Kit.Fg(Tone.Danger) : Theme.PrimaryText),
                    detail.Length == 0 ? null : TextBlock(detail).FontFamily(Mono).FontSize(11).Foreground(Theme.SecondaryText).TextWrapping().MaxLines(2)
                        .TextTrimming(TextTrimming.CharacterEllipsis).IsTextSelectionEnabled()).Grid(column: 1)).WithKey(i.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }).ToArray();

        return FlexColumn(
            label,
            Kit.Muted(trace.Steps.Count + " steps · " + string.Join(", ", trace.Steps.Select(s => s.App).Where(a => a.Length > 0).Distinct())).TextWrapping(),
            Border(ScrollView(VStack(6, rows)).MaxHeight(360)).Background(Theme.SubtleFill).CornerRadius(6).Padding(10, 8),
            FlexRow(
                Button("Copy request", () => ExternalActions.Copy(OperationText.Describe(trace))).SubtleButton().AutomationName("Copy the request as text"),
                Button("Hide", () => setOpen(false)).SubtleButton().AutomationName("Hide the request"))
                with { Wrap = FlexWrap.Wrap, ColumnGap = 8, RowGap = 4 }) with { RowGap = 6 };
    }
}
