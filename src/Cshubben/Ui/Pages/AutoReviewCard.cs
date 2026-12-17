using System.Globalization;
using Cshubben.Core.Features.AutoReview;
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

/// <summary>
/// The Settings card for automatic reviews: the switch, who may ask (favourites only), why nothing can be posted when that is so,
/// and what was posted lately. A plain function of the settings and the record of reviews.
/// </summary>
static class AutoReviewCard
{
    private const int RecentShown = 5;

    public static Element Build(AppSettings settings)
    {
        var auto = Favorites.AutoReview;
        var favorites = Favorites.All;
        var now = DateTimeOffset.UtcNow;
        var blocked = AutoReviewService.Blocked(settings with { AutoReview = auto });
        var recent = AutoReviewService.Store.Recent(RecentShown);
        var running = AutoReviewService.Running;

        var who = favorites.Count == 0
            ? (Element)Kit.Muted("Add a favourite person under People first: only favourites can be marked.")
            : FlexRow(favorites.Select(p =>
                // Sets what the box shows rather than flipping it, so a click that WinUI reports twice cannot undo itself.
                // Never shrinks: a long login moves the whole box to the next line instead of wrapping its letters.
                CheckBox((bool?)auto.Allows(p), v => Favorites.SetAutoReview(p, v), p)
                    .Flex(shrink: 0)
                    .AutomationName("Let " + p + " ask for automatic reviews")
                    .WithKey(p)).ToArray()) with { Wrap = FlexWrap.Wrap, ColumnGap = 16, RowGap = 4 };

        // The rows are buttons with their own padding: pulled out so their text lines up with the label above.
        var list = recent.Count == 0
            ? (Element)Kit.Muted("None yet.")
            : VStack(0, recent.Select(r => Row(r, now, running is not null && running.Key == r.Key ? running : null)).ToArray()).Margin(-12, 0, -12, 0);

        return Kit.SettingsCard("Automatic reviews",
            "When a marked favourite requests your review, or asks for it in a comment that mentions you (\"@you review, please\"), Claude reviews "
            + "the pull request and the app posts the result in your name. It only comments, never approves or requests changes, and every review "
            + "says that it is automatic and that you have not read it. You can start one yourself: write that comment on any pull request, or press Auto-review now in its side panel.",
            ToggleSwitch(auto.Enabled, v => Favorites.SaveAutoReview(auto.WithEnabled(v, DateTimeOffset.UtcNow)), "On", "Off", "Review automatically when a marked favourite asks"),
            blocked is null ? Empty() : Parts.Banner("Nothing will be posted", blocked, Tone.Warning),
            VStack(6, Parts.Label("Who may ask"), who),
            Kit.Muted("Answers only what is asked after you switch this on and mark the person. At most "
                + auto.MaxPerDay.ToString(CultureInfo.InvariantCulture) + " reviews a day, and only while the app is running. "
                + "A posted review takes the pull request off your review queue: find it again below, or under Auto reviews in the sidebar.").TextWrapping(),
            VStack(6,
                Grid(
                    columns: [GridSize.Star(), GridSize.Auto],
                    rows: [GridSize.Auto],
                    Parts.Label("Recent automatic reviews").VAlign(VerticalAlignment.Center).Grid(column: 0),
                    (recent.Count == 0 ? null : Button("Show all", () => AutoReviewParts.OpenLog()).SubtleButton()
                        .AutomationName("Show all automatic reviews"))?.Grid(column: 1)),
                list));
    }

    /// <param name="running">Set when this is the review being made right now: the row then says the step and shows a ring, not an age.</param>
    private static Element Row(AutoReviewRecord record, DateTimeOffset now, AutoReviewProgress? running)
    {
        var what = record.Repo + " #" + record.Number.ToString(CultureInfo.InvariantCulture);
        var outcome = running is null ? AutoReviewText.Outcome(record) : AutoReviewText.RunningLine(running, now);
        var line = "@" + record.AskedBy + " asked · " + outcome;
        // A review that was cut short is tried again later, but the user should see that it happened.
        var failed = record.State == AutoReviewState.Failed || (running is null && record.State == AutoReviewState.Started);
        Element trailing = running is null
            ? Kit.Muted(Age.Format(record.At, now))
            : ProgressRing().IsActive().Width(16).Height(16);

        var content = Grid(
            columns: [GridSize.Star(), GridSize.Auto],
            rows: [GridSize.Auto],
            VStack(2,
                TextBlock(what + "  " + record.Title).SemiBold().TextTrimming(TextTrimming.CharacterEllipsis),
                (failed ? Kit.Muted(line).Foreground(Kit.Fg(Tone.Warning)) : Kit.Muted(line))
                    .TextWrapping().MaxLines(2).TextTrimming(TextTrimming.CharacterEllipsis)).Grid(column: 0),
            trailing.VAlign(VerticalAlignment.Center).Margin(8, 0, 0, 0).Grid(column: 1))
            .Padding(4, 6);

        return Button(content, () => { if (record.Url.Length > 0) Shell.OpenUrl(record.Url); })
            .SubtleButton()
            .HAlign(HorizontalAlignment.Stretch).HorizontalContentAlignment(HorizontalAlignment.Stretch)
            .AutomationName("Open " + what + " on GitHub. " + line)
            .WithKey(record.Key);
    }
}
