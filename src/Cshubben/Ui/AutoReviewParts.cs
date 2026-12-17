using Cshubben.Core.Features.AutoReview;
using Cshubben.Core.Logic;
using Cshubben.Core.Model;
using Cshubben.Services;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Xaml;
using static Microsoft.UI.Reactor.Factories;

namespace Cshubben.Ui;

/// <summary>
/// How a pull request's automatic review is shown outside Settings: a pill in the review queue and a card in the inspector. Both say
/// the same thing (<see cref="AutoReviewStatus"/>), so the user can tell at a glance whether Claude is on it, done, or why not.
/// </summary>
static class AutoReviewParts
{
    /// <summary>Goes to the log of automatic reviews. The shell sets it; the default does nothing.</summary>
    public static Action OpenLog { get; set; } = () => { };

    /// <summary>The pill for a list row, the full sentence as its tooltip. (A ring inside a pill this small renders as a stray arc.)</summary>
    public static Element Pill(AutoReviewStatus status) =>
        Kit.Pill(status.Short, status.Tone).ToolTip(status.Sentence).AutomationName(status.Short + ". " + status.Sentence);

    /// <summary>
    /// The inspector's card: what is happening with the automatic review of this pull request and what the user can do about it. Null when
    /// there is nothing to say (nobody asked personally, the viewer's own pull request).
    /// </summary>
    public static Element? InspectorCard(PullRequest pr, HubSnapshot snap)
    {
        var status = AutoReviewService.StatusOf(pr, snap, AutoReviewService.Store.All(), AutoReviewService.BlockedNow());
        if (status is null) return null;

        var sentence = status.Sentence;
        Element? action = null;
        if (status.Kind == AutoReviewStatusKind.NotMarked && status.AskedBy is { } who)
        {
            // Only a favourite can be marked; a stranger's request says how to get there instead of offering a button that cannot work.
            if (Favorites.IsFavorite(who))
            {
                action = Button("Let @" + who + " ask for automatic reviews", () => Favorites.SetAutoReview(who, true))
                    .AutomationName("Let " + who + " ask for automatic reviews");
            }
            else
            {
                sentence += " Only favourite people can be marked: add @" + who + " under Settings > Reviews first.";
            }
        }

        var log = Button("All automatic reviews", () => OpenLog()).SubtleButton().AutomationName("Open the log of automatic reviews");
        var record = status.Record;
        var onGitHub = record is { State: AutoReviewState.Posted, Url.Length: > 0 }
            ? Button("Open on GitHub", () => Shell.OpenUrl(record.Url)).SubtleButton()
            : null;

        return Card(VStack(8,
            HStack(8, Kit.Muted("AUTOMATIC REVIEW").VAlign(VerticalAlignment.Center), Pill(status)),
            Kit.Muted(sentence).TextWrapping(),
            // Subtle buttons carry their own padding: pulled left so their text lines up with the sentence, unless a real button leads.
            (FlexRow(action, onGitHub, log) with { Wrap = Microsoft.UI.Reactor.Layout.FlexWrap.Wrap, ColumnGap = 4, RowGap = 4 })
                .Margin(action is null ? -11 : 0, 0, 0, 0)));
    }
}
