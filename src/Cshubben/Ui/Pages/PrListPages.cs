using Cshubben.Core.Logic;
using Cshubben.Core.Model;
using Cshubben.Services;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Layout;
using Microsoft.UI.Xaml;
using static Microsoft.UI.Reactor.Factories;

namespace Cshubben.Ui.Pages;

static class PrListPages
{
    /// <summary>My PRs, grouped by what they need.</summary>
    public static Element Mine(HubSnapshot snap, string? selectedId, Action<string> onSelect, bool compact = false)
    {
        if (snap.Authored.Count == 0)
        {
            return Page("My PRs", "Open pull requests you created", new[]
            {
                EmptyCard("No open pull requests of yours",
                    "When you open a pull request on GitHub it shows up here after the next refresh. "
                    + "If you expected some, check the muted repositories and organisations in Settings, and that your token can see those repositories."),
            });
        }

        var all = snap.Authored.Select(p => new Attention(p, NextAction.For(p))).ToList();
        var groups = new (string Title, Func<Attention, bool> Match)[]
        {
            ("Ready to merge", a => a.Action.Kind == NextActionKind.Merge),
            ("Needs your action", a => a.Action.IsActionable && a.Action.Kind != NextActionKind.Merge),
            ("Waiting on others", a => !a.Action.IsActionable),
        };
        return Page("My PRs", "Open pull requests you created",
            groups.Select(g => Group(g.Title, all.Where(g.Match).OrderBy(a => a.Pr.UpdatedAt).ToList(), snap, selectedId, onSelect, null, compact)));
    }

    /// <summary>The review queue: asked of you, asked of your teams, and what is waiting on others.</summary>
    public static Element Reviews(HubSnapshot snap, string? selectedId, Action<string> onSelect, bool compact = false)
    {
        if (snap.Reviews.Count == 0)
        {
            return Page("Review queue", "Pull requests where you are a reviewer", new[]
            {
                EmptyCard("Nobody is waiting for your review",
                    "Review requests addressed to you show up here. If you expected some, check the muted repositories and organisations in Settings."),
            });
        }

        var all = snap.Reviews.Select(p =>
        {
            snap.ReviewInfos.TryGetValue(p.Id, out var info);
            return (Item: new Attention(p, NextAction.For(p, info)), Section: ReviewQueue.SectionOf(info), State: ReviewQueue.StateOf(info),
                Direct: info?.RequestedDirectly == true, Label: ReviewQueue.RequestLabel(info));
        }).ToList();

        // "You" is implied in the first section and the team in the second needs a pill; the last section shows where it came from.
        // Before it: where the automatic review stands, when there is one to speak of (read once for the whole list).
        var records = AutoReviewService.Store.All();
        var blocked = AutoReviewService.BlockedNow();
        var badges = all.ToDictionary(x => x.Item.Pr.Id, x =>
        {
            var auto = AutoReviewService.StatusOf(x.Item.Pr, snap, records, blocked) is { InList: true } status ? AutoReviewParts.Pill(status) : null;
            var source = x.Label is null || x.Section == ReviewSection.AskedOfYou ? null : Kit.Pill(x.Label, x.Direct ? Tone.Accent : Tone.Neutral);
            return auto is null || source is null ? auto ?? source : HStack(6, auto, source);
        });

        var groups = Enum.GetValues<ReviewSection>()
            .Select(section => Group(ReviewQueue.SectionLabel(section),
                all.Where(x => x.Section == section)
                    .OrderBy(x => ReviewQueue.Rank(x.State)).ThenByDescending(x => x.Item.Pr.UpdatedAt)
                    .Select(x => x.Item).ToList(),
                snap, selectedId, onSelect, badges, compact));
        return Page("Review queue", "Pull requests where you are a reviewer", groups);
    }

    private static Element EmptyCard(string title, string message) =>
        Card(VStack(6, BodyStrong(title), Kit.Muted(message).TextWrapping()));

    private static Element Group(string title, IReadOnlyList<Attention> items, HubSnapshot snap, string? selectedId, Action<string> onSelect, IReadOnlyDictionary<string, Element?>? badges = null, bool compact = false) =>
        items.Count == 0
            ? Empty()
            : Card(FlexColumn(
                Kit.Heading2(title, items.Count).Margin(0, 0, 0, 8),
                FlexColumn(items.Select(a => Rows.PrRow(a.Pr, a.Action, a.Pr.Id == selectedId, snap.At, onSelect, badges is not null && badges.TryGetValue(a.Pr.Id, out var b) ? b : null, compact).WithKey(a.Pr.Id)).ToArray())))
                .Margin(0, 0, 0, 12);

    private static Element Page(string title, string subtitle, IEnumerable<Element> groups) =>
        ScrollView(Kit.Capped(FlexColumn(new[] { Kit.PageHeader(title, subtitle) }.Concat(groups).ToArray()).FlexPadding(24, 16)));
}
