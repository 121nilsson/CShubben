using Cshubben.Core.Logic;
using Cshubben.Core.Model;
using Cshubben.Ui.Assist;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Layout;
using Microsoft.UI.Xaml;
using static Microsoft.UI.Reactor.Factories;

namespace Cshubben.Ui.Pages;

/// <summary>
/// The start page, built to answer one question: what should I do now? From the top: the date and a short summary (with the number that
/// needs you), the one thing to do first, the few next ones, your pull requests on their way to main, quiet health tiles, and a capture bar.
/// Claude's written briefing and the full lists follow for when you want more.
/// </summary>
static class OverviewPage
{
    public static Element Build(HubSnapshot snap, string? selectedId, Action<string> onSelect, bool compact = false, Cshubben.Core.Composition.NeedsSignals? signals = null, Action<Page>? go = null)
    {
        var o = OverviewModel.Compute(snap);
        var queue = Cshubben.Core.Composition.NeedsYouQueue.Build(snap, signals, snap.At);

        Element Section(string title, string empty, IReadOnlyList<Attention> items) =>
            Card(FlexColumn(
                Kit.Heading2(title, items.Count).Margin(0, 0, 0, 8),
                items.Count == 0
                    ? Kit.EmptyNote(empty)
                    : FlexColumn(items.Select(a =>
                        Rows.PrRow(a.Pr, a.Action, a.Pr.Id == selectedId, snap.At, onSelect, null, compact).WithKey(a.Pr.Id)).ToArray())));

        var nothingYet = snap.Authored.Count == 0 && snap.Reviews.Count == 0;
        Element emptyNote = nothingYet
            ? Card(VStack(6,
                BodyStrong("No pull requests found"),
                Kit.Muted("You have no open pull requests and no review requests right now. If that is not what you expect, "
                    + "check the muted repositories and organisations in Settings, and that your GitHub token can see those repositories "
                    + "(Settings, Run checks, tells you).").TextWrapping())).Margin(0, 0, 0, 16)
            : Empty();

        return ScrollView(Kit.Capped(
            FlexColumn(
                StartParts.Hero(snap, queue, signals),
                emptyNote,
                nothingYet && queue.Count == 0 ? Empty() : QueueCard.Build(queue, onSelect, go).Margin(0, 0, 0, 16),
                StartParts.Lane(snap, selectedId, onSelect).Margin(0, 0, 0, 12),
                StartParts.Health(signals, go).Margin(0, 0, 0, 12),
                CaptureBar.Build(go).Margin(0, 0, 0, 24),
                Border(Component<BriefingCard, BriefingProps>(new BriefingProps(snap, onSelect))).Margin(0, 0, 0, 16),
                Kit.SectionLabel("All your pull requests").Margin(0, 0, 0, 8),
                Section("Ready to merge", "Nothing is ready to merge.", o.ReadyToMerge).Margin(0, 0, 0, 12),
                Section("Needs your action", "All clear.", o.NeedsAction).Margin(0, 0, 0, 12),
                Section("Reviews waiting on you", "No reviews waiting.", o.ReviewsForYou))
            .FlexPadding(24, 16)));
    }
}
