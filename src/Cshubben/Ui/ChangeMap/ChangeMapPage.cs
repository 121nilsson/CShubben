using Cshubben.Core.Features.ChangeMap;
using Cshubben.Core.Logic;
using Cshubben.Core.Model;
using Cshubben.Services;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Hooks;
using Microsoft.UI.Reactor.Layout;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using static Microsoft.UI.Reactor.Factories;

namespace Cshubben.Ui.ChangeMaps;

/// <summary>
/// The change map of the selected pull request: which entry points reach the changed code, and which calls the change added or removed,
/// each with its line. Built from the local clone; demo data when there is no GitHub connection.
/// </summary>
sealed class ChangeMapPage : Component<PageContext>
{
    public override Element Render()
    {
        var ctx = Props;
        var pr = Resolve(ctx.Snapshot, ctx.SelectedId ?? AppOptions.SelectedPr);
        var live = !ctx.Services.ForcedDemo && ctx.Services.GitHub is not null && pr is not null;
        var (selected, setSelected) = UseState<string?>(AppOptions.StartMember is { } member ? MemberPrefix + member : null, true);
        var (tick, setTick) = UseState(0, true);
        var (showAll, setShowAll) = UseState(false, true);
        var (windowWidth, _) = UseWindowSize();
        var scroll = UseRef<ScrollView?>(null);

        // Which changed members the reader has been through. Kept for as long as this pull request's map is open.
        var (viewed, setViewed) = UseState<IReadOnlySet<string>>(new HashSet<string>(StringComparer.Ordinal), true);

        var resource = UseResource<ChangeMapResult?>(
            async ct => live ? await ChangeMapLoader.LoadAsync(ctx.Services, pr!, ct) : ChangeMapLoader.Demo(),
            new object[] { live, pr?.Id ?? "", tick },
            new ResourceOptions(CacheTime: TimeSpan.FromMinutes(10)));

        var title = pr is null ? "Change map" : "Change map · " + pr.Repo + "#" + pr.Number;
        var subtitle = live ? pr!.Title : "Demo map: connect GitHub and set a clones folder to map your own pull requests";

        ChangeMapResult? result = resource switch
        {
            AsyncValue<ChangeMapResult?>.Data d => d.Value,
            AsyncValue<ChangeMapResult?>.Reloading r => r.Previous,
            _ => null,
        };

        Element content;
        if (resource is AsyncValue<ChangeMapResult?>.Error error)
        {
            content = Kit.Banner(Tone.Danger, "Could not map this pull request", error.Exception.Message, "Try again", () => setTick(tick + 1));
        }
        else if (result is null)
        {
            content = Kit.LoadingState("Indexing the base and the head. Large solutions take a while the first time.");
        }
        else
        {
            // The selection names a layout position, so it is cleared when the view changes.
            void Toggle(bool all) { setSelected(null); setShowAll(all); }
            content = Body(result, showAll, Toggle, selected, key => setSelected(key == selected ? null : key), windowWidth, scroll, viewed, setViewed);
        }

        return Grid(
            columns: [GridSize.Star()],
            rows: [GridSize.Auto, GridSize.Star()],
            Kit.PageHeader(title, subtitle).Grid(row: 0),
            content.Margin(0, 12, 0, 0).Grid(row: 1))
            .Margin(24, 16, 24, 16);
    }

    private static PullRequest? Resolve(HubSnapshot snap, string? id) =>
        (id is null ? null : snap.All.FirstOrDefault(p => p.Id == id)) ?? snap.Reviews.FirstOrDefault() ?? snap.Authored.FirstOrDefault();

    /// <summary>A selection by member name, from <c>--member</c>; resolved to a card once the map is laid out.</summary>
    private const string MemberPrefix = "member:";

    private static Element Body(
        ChangeMapResult result, bool showAll, Action<bool> setShowAll, string? selected, Action<string> pick, double windowWidth, Ref<ScrollView?> scroll,
        IReadOnlySet<string> viewed, Action<IReadOnlySet<string>> setViewed)
    {
        var full = result.Map;
        if (full.Nodes.Count == 0)
            return FlexColumn(Summary(full, null, _ => { }), Kit.EmptyNote("No C# declarations changed in this pull request.")) with { RowGap = 12 };

        // By default only what the change touches and the paths from entry points down to it; tests and unchanged context are counted, not
        // drawn. Everything folds the tests into one card, so they do not crowd the entry column. Interface hops are one card, and members no
        // call connects to are listed under the drawing instead of posing as entry points.
        var view = ChangeMapView.Build(full, showAll);
        var layout = GraphLayout.Layout(view.Graph);
        if (selected is not null && selected.StartsWith(MemberPrefix, StringComparison.Ordinal))
        {
            selected = layout.Nodes.FirstOrDefault(n => n.Node.Current.Name == selected[MemberPrefix.Length..]) is { } named
                ? FlowCanvas.NodePrefix + named.Node.Key
                : null;
        }

        // Selecting from a chip, the side panel or the list under the drawing brings the card into view; a card already in view stays put.
        void Select(string key)
        {
            pick(key);
            if (key.StartsWith(FlowCanvas.NodePrefix, StringComparison.Ordinal)
                && layout.Nodes.FirstOrDefault(n => n.Node.Key == key[FlowCanvas.NodePrefix.Length..]) is { } card)
            {
                FlowPanning.Reveal(scroll.Current, card.X, card.Y, card.Width, card.Height);
            }
            else if (key.StartsWith(FlowCanvas.EdgePrefix, StringComparison.Ordinal) && int.TryParse(key[FlowCanvas.EdgePrefix.Length..], out var index)
                && index >= 0 && index < layout.Edges.Count)
            {
                var middle = layout.Edges[index].Middle;
                FlowPanning.Reveal(scroll.Current, middle.X - 16, middle.Y - 16, 32, 32);
            }
        }
        var drawing = layout.Nodes.Count == 0
            ? Kit.EmptyNote("No calls between the changed members.")
            : Border(FlowCanvas.Build(layout, view.Signals, viewed, selected, Select)).Padding(8)
                .HorizontalAlignment(HorizontalAlignment.Left).VerticalAlignment(VerticalAlignment.Top);
        // Keyed by the view, so switching it mounts a fresh scroller that fits the new map.
        var flow = Border(ScrollView(drawing)
                .ContentOrientation(ScrollingContentOrientation.Both)
                .ZoomMode(ScrollingZoomMode.Enabled).ZoomRange(0.4, 2.0)
                .HorizontalScrollMode(ScrollingScrollMode.Auto).VerticalScrollMode(ScrollingScrollMode.Auto)
                .OnMount(element =>
                {
                    FlowPanning.Attach(element);
                    scroll.Current = element as ScrollView;
                }))
            .Background(Theme.LayerFill).CornerRadius(8).BorderBrush(Theme.CardStroke).BorderThickness(1)
            .WithKey(showAll ? "map-all" : "map-focused");
        var canvas = view.Loose.Count == 0
            ? (Element)flow
            : Grid(
                columns: [GridSize.Star()],
                rows: [GridSize.Star(), GridSize.Auto],
                flow.Grid(row: 0),
                LooseTray.Build(view.Loose, viewed, selected, Select).Margin(0, 8, 0, 0).Grid(row: 1));

        // The reading order: changed members from the entry points inward. Next marks the one being left as viewed.
        var order = ReadingOrder.Of(layout, view.Loose);
        var current = selected is not null && selected.StartsWith(FlowCanvas.NodePrefix, StringComparison.Ordinal) ? selected[FlowCanvas.NodePrefix.Length..] : null;
        void SetViewed(string key, bool on)
        {
            var next = new HashSet<string>(viewed, StringComparer.Ordinal);
            if (on ? next.Add(key) : next.Remove(key)) setViewed(next);
        }

        void Step(int delta)
        {
            if (delta > 0 && current is not null && order.Contains(current)) SetViewed(current, true);
            if (ReadingOrder.Step(order, current, delta) is { } target && target != current) Select(FlowCanvas.NodePrefix + target);
        }

        var details = ScrollView(Details(result, layout, view, selected, Select, viewed, order, SetViewed));

        // Side by side when there is room; on a narrow window the details go under the drawing.
        var board = windowWidth >= 1100
            ? Grid(
                columns: [GridSize.Star(), GridSize.Px(windowWidth >= 1500 ? 400 : 340)],
                rows: [GridSize.Star()],
                canvas.Grid(column: 0),
                details.Margin(12, 0, 0, 0).Grid(column: 1))
            : Grid(
                columns: [GridSize.Star()],
                rows: [GridSize.Star(), GridSize.Px(selected is null ? 220 : 340)],
                canvas.Grid(row: 0),
                details.Margin(0, 12, 0, 0).Grid(row: 1));

        return Grid(
            columns: [GridSize.Star()],
            rows: [GridSize.Auto, GridSize.Auto, GridSize.Star()],
            Summary(full, layout, Select).Grid(row: 0),
            Toolbar(full, view, showAll, setShowAll, order, current, viewed, Step).Margin(0, 12, 0, 0).Grid(row: 1),
            board.Margin(0, 8, 0, 0).Grid(row: 2))
            .OnKeyDown((_, e) =>
            {
                // "." and "," step through the changes, like next and previous in a review. Not letters: those belong to the app's go-to chords.
                if (e.Handled || (int)e.Key is not (190 or 188) || Palette.KeyInput.IsDown(Windows.System.VirtualKey.Control) || Palette.KeyInput.IsDown(Windows.System.VirtualKey.Menu)) return;
                Step((int)e.Key == 190 ? 1 : -1);
                e.Handled = true;
            });
    }

    private static Element Toolbar(
        ChangeMap full, MapView focused, bool showAll, Action<bool> setShowAll,
        IReadOnlyList<string> order, string? current, IReadOnlySet<string> viewed, Action<int> step)
    {
        var parts = new List<string>();
        if (showAll)
        {
            parts.Add("All " + full.Nodes.Count + " members");
        }
        else
        {
            parts.Add(focused.Shown + " of " + full.Nodes.Count + " members");
            if (focused.HiddenTests > 0) parts.Add(focused.HiddenTests + (focused.HiddenTests == 1 ? " test hidden" : " tests hidden"));
            if (focused.HiddenContext > 0) parts.Add(focused.HiddenContext + " unchanged hidden");
        }

        var toggle = focused.Hidden == 0 ? (Element)TextBlock("") :
            ToggleSwitch(showAll, setShowAll, "Show tests and unchanged", "Show tests and unchanged").AutomationName("Show tests and unchanged members");
        // Where the reader is among the changes, and the way to the next one.
        var at = current is null ? -1 : order.ToList().IndexOf(current);
        var done = order.Count(viewed.Contains);
        var progress = (at < 0 ? order.Count + (order.Count == 1 ? " change" : " changes") : (at + 1) + " of " + order.Count)
            + (done == 0 ? "" : " · " + done + " viewed");
        var walk = order.Count == 0 ? (Element)TextBlock("") : HStack(4,
            Button(Kit.Glyph("\uE76B", 12), () => step(-1)).SubtleButton().Padding(8, 6).MinWidth(0).MinHeight(0)
                .AutomationName("Previous change").ToolTip("Previous change (,)"),
            Kit.Muted(progress).VerticalAlignment(VerticalAlignment.Center),
            Button(Kit.Glyph("\uE76C", 12), () => step(1)).SubtleButton().Padding(8, 6).MinWidth(0).MinHeight(0)
                .AutomationName("Next change").ToolTip("Next change (.) and mark this one as viewed"));

        return Grid(
            columns: [GridSize.Star(), GridSize.Auto, GridSize.Auto],
            rows: [GridSize.Auto],
            Kit.Muted(string.Join(" · ", parts)).TextTrimming(TextTrimming.CharacterEllipsis).VerticalAlignment(VerticalAlignment.Center)
                .ToolTip("Drag empty space or use the middle button to pan, Shift+wheel to scroll sideways, Ctrl+wheel to zoom").Grid(column: 0),
            walk.Margin(12, 0, 0, 0).VerticalAlignment(VerticalAlignment.Center).Grid(column: 1),
            toggle.Margin(12, 0, 0, 0).VerticalAlignment(VerticalAlignment.Center).Grid(column: 2));
    }

    private static Element Summary(ChangeMap map, FlowLayout? layout, Action<string> select)
    {
        var entries = map.AffectedEntries.Select(n => n.Current.Entry!.Label).Distinct().ToArray();
        var added = map.Edges.Count(e => e.Change == ChangeKind.Added);
        var removed = map.Edges.Count(e => e.Change == ChangeKind.Removed);
        var members = map.ChangedNodes.Count();

        var chips = new List<Element>();
        foreach (var entry in entries)
        {
            var chip = Border(TextBlock(entry).FontFamily("Cascadia Mono, Consolas").FontSize(12).Foreground(Theme.AccentText))
                .Background(Theme.SubtleFill).CornerRadius(10).Padding(8, 2);

            // A chip whose entry point is drawn is the way to it: it selects the card, which lights its flow and scrolls it into view.
            var card = layout?.Nodes.FirstOrDefault(n => n.Node.Current.Entry?.Label == entry);
            chips.Add(card is null
                ? (Element)chip.WithKey("entry-" + entry)
                : Button(chip, () => select(FlowCanvas.NodePrefix + card.Node.Key)).SubtleButton().Padding(0).BorderThickness(0).MinWidth(0).MinHeight(0)
                    .AutomationName("Show " + entry + " in the map").ToolTip("Show in the map").WithKey("entry-" + entry));
        }

        if (entries.Length == 0) chips.Add(Kit.Muted("No HTTP endpoint or message consumer reaches the changed code in the analyzed projects."));

        // Two rows: what changed (with the range and coverage on the right), then what it reaches.
        var counts = HStack(8,
            Count(members, members == 1 ? "member changed" : "members changed", Tone.Warning),
            Kit.Muted("·").VerticalAlignment(VerticalAlignment.Center),
            Count(added, added == 1 ? "call added" : "calls added", Tone.Success),
            Kit.Muted("·").VerticalAlignment(VerticalAlignment.Center),
            Count(removed, "removed", Tone.Danger));
        var changes = Grid(
            [GridSize.Auto, GridSize.Star()], [GridSize.Auto],
            counts.Grid(column: 0),
            Kit.Muted(RangeText(map.Range) + " · " + CoverageText(map.Coverage)).TextTrimming(TextTrimming.CharacterEllipsis)
                .HorizontalAlignment(HorizontalAlignment.Right).VerticalAlignment(VerticalAlignment.Center).Margin(24, 0, 0, 0).Grid(column: 1));
        var reaches = FlexRow(new Element[] { Label("Reaches").VerticalAlignment(VerticalAlignment.Center).Margin(0, 0, 6, 0) }.Concat(chips).ToArray())
            with { ColumnGap = 6, RowGap = 4, Wrap = FlexWrap.Wrap };

        return Card(VStack(12, changes, reaches));
    }

    /// <summary>A count in the colour of what it counts, its words quiet; grey when it is zero.</summary>
    private static Element Count(int value, string words, Tone tone) =>
        HStack(4,
            TextBlock(value.ToString(System.Globalization.CultureInfo.InvariantCulture)).FontSize(13).SemiBold()
                .Foreground(value > 0 ? Kit.Fg(tone) : Theme.SecondaryText),
            TextBlock(words).FontSize(13).Foreground(Theme.SecondaryText));

    /// <summary>A small sentence-case label for a group in this page.</summary>
    private static TextBlockElement Label(string text) =>
        TextBlock(text).FontSize(12).SemiBold().Foreground(Theme.SecondaryText);

    private static string RangeText(ChangeRange range) =>
        (range.Kind == ChangeRangeKind.MergeBase ? "Merge base " : "Since ") + range.BaseSha[..7] + " → head " + range.HeadSha[..7];

    private static string CoverageText(AnalysisCoverage coverage)
    {
        var parts = new List<string>
        {
            coverage.Projects.Count + (coverage.Projects.Count == 1 ? " project" : " projects"),
            coverage.FilesAnalyzed + " files analyzed",
        };
        if (coverage.UnresolvedCallSites > 0) parts.Add(coverage.UnresolvedCallSites + " call sites not resolved");
        if (coverage.FilesWithoutAnalyzer.Count > 0)
            parts.Add(coverage.FilesWithoutAnalyzer.Count + (coverage.FilesWithoutAnalyzer.Count == 1 ? " changed file not analyzed" : " changed files not analyzed"));
        return string.Join(" · ", parts);
    }

    private static Element Details(
        ChangeMapResult result, FlowLayout layout, MapView view, string? selected, Action<string> select,
        IReadOnlySet<string> viewed, IReadOnlyList<string> order, Action<string, bool> setViewed)
    {
        var tests = view.Tests;
        if (selected is not null && selected.StartsWith(FlowCanvas.EdgePrefix, StringComparison.Ordinal)
            && int.TryParse(selected[FlowCanvas.EdgePrefix.Length..], out var index) && index >= 0 && index < layout.Edges.Count)
            return EdgeDetails(result, layout, layout.Edges[index].Edge, select);

        if (selected is not null && selected.StartsWith(FlowCanvas.NodePrefix, StringComparison.Ordinal)
            && layout.Nodes.Select(n => n.Node).Concat(view.Loose.SelectMany(g => g.Nodes)).FirstOrDefault(n => n.Key == selected[FlowCanvas.NodePrefix.Length..]) is { } node)
        {
            return node.Key == ChangeMapFocus.TestsKey
                ? TestsDetails(layout, node, tests, select)
                : NodeDetails(result, layout, node, view.Signals.GetValueOrDefault(node.Key), layout.Nodes.FirstOrDefault(n => n.Node.Key == node.Key)?.HiddenCallers ?? 0, select,
                    order.Contains(node.Key) ? viewed.Contains(node.Key) : null, on => setViewed(node.Key, on));
        }

        return Card(FlexColumn(
            TextBlock("Reading the map").FontSize(14).SemiBold(),
            Kit.Muted("Entry points are on the left; each column is one call further in, and each separate flow has its own rows. "
                    + "A call through an interface goes straight to the implementation (\"via\"). Select a card or a dot on a line to see the code. "
                    + "The arrows above the map (or . and ,) walk the changes in reading order.")
                .TextWrapping(TextWrapping.Wrap),
            Legend("+", Tone.Success, "A call the pull request adds"),
            Legend("−", Tone.Danger, "A call the pull request removes (dashed)"),
            Legend("◇", Tone.Neutral, "An interface member and its implementation (dotted)"),
            Legend("•", Tone.Neutral, "A call that did not change")) with { RowGap = 8 });
    }

    private static Element Legend(string symbol, Tone tone, string text) =>
        FlexRow(
            FlowCanvas.Tint(Border(TextBlock(symbol).FontSize(12).SemiBold().Foreground(GitHubStyle.Fg(tone)).HorizontalAlignment(HorizontalAlignment.Center))
                .Size(20, 20).CornerRadius(10).BorderBrush(Theme.CardStroke).BorderThickness(1), tone),
            Kit.Muted(text).TextWrapping(TextWrapping.Wrap).VerticalAlignment(VerticalAlignment.Center)) with { ColumnGap = 8 };

    private static Element EdgeDetails(ChangeMapResult result, FlowLayout layout, FlowEdge edge, Action<string> select)
    {
        var from = layout.Nodes.First(n => n.Node.Key == edge.FromKey).Node;
        var to = layout.Nodes.First(n => n.Node.Key == edge.ToKey).Node;
        var tone = FlowCanvas.ToneOf(edge.Change);
        var state = edge.Change switch
        {
            ChangeKind.Added => "New call",
            ChangeKind.Removed => "Removed call",
            _ => edge.Kind == ReferenceKind.ImplementedBy ? "Implementation" : "Unchanged call",
        };
        var how = edge.Kind == ReferenceKind.ImplementedBy
            ? from.Current.DisplayName + " is implemented by " + to.Current.DisplayName + "."
            : edge.Dispatch switch
            {
                Dispatch.Interface => "Through the interface: the target is the declared member; the implementation is chosen at run time.",
                Dispatch.Virtual => "A virtual call: an override may run instead.",
                _ => "A direct call.",
            };

        var rows = new List<Element>
        {
            Kit.Pill(state, tone),
            FlexColumn(
                NodeLink(from, select),
                Kit.Muted(edge.Kind == ReferenceKind.ImplementedBy ? "implemented by" : "calls"),
                NodeLink(to, select)) with { RowGap = 2 },
            Kit.Muted(how),
        };
        foreach (var site in new[] { edge.BaseSite, edge.HeadSite }.OfType<CodeLocation>())
            rows.Add(Component<SourcePeek, SourcePeekProps>(new SourcePeekProps(result, site, site.Side == Side.Base && edge.Change == ChangeKind.Removed ? Tone.Danger : tone))
                .WithKey("peek-" + site.Side + site.File + site.Line));

        return Card(FlexColumn(rows.ToArray()) with { RowGap = 10 });
    }

    private static Element NodeDetails(
        ChangeMapResult result, FlowLayout layout, FlowNode node, CardSignal? signal, int hiddenCallers, Action<string> select,
        bool? viewed, Action<bool> setViewed)
    {
        var d = node.Current;
        var tone = FlowCanvas.ToneOf(node);
        var meta = string.Join(" · ", new[] { d.ShortContainer, FlowCanvas.ProjectName(d.Project), d.Kind.ToString().ToLowerInvariant() }.Where(s => s.Length > 0));
        var change = node.Change switch
        {
            ChangeKind.Added => "Added",
            ChangeKind.Removed => "Removed",
            ChangeKind.Modified => node.SignatureChanged ? "Signature changed" : "Body changed",
            _ => null,
        };
        var rows = new List<Element>
        {
            FlexColumn(
                TextBlock(d.Name).FontSize(16).SemiBold().TextWrapping(TextWrapping.Wrap),
                FlexRow(
                    Kit.Muted(meta).TextWrapping(TextWrapping.Wrap),
                    change is null ? null : TextBlock(change).FontSize(12).SemiBold().Foreground(Kit.Fg(tone)),
                    FlowCanvas.DiffSize(node)) with { ColumnGap = 8, Wrap = FlexWrap.Wrap })
                with { RowGap = 2 },
        };
        if (node.Via is { } via)
            rows.Add(Kit.Muted("Implements " + via.DisplayName + ". Calls through the interface are drawn to this card.").TextWrapping(TextWrapping.Wrap));

        // The count comes from the callers that were walked, so "none" is a finding about the map, not a proof.
        if (signal is { Tests: > 0 })
            rows.Add(Kit.Muted(signal.Tests == 1 ? "1 test reaches this member." : signal.Tests + " tests reach this member."));
        else if (signal is { NoTestFound: true })
            rows.Add(TextBlock("No test found that reaches this member, in the callers that were analyzed.").FontSize(12).Foreground(Kit.Fg(Tone.Warning)).TextWrapping(TextWrapping.Wrap));
        if (hiddenCallers > 0)
            rows.Add(Kit.Muted("+" + hiddenCallers + (hiddenCallers == 1 ? " caller is not drawn." : " callers are not drawn.")));
        if (d.Entry is { } entry)
            rows.Add(TextBlock(entry.Label).FontFamily("Cascadia Mono, Consolas").FontSize(12).Foreground(Theme.AccentText).TextWrapping(TextWrapping.Wrap));

        if (node.SignatureChanged && node.Base is not null && node.Head is not null)
        {
            rows.Add(Signature("Before", node.Base.Signature, Tone.Danger));
            rows.Add(Signature("After", node.Head.Signature, Tone.Success));
        }
        else
        {
            rows.Add(Signature(null, d.Signature, Tone.Neutral));
        }

        var edges = layout.Edges.Select((e, i) => (e.Edge, Index: i)).ToArray();
        rows.Add(CallList("Called by", edges.Where(p => p.Edge.ToKey == node.Key).Select(p => (p.Edge, p.Index, p.Edge.FromKey)), layout, select));
        rows.Add(CallList("Calls", edges.Where(p => p.Edge.FromKey == node.Key).Select(p => (p.Edge, p.Index, p.Edge.ToKey)), layout, select));

        // A changed member shows what changed inside it; an unchanged one is context, so where it is declared is enough.
        if (node.Change == ChangeKind.Unchanged)
        {
            var location = node.Head is { } head ? new CodeLocation(Side.Head, head.File, head.Span.Start) : new CodeLocation(Side.Base, node.Base!.File, node.Base.Span.Start);
            rows.Add(Component<SourcePeek, SourcePeekProps>(new SourcePeekProps(result, location, tone)).WithKey("peek-node-" + node.Key));
        }
        else
        {
            rows.Add(Component<MemberDiffView, MemberDiffProps>(new MemberDiffProps(result, node)).WithKey("diff-node-" + node.Key));
        }

        if (viewed is { } seen)
        {
            rows.Add(Button(seen ? "Viewed" : "Mark as viewed", () => setViewed(!seen)).SubtleButton().HorizontalAlignment(HorizontalAlignment.Left)
                .AutomationName(seen ? "Viewed. Select to unmark." : "Mark as viewed").Margin(0, 4, 0, 0));
        }

        return Card(FlexColumn(rows.ToArray()) with { RowGap = 8 });
    }

    /// <summary>
    /// The calls on one side of a card: the member's name first, its class after it in grey, and the diff stripe on the left when the call
    /// was added or removed. Each row opens that call.
    /// </summary>
    private static Element? CallList(string title, IEnumerable<(FlowEdge Edge, int Index, string OtherKey)> calls, FlowLayout layout, Action<string> select)
    {
        var list = calls.ToArray();
        if (list.Length == 0) return null;
        var rows = new List<Element> { Label(title + " (" + list.Length + ")").Margin(0, 8, 0, 2) };
        foreach (var (edge, index, otherKey) in list)
        {
            var other = layout.Nodes.First(n => n.Node.Key == otherKey).Node.Current;
            var isTests = otherKey == ChangeMapFocus.TestsKey;
            var state = edge.Change switch { ChangeKind.Added => "new", ChangeKind.Removed => "removed", _ => null };
            var stripe = state is null ? Border(TextBlock("")) : Border(TextBlock("")).Background(Kit.Fg(FlowCanvas.ToneOf(edge.Change))).CornerRadius(1.5);
            var name = TextBlock(other.Name).FontSize(12).SemiBold().TextTrimming(TextTrimming.CharacterEllipsis).MaxWidth(220);
            if (edge.Change == ChangeKind.Removed) name = name.TextDecorations(Windows.UI.Text.TextDecorations.Strikethrough);
            var row = Grid(
                [GridSize.Px(3), GridSize.Auto, GridSize.Star()], [GridSize.Auto],
                stripe.Margin(0, 2, 0, 2).Grid(column: 0),
                name.Margin(8, 0, 0, 0).Grid(column: 1),
                Kit.Muted(isTests ? "" : other.ShortContainer).TextTrimming(TextTrimming.CharacterEllipsis).Margin(6, 0, 0, 0).Grid(column: 2));
            var label = (state is null ? "" : state + " call: ") + (isTests ? other.Name : other.DisplayName);
            rows.Add(Button(row, () => select(FlowCanvas.EdgePrefix + index))
                .SubtleButton().Padding(4, 4).HorizontalAlignment(HorizontalAlignment.Stretch).HorizontalContentAlignment(HorizontalAlignment.Stretch)
                .AutomationName(label).ToolTip(isTests ? other.Name : other.DisplayName).WithKey("call-" + index));
        }

        return FlexColumn(rows.ToArray()) with { RowGap = 0 };
    }

    private static Element TestsDetails(FlowLayout layout, FlowNode node, IReadOnlyList<FlowNode> tests, Action<string> select)
    {
        var rows = new List<Element>
        {
            TextBlock(node.Current.Name).FontSize(16).SemiBold(),
            Kit.Muted("Folded into one card so they do not crowd the entry points. The lines show the members they call.").TextWrapping(TextWrapping.Wrap),
        };
        var edges = layout.Edges.Select((e, i) => (e.Edge, Index: i)).Where(p => p.Edge.FromKey == node.Key).Select(p => (p.Edge, p.Index, p.Edge.ToKey));
        rows.Add(CallList("Calls", edges, layout, select));

        rows.Add(Label("Tests (" + tests.Count + ")").Margin(0, 8, 0, 2));
        foreach (var test in tests.OrderBy(t => t.Current.Container, StringComparer.Ordinal).ThenBy(t => t.Current.Name, StringComparer.Ordinal))
        {
            var word = FlowCanvas.ChangeWord(test);
            rows.Add(Grid(
                    [GridSize.Star(), GridSize.Auto], [GridSize.Auto],
                    FlexColumn(
                        TextBlock(test.Current.Name).FontSize(12).TextTrimming(TextTrimming.CharacterEllipsis),
                        Kit.Muted(test.Current.ShortContainer).TextTrimming(TextTrimming.CharacterEllipsis)).Grid(column: 0),
                    (word is null ? (Element)TextBlock("") : TextBlock(word).FontSize(12).SemiBold().Foreground(Kit.Fg(FlowCanvas.ToneOf(test))).Margin(8, 0, 0, 0))
                        .Grid(column: 1))
                .ToolTip(test.Current.DisplayName).Margin(4, 2).WithKey("test-" + test.Key));
        }

        return Card(FlexColumn(rows.ToArray()) with { RowGap = 4 });
    }

    private static Element NodeLink(FlowNode node, Action<string> select) =>
        Button(TextBlock(node.Current.DisplayName).FontSize(13).SemiBold().TextTrimming(TextTrimming.CharacterEllipsis), () => select(FlowCanvas.NodePrefix + node.Key))
            .SubtleButton().HorizontalAlignment(HorizontalAlignment.Stretch).HorizontalContentAlignment(HorizontalAlignment.Left)
            .AutomationName(node.Current.DisplayName);

    private static Element Signature(string? label, string signature, Tone tone)
    {
        var text = TextBlock(signature).FontFamily("Cascadia Mono, Consolas").FontSize(12).TextWrapping(TextWrapping.Wrap);
        return label is null
            ? Border(text).Background(Theme.SubtleFill).CornerRadius(6).Padding(8, 6)
            : Border(FlexColumn(Kit.Muted(label), text) with { RowGap = 2 }).Background(GitHubStyle.Bg(tone)).CornerRadius(6).Padding(8, 6);
    }
}
