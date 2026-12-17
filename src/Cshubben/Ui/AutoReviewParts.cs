using Cshubben.Core.Composition;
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
    /// The inspector's card: what is happening with the automatic review of this pull request, what the user can do about it, and
    /// "Auto-review now". Null only on the viewer's own pull request when there is nothing to say about it.
    /// </summary>
    public static Element? InspectorCard(PullRequest pr, HubSnapshot snap)
    {
        var status = AutoReviewService.StatusOf(pr, snap, AutoReviewService.Store.All(), AutoReviewService.BlockedNow());
        var nowLabel = AutoReviewStatusOf.NowLabel(status, pr, snap.Viewer);
        if (status is null && nowLabel is null) return null;

        var sentence = status?.Sentence ?? "Nobody has asked for an automatic review of this pull request. You can ask for one yourself.";
        Element? action = null;
        if (status is { Kind: AutoReviewStatusKind.NotMarked, AskedBy: { } who })
        {
            // Only a favourite can be marked; a stranger's request says how to get there instead of offering a button that cannot work.
            if (Favorites.IsFavorite(who))
            {
                action = Button("Let @" + who + " ask for automatic reviews", () => Favorites.SetAutoReview(who, true))
                    .SubtleButton().AutomationName("Let " + who + " ask for automatic reviews");
            }
            else
            {
                sentence += " Only favourite people can be marked: add @" + who + " under Settings > Reviews first.";
            }
        }

        var log = Button("All automatic reviews", () => OpenLog()).SubtleButton().AutomationName("Open the log of automatic reviews");
        var record = status?.Record;
        var onGitHub = record is { State: AutoReviewState.Posted, Url.Length: > 0 }
            ? Button("Open on GitHub", () => Shell.OpenUrl(record.Url)).SubtleButton()
            : null;

        return Card(VStack(8,
            HStack(8, Kit.Muted("AUTOMATIC REVIEW").VAlign(VerticalAlignment.Center), status is null ? null : Pill(status)),
            Kit.Muted(sentence).TextWrapping(),
            nowLabel is null ? null : Component<AutoReviewNowButton, AutoReviewNowProps>(new AutoReviewNowProps(pr, nowLabel)).WithKey("auto-now-" + pr.Id),
            // Subtle buttons carry their own padding: pulled left so their text lines up with the sentence.
            (FlexRow(action, onGitHub, log) with { Wrap = Microsoft.UI.Reactor.Layout.FlexWrap.Wrap, ColumnGap = 4, RowGap = 4 }).Margin(-11, 0, 0, 0)));
    }
}

sealed record AutoReviewNowProps(PullRequest Pr, string Label);

/// <summary>
/// "Auto-review now", in two steps: the first press says what will happen (a review posted from the user's account that they have not read),
/// the second queues it. Says why when it cannot be done (writes to GitHub off, Claude Code missing, demo data).
/// </summary>
sealed class AutoReviewNowButton : Component<AutoReviewNowProps>
{
    public override Element Render()
    {
        var (confirming, setConfirming) = UseState(false, true);
        var (problem, setProblem) = UseState<string?>(null, true);
        var pr = Props.Pr;

        if (!confirming)
        {
            return VStack(6,
                Button("✦ " + Props.Label, () => { setProblem(null); setConfirming(true); })
                    .ToolTip("Claude reviews this pull request now and posts the result as a comment review in your name.")
                    .AutomationName(Props.Label),
                problem is null ? null : Kit.Muted(problem).Foreground(Kit.Fg(Tone.Warning)).TextWrapping());
        }

        return Border(VStack(8,
                BodyStrong("Post Claude's review in your name?"),
                Kit.Muted("Claude reviews " + pr.Repo + " #" + pr.Number + " now and posts what it finds as a comment review from your account, "
                    + "marked as automatic and as not read by you. It never approves or requests changes.").TextWrapping(),
                HStack(8,
                    Button("Review and post", () =>
                    {
                        var why = AutoReviewService.RequestNow(pr);
                        setConfirming(false);
                        setProblem(why);
                    }).AccentButton().AutomationName("Review with Claude and post in my name"),
                    Button("Cancel", () => setConfirming(false)))))
            .Background(Kit.Bg(Tone.Accent)).CornerRadius(8).Padding(12);
    }
}
