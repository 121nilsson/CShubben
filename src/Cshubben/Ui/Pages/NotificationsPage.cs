using Cshubben.Core.Features.Notifications;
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
/// The notifications that were shown as toasts, newest first, grouped by day. A toast is gone when it is dismissed or the desktop is
/// locked; this list keeps the last 200. A row does what a click on the toast did (opens the pull request, or the Errors page on that
/// application). Rows that arrived since the last visit have a dot. Opening the page marks everything as seen.
/// </summary>
sealed class NotificationsPage : Component<PageContext>
{
    public override Element Render()
    {
        var store = NotificationHistory.Store;
        var (tick, setTick) = UseState(0);
        var seenBefore = UseRef(store.SeenAt());

        UseEffect(() =>
        {
            try
            {
                store.MarkAllSeen(DateTimeOffset.UtcNow);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Not saved; the dots go away at the next visit.
            }

            return () => { };
        }, Array.Empty<object>());

        var now = DateTimeOffset.UtcNow;
        var entries = store.Recent();

        void Clear()
        {
            try
            {
                store.Clear(DateTimeOffset.UtcNow);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The list in memory is already empty.
            }

            setTick(tick + 1);
        }

        var body = new List<Element?>();
        if (entries.Count == 0)
        {
            body.Add(Card(Kit.EmptyNote("No notifications yet. They appear here when Cshubben tells you about a pull request, a red main branch, a failed deployment or an error spike.")));
        }
        else
        {
            string? day = null;
            var group = new List<Element>();
            void Flush()
            {
                if (day is null || group.Count == 0) return;
                body.Add(Card(FlexColumn(Kit.Heading2(day).Margin(0, 0, 0, 8), FlexColumn(group.ToArray()))));
                group = new List<Element>();
            }

            foreach (var entry in entries)
            {
                var label = NotificationHistoryStore.DayLabel(entry.At, now, TimeZoneInfo.Local);
                if (label != day)
                {
                    Flush();
                    day = label;
                }

                group.Add(Row(entry, entry.At > seenBefore.Current, now));
            }

            Flush();
        }

        return ScrollView(Kit.Capped(
            FlexColumn(
                Grid(
                    columns: [GridSize.Star(), GridSize.Auto],
                    rows: [GridSize.Auto],
                    Kit.PageHeader("Notifications", "What Cshubben told you, newest first").Grid(column: 0),
                    entries.Count == 0
                        ? Empty().Grid(column: 1)
                        : Button("Clear", Clear).SubtleButton().VAlign(VerticalAlignment.Top).AutomationName("Clear the notification history").Grid(column: 1)),
                FlexColumn(body.Where(e => e is not null).Select(e => e!.Margin(0, 0, 0, 12)).ToArray()))
            .FlexPadding(24, 16)));
    }

    private static (string Label, Tone Tone) Describe(HistoryEntry entry) => entry.Kind switch
    {
        NotificationKind.MainRed => ("Main red", Tone.Danger),
        NotificationKind.DeployFailed => ("Deploy", Tone.Danger),
        NotificationKind.ErrorSpike => ("Errors", Tone.Danger),
        NotificationKind.NewError => ("Errors", Tone.Warning),
        NotificationKind.CiFailed => ("CI", Tone.Danger),
        NotificationKind.ChangesRequested => ("Changes", Tone.Warning),
        NotificationKind.ReviewRequested or NotificationKind.ReReviewRequested => ("Review", Tone.Accent),
        NotificationKind.Mention => ("Mention", Tone.Accent),
        NotificationKind.AutoReview => ("Claude", Tone.Accent),
        NotificationKind.ReadyToMerge or NotificationKind.Approved => ("Merge", Tone.Success),
        NotificationKind.LinearAssigned or NotificationKind.LinearOutOfSync => ("Linear", Tone.Warning),
        null => (entry.Count > 1 ? "Digest" : "Info", Tone.Neutral),
        _ => ("Update", Tone.Neutral),
    };

    private static Element Row(HistoryEntry entry, bool isNew, DateTimeOffset now)
    {
        var (label, tone) = Describe(entry);
        var content = Grid(
            columns: [GridSize.Px(14), GridSize.Px(84), GridSize.Star(), GridSize.Auto],
            rows: [GridSize.Auto],
            (isNew ? TextBlock("●").FontSize(8).Foreground(Theme.AccentText) : (Element)Empty()).VAlign(VerticalAlignment.Center).Grid(column: 0),
            Kit.Pill(label, tone).HAlign(HorizontalAlignment.Left).VAlign(VerticalAlignment.Center).Grid(column: 1),
            VStack(2,
                TextBlock(entry.Title).SemiBold().TextTrimming(TextTrimming.CharacterEllipsis),
                Kit.Muted(entry.Body).TextWrapping().MaxLines(2).TextTrimming(TextTrimming.CharacterEllipsis)).Grid(column: 2),
            Kit.Muted(Age.Format(entry.At, now)).VAlign(VerticalAlignment.Center).Margin(8, 0, 0, 0).Grid(column: 3))
            .Padding(4, 6);

        var name = (isNew ? "New: " : "") + label + ": " + entry.Title + ". " + entry.Body;
        return Button(content, () => NotificationsHub.HandleToastClick(entry.Url))
            .SubtleButton()
            .HAlign(HorizontalAlignment.Stretch).HorizontalContentAlignment(HorizontalAlignment.Stretch)
            .AutomationName(name)
            .WithKey(entry.At.UtcTicks + "|" + entry.Title);
    }
}
