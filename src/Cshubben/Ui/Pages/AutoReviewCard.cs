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

        var who = favorites.Count == 0
            ? (Element)Kit.Muted("Add a favourite person under People first: only favourites can be marked.")
            : FlexRow(favorites.Select(p =>
                CheckBox((bool?)auto.Allows(p), _ => Favorites.ToggleAutoReview(p), p)
                    .AutomationName("Let " + p + " ask for automatic reviews")
                    .WithKey(p)).ToArray()) with { Wrap = FlexWrap.Wrap, ColumnGap = 16, RowGap = 4 };

        var list = recent.Count == 0
            ? (Element)Kit.Muted("None yet.")
            : VStack(0, recent.Select(r => Row(r, now)).ToArray());

        return Kit.SettingsCard("Automatic reviews",
            "When a marked favourite asks for your review, by requesting it from you personally or in a comment that mentions you and asks "
            + "(\"@you review, please\", \"kan du granska?\"), Claude reviews the pull request and the app posts the result in your name: one comment "
            + "review with inline comments. It never approves or requests changes, and every review says that it is automatic and that you have not read it.",
            ToggleSwitch(auto.Enabled, v => Favorites.SaveAutoReview(auto.WithEnabled(v, DateTimeOffset.UtcNow)), "On", "Off", "Review automatically when a marked favourite asks"),
            blocked is null ? Empty() : Parts.Banner("Nothing will be posted", blocked, Tone.Warning),
            VStack(6, Parts.Label("Who may ask"), who),
            Kit.Muted("Only what is asked after you switch this on, and after you mark the person, is answered. At most "
                + auto.MaxPerDay.ToString(CultureInfo.InvariantCulture) + " reviews a day, one at a time, and only while the app is running. "
                + "A posted review takes you off the pull request's requested reviewers on GitHub, so it leaves your review queue: "
                + "the list below and the Notifications page are the way back to it.").TextWrapping(),
            VStack(6, Parts.Label("Recent automatic reviews"), list));
    }

    private static Element Row(AutoReviewRecord record, DateTimeOffset now)
    {
        var what = record.Repo + " #" + record.Number.ToString(CultureInfo.InvariantCulture);
        var outcome = AutoReviewText.Outcome(record);
        var line = "@" + record.AskedBy + " asked · " + outcome;
        var failed = record.State == AutoReviewState.Failed;

        var content = Grid(
            columns: [GridSize.Star(), GridSize.Auto],
            rows: [GridSize.Auto],
            VStack(2,
                TextBlock(what + "  " + record.Title).SemiBold().TextTrimming(TextTrimming.CharacterEllipsis),
                (failed ? Kit.Muted(line).Foreground(Kit.Fg(Tone.Warning)) : Kit.Muted(line))
                    .TextWrapping().MaxLines(2).TextTrimming(TextTrimming.CharacterEllipsis)).Grid(column: 0),
            Kit.Muted(Age.Format(record.At, now)).VAlign(VerticalAlignment.Center).Margin(8, 0, 0, 0).Grid(column: 1))
            .Padding(4, 6);

        return Button(content, () => { if (record.Url.Length > 0) Shell.OpenUrl(record.Url); })
            .SubtleButton()
            .HAlign(HorizontalAlignment.Stretch).HorizontalContentAlignment(HorizontalAlignment.Stretch)
            .AutomationName("Open " + what + " on GitHub. " + line)
            .WithKey(record.Key);
    }
}
