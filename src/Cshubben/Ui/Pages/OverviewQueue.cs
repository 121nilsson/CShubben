using Cshubben.Core.Composition;
using Cshubben.Core.Logic;
using Cshubben.Ui.Assist;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Layout;
using Microsoft.UI.Xaml;
using static Microsoft.UI.Reactor.Factories;

namespace Cshubben.Ui.Pages;

/// <summary>
/// "Do next": the few most urgent things across pull requests, deployments, error spikes and Linear, in the order
/// <see cref="NeedsYouQueue"/> ranks them. A row opens what it is about: the pull request, or the page that has the detail.
/// </summary>
static class OverviewQueue
{
    public const int Shown = 6;

    public static Element Build(IReadOnlyList<NeedItem> queue, Action<string> onSelect, Action<Page>? go)
    {
        if (queue.Count == 0)
        {
            return Card(FlexColumn(
                Kit.Heading2("Do next").Margin(0, 0, 0, 8),
                Kit.EmptyNote("Nothing needs you right now.")));
        }

        var rows = queue.Take(Shown).Select((item, index) => Row(item, index + 1, onSelect, go).WithKey(item.Key)).ToArray();
        return Card(FlexColumn(
            Kit.Heading2("Do next", queue.Count).Margin(0, 0, 0, 8),
            FlexColumn(rows),
            queue.Count > Shown ? Kit.Muted("+" + (queue.Count - Shown) + " more, in the lists below and on the pages").Margin(4, 8, 0, 0) : null));
    }

    private static Element Row(NeedItem item, int rank, Action<string> onSelect, Action<Page>? go)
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

        return Button(content, Open)
            .SubtleButton()
            .HAlign(HorizontalAlignment.Stretch).HorizontalContentAlignment(HorizontalAlignment.Stretch)
            .AutomationName(rank + ". " + NeedsYouQueue.Label(item.Kind) + ": " + item.Title + ". " + item.Reason);
    }
}
