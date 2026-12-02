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
/// "Do this first" and "Up next": the few most urgent things across pull requests, deployments, error spikes and Linear, in the order
/// <see cref="NeedsYouQueue"/> ranks them. The top item is a big card with one primary button; the next few are rows below it.
/// A row opens what it is about: the pull request, or the page that has the detail.
/// "Later" hides an item until tomorrow morning (<see cref="QueueSnoozeStore"/>); it comes back by itself, or at once from the line under the list.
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

        var first = visible[0];
        var focus = Focus(first, Props.OnSelect, Props.Go, () => Later(first));
        var rest = visible.Skip(1).Take(Shown - 1).ToList();
        if (rest.Count == 0)
            return FlexColumn(focus, hiddenLine?.Margin(4, 6, 0, 0));

        var rows = rest.Select((item, index) => Row(item, index + 2, Props.OnSelect, Props.Go, () => Later(item)).WithKey(item.Key)).ToArray();
        return FlexColumn(
            focus,
            Card(FlexColumn(
                Kit.Heading2("Up next", visible.Count - 1).Margin(0, 0, 0, 8),
                FlexColumn(rows),
                visible.Count > Shown ? Kit.Muted("+" + (visible.Count - Shown) + " more, in the lists below and on the pages").Margin(4, 8, 0, 0) : null,
                hiddenLine?.Margin(4, 6, 0, 0)))) with { RowGap = 12 };
    }

    /// <summary>The verb on the focus card's one primary button: where a click takes you.</summary>
    public static string OpenLabel(NeedKind kind) => kind switch
    {
        NeedKind.MainRed or NeedKind.DeployFailed => "Open drift",
        NeedKind.ErrorSpike => "Open errors",
        NeedKind.Review => "Open review",
        NeedKind.ReviewBacklog => "Open review queue",
        NeedKind.ReadyToMerge => "Open to merge",
        NeedKind.LinearSync => "Open Linear",
        _ => "Open pull request",
    };

    /// <summary>
    /// The top of the queue as one big card with one primary button: the thing to do first. Its edge takes the item's tone, so a red main
    /// or an error spike is loud and a quiet merge is not.
    /// </summary>
    private static Element Focus(NeedItem item, Action<string> onSelect, Action<Page>? go, Action later)
    {
        var tone = item.Tone == Tone.Neutral ? Tone.Accent : item.Tone;
        var buttons = FlexRow(
            Button(OpenLabel(item.Kind), () => Open(item, onSelect, go)).AccentButton()
                .AutomationName(OpenLabel(item.Kind) + ": " + item.Title),
            Button("Later", later).SubtleButton().ToolTip("Hide until tomorrow morning")
                .AutomationName("Hide until tomorrow morning: " + item.Title)) with { ColumnGap = 8, RowGap = 8, Wrap = FlexWrap.Wrap };

        return Card(VStack(8,
                HStack(8,
                    Kit.Pill("Do this first", tone).VAlign(VerticalAlignment.Center),
                    Kit.Muted(NeedsYouQueue.Label(item.Kind)).VAlign(VerticalAlignment.Center)),
                TextBlock(item.Title).FontSize(18).SemiBold().TextWrapping().MaxLines(2).TextTrimming(TextTrimming.CharacterEllipsis).ToolTip(item.Title),
                Body(item.Reason).Foreground(Theme.SecondaryText).TextWrapping(),
                buttons.Margin(0, 4, 0, 0)))
            .WithBorder(Kit.Fg(tone), 2)
            .Padding(20, 16);
    }

    private static void Open(NeedItem item, Action<string> onSelect, Action<Page>? go)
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

    private static Element Row(NeedItem item, int rank, Action<string> onSelect, Action<Page>? go, Action later)
    {
        var content = Grid(
            columns: [GridSize.Px(28), GridSize.Px(84), GridSize.Star()],
            rows: [GridSize.Auto],
            Kit.Muted(rank.ToString()).VAlign(VerticalAlignment.Center).Grid(column: 0),
            Kit.Pill(NeedsYouQueue.Label(item.Kind), item.Tone).HAlign(HorizontalAlignment.Left).VAlign(VerticalAlignment.Center).Grid(column: 1),
            VStack(2,
                TextBlock(item.Title).SemiBold().TextTrimming(TextTrimming.CharacterEllipsis),
                Kit.Muted(item.Reason).TextWrapping().MaxLines(2).TextTrimming(TextTrimming.CharacterEllipsis)).Grid(column: 2))
            .Padding(4, 6);

        var open = Button(content, () => Open(item, onSelect, go))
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
