using Cshubben.Core.Composition;
using Cshubben.Core.Logic;
using Cshubben.Services;
using Cshubben.Ui.Assist;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Layout;
using Microsoft.UI.Xaml;
using static Microsoft.UI.Reactor.Factories;

namespace Cshubben.Ui.Pages;

sealed record QueueProps(IReadOnlyList<NeedItem> Queue, Action<string> OnSelect, Action<Page>? Go);

/// <summary>
/// "Do next": the few most urgent things across pull requests, deployments, error spikes and Linear, in the order
/// <see cref="NeedsYouQueue"/> ranks them. A row opens what it is about: the pull request, or the page that has the detail.
/// "Later" hides a row until tomorrow morning (<see cref="QueueSnoozeStore"/>); it comes back by itself, or at once from the line under the list.
/// </summary>
sealed class QueueCard : Component<QueueProps>
{
    public const int Shown = 6;

    public static Element Build(IReadOnlyList<NeedItem> queue, Action<string> onSelect, Action<Page>? go) =>
        Component<QueueCard, QueueProps>(new QueueProps(queue, onSelect, go));

    public override Element Render()
    {
        var (tick, setTick) = UseState(0);
        var now = DateTimeOffset.UtcNow;
        var store = QueueSnoozes.Store;
        var visible = store.Filter(Props.Queue, now);
        var hidden = Props.Queue.Count - visible.Count;

        void Later(NeedItem item)
        {
            try
            {
                store.Snooze(item.Key, QueueSnoozeStore.TomorrowMorning(now, TimeZoneInfo.Local), now);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The row is hidden for this session only when the file cannot be written; nothing else to do.
            }

            setTick(tick + 1);
        }

        void ShowAll()
        {
            try
            {
                store.Clear();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Same: the in-memory list is already empty.
            }

            setTick(tick + 1);
        }

        Element? hiddenLine = hidden > 0
            ? FlexRow(
                Kit.Muted(hidden + (hidden == 1 ? " item is hidden until tomorrow morning" : " items are hidden until tomorrow morning")).VAlign(VerticalAlignment.Center),
                Button("Show", ShowAll).SubtleButton().AutomationName("Show the hidden items again")) with { ColumnGap = 6, AlignItems = FlexAlign.Center }
            : null;

        if (visible.Count == 0)
        {
            return Card(FlexColumn(
                Kit.Heading2("Do next").Margin(0, 0, 0, 8),
                Kit.EmptyNote("Nothing needs you right now."),
                hiddenLine));
        }

        var rows = visible.Take(Shown).Select((item, index) => Row(item, index + 1, Props.OnSelect, Props.Go, () => Later(item)).WithKey(item.Key)).ToArray();
        return Card(FlexColumn(
            Kit.Heading2("Do next", visible.Count).Margin(0, 0, 0, 8),
            FlexColumn(rows),
            visible.Count > Shown ? Kit.Muted("+" + (visible.Count - Shown) + " more, in the lists below and on the pages").Margin(4, 8, 0, 0) : null,
            hiddenLine?.Margin(4, 6, 0, 0)));
    }

    private static Element Row(NeedItem item, int rank, Action<string> onSelect, Action<Page>? go, Action later)
    {
        void Open()
        {
            switch (item.Kind)
            {
                case NeedKind.MainRed or NeedKind.DeployFailed:
                    go?.Invoke(Page.Drift);
                    break;
                case NeedKind.ErrorSpike:
                    if (item.App is not null) ErrorsFocus.Request(item.App);
                    go?.Invoke(Page.Errors);
                    break;
                case NeedKind.ReviewBacklog:
                    go?.Invoke(Page.Reviews);
                    break;
                case NeedKind.LinearSync:
                    go?.Invoke(Page.Linear);
                    break;
                default:
                    if (item.PrId is not null) onSelect(item.PrId);
                    break;
            }
        }

        var content = Grid(
            columns: [GridSize.Px(28), GridSize.Px(84), GridSize.Star()],
            rows: [GridSize.Auto],
            Kit.Muted(rank.ToString()).VAlign(VerticalAlignment.Center).Grid(column: 0),
            Kit.Pill(NeedsYouQueue.Label(item.Kind), item.Tone).HAlign(HorizontalAlignment.Left).VAlign(VerticalAlignment.Center).Grid(column: 1),
            VStack(2,
                TextBlock(item.Title).SemiBold().TextTrimming(TextTrimming.CharacterEllipsis),
                Kit.Muted(item.Reason).TextWrapping().MaxLines(2).TextTrimming(TextTrimming.CharacterEllipsis)).Grid(column: 2))
            .Padding(4, 6);

        var open = Button(content, Open)
            .SubtleButton()
            .HAlign(HorizontalAlignment.Stretch).HorizontalContentAlignment(HorizontalAlignment.Stretch)
            .AutomationName(rank + ". " + NeedsYouQueue.Label(item.Kind) + ": " + item.Title + ". " + item.Reason);

        return Grid(
            columns: [GridSize.Star(), GridSize.Auto],
            rows: [GridSize.Auto],
            open.Grid(column: 0),
            Button("Later", later).SubtleButton().VAlign(VerticalAlignment.Center).Margin(4, 0, 0, 0)
                .ToolTip("Hide until tomorrow morning")
                .AutomationName("Hide until tomorrow morning: " + item.Title).Grid(column: 1));
    }
}
