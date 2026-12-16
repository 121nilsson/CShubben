using Cshubben.Core.Features.AutoReview;
using Cshubben.Core.Shared;
using Cshubben.Core.Logic;
using Cshubben.Core.Model;
using Cshubben.Services;
using Cshubben.Ui.Assist;
using Cshubben.Ui.Pipeline;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Layout;
using Microsoft.UI.Xaml;
using static Microsoft.UI.Reactor.Factories;

namespace Cshubben.Ui;

/// <summary>
/// The right-hand panel for a pull request. Built for a fast decision: the state of the PR is readable in one
/// glance (status strip), the single best next step is the one big button, and the integrations (Claude, Linear,
/// notes) are one click away instead of buried at the bottom of a long scroll.
/// </summary>
static class Inspector
{
    public static readonly string[] Tabs = ["Overview", "Comments", "Files", "Pipeline"];

    /// <summary>
    /// Called with the PR id when the user presses "Start review" or "Re-review". The app assigns this to open the review page;
    /// the default does nothing. Where the Claude, GitHub-action and Linear services come from: see <c>IntegrationServices</c>.
    /// </summary>
    public static Action<string> OpenReview { get; set; } = _ => { };

    public static Element Build(PullRequest pr, HubSnapshot snap, int tab, Action<int> setTab, Action close, bool fullPage = false)
    {
        snap.ReviewInfos.TryGetValue(pr.Id, out var info);
        var action = NextAction.For(pr, info);

        var header = Grid(
            columns: [GridSize.Star(), GridSize.Auto],
            rows: [GridSize.Auto],
            VStack(4,
                Kit.Muted($"{pr.Repo} · #{pr.Number}"),
                TextBlock(pr.Title).FontSize(18).SemiBold().TextWrapping()).Grid(column: 0),
            (fullPage
                ? Button("← Back", close).SubtleButton().AutomationName("Back to list")
                : Button("✕", close).SubtleButton().AutomationName("Close")).VAlign(VerticalAlignment.Top).Grid(column: 1));

        var status = (FlexRow(
            Chip("CI", CiText(pr.Ci), CiTone(pr.Ci)),
            Chip("Review", ReviewText(pr.Review), ReviewTone(pr.Review)),
            Chip("Threads", pr.UnresolvedThreads == 0 ? "None open" : $"{pr.UnresolvedThreads} open",
                pr.UnresolvedThreads == 0 ? Tone.Neutral : Tone.Warning),
            Chip("Merge", MergeText(pr.Merge), MergeTone(pr.Merge))) with { Wrap = FlexWrap.Wrap, ColumnGap = 8, RowGap = 8 });

        var isReviewStep = action.Kind is NextActionKind.StartReview or NextActionKind.ReReview;
        // Merge has its own two-step confirmation (method, head sha, checks, approvals); every other step is one button.
        Element nextStep = action.Kind == NextActionKind.Merge
            ? Component<MergeNextStep, MergeNextStepProps>(new MergeNextStepProps(pr, action)).WithKey("merge-" + pr.Id)
            : Border(VStack(10,
                    Kit.Muted("NEXT STEP"),
                    action.IsActionable
                        ? Button(isReviewStep ? "▶ " + action.Label : action.Label, () => RunNextStep(pr, action))
                            .AccentButton().HAlign(HorizontalAlignment.Stretch).AutomationName(action.Label)
                        : TextBlock(action.Label).FontSize(16).SemiBold().Foreground(Kit.Fg(action.Tone)),
                    Kit.Muted(action.Reason).TextWrapping()))
                .Background(Kit.Bg(action.Tone)).CornerRadius(8).Padding(16);

        // Approve, Request changes, Ask Claude, Linear issue, Save to notes and GitHub, with their panels. Keyed by PR so state resets.
        var quick = Component<QuickActions, QuickActionsProps>(new QuickActionsProps(pr)).WithKey("quick-" + pr.Id);

        var tabs = SelectorBar([.. Tabs.Select(t => SelectorBarItem(t))], tab, setTab);

        Element body = tab switch
        {
            0 => OverviewTab(pr, snap.At),
            1 => Component<ConversationTab, ConversationTabProps>(new ConversationTabProps(pr)).WithKey("conversation-" + pr.Id),
            3 => Component<PipelineTab, PipelineTabProps>(new PipelineTabProps(pr)).WithKey("pipeline-" + pr.Id),
            _ => Card(VStack(6, BodyStrong(Tabs[tab]), Kit.Muted("Coming soon.")))
        };

        // Everything under the header scrolls, so an open panel (Claude answer, composer) never squeezes the tabs out of view.
        var scrolling = FlexColumn(
            status.Flex(shrink: 0),
            nextStep.Flex(shrink: 0),
            Border(quick).Flex(shrink: 0),
            tabs.Flex(shrink: 0),
            body.Flex(shrink: 0)) with { RowGap = 12 };

        var panel = Border(FlexColumn(
                header.Flex(shrink: 0),
                ScrollView(scrolling).Flex(grow: 1, basis: 0)) with { RowGap = 12 })
            .Background(Theme.LayerFill).CornerRadius(8).Padding(20).Margin(0, 0, 8, 8);
        return fullPage ? Kit.Capped(panel, 760) : panel;
    }

    /// <summary>Review steps open the review page; everything else is one click away on GitHub.</summary>
    private static void RunNextStep(PullRequest pr, NextAction action)
    {
        if (action.Kind is NextActionKind.StartReview or NextActionKind.ReReview) OpenReview(pr.Id);
        else ExternalActions.OpenUrl(pr.Url);
    }

    private static Element OverviewTab(PullRequest pr, DateTimeOffset now)
    {
        var total = Math.Max(1, pr.Additions + pr.Deletions);
        var changes = Grid(
            columns: [GridSize.Star(Math.Max(pr.Additions, 0.0001)), GridSize.Star(Math.Max(pr.Deletions, 0.0001))],
            rows: [GridSize.Auto],
            Border(Empty()).Height(6).Background(Theme.SystemSuccess).Grid(column: 0),
            Border(Empty()).Height(6).Background(Theme.SystemCritical).Grid(column: 1));

        var facts = Card(VStack(10,
            // Wraps: next to an IDE the pane is too narrow for the author, both toggles and three facts on one line.
            FlexRow(
                HStack(8, Avatars.Of(pr.Author, 28), VStack(0, Kit.Muted("Author"), BodyStrong(pr.Author)),
                    Button(Favorites.IsFavorite(pr.Author) ? "★" : "☆", () => Favorites.Toggle(pr.Author)).SubtleButton().VAlign(VerticalAlignment.Center)
                        .ToolTip(Favorites.IsFavorite(pr.Author) ? "Remove " + pr.Author + " from your favourite people" : "Add " + pr.Author + " to your favourite people")
                        .AutomationName(Favorites.IsFavorite(pr.Author) ? "Remove from favourite people" : "Add to favourite people"),
                    // Only a favourite can be marked for automatic reviews (Settings, Automatic reviews).
                    Favorites.IsFavorite(pr.Author)
                        ? Button(Favorites.IsAutoReview(pr.Author) ? "✦ Auto-review" : "✧ Auto-review", () => Favorites.ToggleAutoReview(pr.Author)).SubtleButton().VAlign(VerticalAlignment.Center)
                            .Foreground(Favorites.IsAutoReview(pr.Author) ? Kit.Fg(Tone.Accent) : Theme.SecondaryText)
                            .ToolTip((Favorites.IsAutoReview(pr.Author)
                                    ? "Claude reviews automatically when " + pr.Author + " asks for your review. Press to stop."
                                    : "Let " + pr.Author + " get an automatic Claude review when they ask for your review.")
                                + (Favorites.AutoReview.Enabled ? "" : " Automatic reviews are switched off in Settings."))
                            .AutomationName(Favorites.IsAutoReview(pr.Author) ? "Stop automatic reviews for " + pr.Author : "Allow automatic reviews for " + pr.Author)
                        : null),
                // One unit, so the two dates move to the next line together.
                HStack(12,
                    VStack(0, Kit.Muted("Opened"), BodyStrong(Age.Format(pr.CreatedAt, now) + " ago")),
                    VStack(0, Kit.Muted("Updated"), BodyStrong(Age.Format(pr.UpdatedAt, now) + " ago"))))
                with { Wrap = FlexWrap.Wrap, ColumnGap = 12, RowGap = 8 },
            changes,
            Kit.Muted($"+{pr.Additions}  −{pr.Deletions}  ·  {pr.ChangedFiles} files  ·  size {pr.SizeLabel}  ·  "
                + (pr.Comments == 1 ? "1 comment" : pr.Comments + " comments")).TextWrapping(),
            // The automatic review of this pull request is being made right now.
            AutoReviewService.Running is { } running && running.PrId == pr.Id
                ? HStack(8,
                    ProgressRing().IsActive().Width(16).Height(16).VAlign(VerticalAlignment.Center),
                    Kit.Muted("Automatic review for @" + running.AskedBy + " · " + AutoReviewText.RunningLine(running, DateTimeOffset.UtcNow)).TextWrapping())
                : null));

        var description = Card(VStack(6, BodyStrong("Description"), Kit.Md(MarkdownTidy.Tidy(pr.Description))));
        var linear = Component<LinearPrCard, PullRequest>(pr).WithKey("linear-" + pr.Id);
        return FlexColumn(facts, linear, NotesRow(pr), description) with { RowGap = 12 };
    }

    /// <summary>"Notes (n)": notes that mention this PR by link or in their text. Nothing when there are none or the store fails.</summary>
    private static Element? NotesRow(PullRequest pr)
    {
        try
        {
            var all = Pages.NotesPage.Store.ListAsync().GetAwaiter().GetResult();
            var hits = Cshubben.Core.Features.Notes.NoteReferences.NotesMentioningPr(all, pr.Repo, pr.Number);
            if (hits.Count == 0) return null;
            var titles = hits.Take(3).Select(n => (Element)Kit.Muted(string.IsNullOrWhiteSpace(n.Title) ? "Untitled" : n.Title)
                .TextTrimming(TextTrimming.CharacterEllipsis)).ToArray();
            return Card(VStack(4, BodyStrong($"Notes ({hits.Count})"), VStack(2, titles)));
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static Element Chip(string label, string value, Tone tone) =>
        Border(VStack(2, Kit.Muted(label), TextBlock(value).SemiBold().Foreground(Kit.Fg(tone))))
            .Background(Theme.CardBackground).WithBorder(Theme.ControlStroke).CornerRadius(8).Padding(10, 8)
            .Flex(grow: 1, basis: 120);

    private static string CiText(CiState s) => s switch { CiState.Success => "Passing", CiState.Failure => "Failing", CiState.Pending => "Running", _ => "–" };
    private static Tone CiTone(CiState s) => s switch { CiState.Success => Tone.Success, CiState.Failure => Tone.Danger, CiState.Pending => Tone.Warning, _ => Tone.Neutral };
    private static string ReviewText(ReviewDecision r) => r switch { ReviewDecision.Approved => "Approved", ReviewDecision.ChangesRequested => "Changes", ReviewDecision.ReviewRequired => "Required", _ => "–" };
    private static Tone ReviewTone(ReviewDecision r) => r switch { ReviewDecision.Approved => Tone.Success, ReviewDecision.ChangesRequested => Tone.Warning, _ => Tone.Neutral };
    private static string MergeText(MergeState m) => m switch { MergeState.Mergeable => "Clean", MergeState.Conflicting => "Conflicts", _ => "Checking" };
    private static Tone MergeTone(MergeState m) => m switch { MergeState.Mergeable => Tone.Success, MergeState.Conflicting => Tone.Danger, _ => Tone.Neutral };
}
