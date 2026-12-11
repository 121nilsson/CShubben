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
        var (selected, setSelected) = UseState<string?>(null, true);
        var (tick, setTick) = UseState(0, true);
        var (showAll, setShowAll) = UseState(false, true);
        var (windowWidth, _) = UseWindowSize();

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
            content = Body(result, showAll, Toggle, selected, key => setSelected(key == selected ? null : key), windowWidth);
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

    private static Element Body(ChangeMapResult result, bool showAll, Action<bool> setShowAll, string? selected, Action<string> select, double windowWidth)
    {
        var full = result.Map;
        if (full.Nodes.Count == 0)
            return FlexColumn(Summary(full), Kit.EmptyNote("No C# declarations changed in this pull request.")) with { RowGap = 12 };

        // By default only what the change touches and the paths from entry points down to it; tests and unchanged context are counted, not drawn.
        var focused = ChangeMapFocus.Focus(full);
        var map = showAll ? full : focused.Map;
        var layout = GraphLayout.Layout(map);
        var drawing = Border(FlowCanvas.Build(layout, selected, select)).Padding(8)
            .HorizontalAlignment(HorizontalAlignment.Left).VerticalAlignment(VerticalAlignment.Top);
        var canvas = Border(ScrollView(drawing)
                .ContentOrientation(ScrollingContentOrientation.Both)
                .ZoomMode(ScrollingZoomMode.Enabled).ZoomRange(0.4, 2.0)
                .HorizontalScrollMode(ScrollingScrollMode.Auto).VerticalScrollMode(ScrollingScrollMode.Auto)
                .OnMount(FlowPanning.Attach))
            .Background(Theme.LayerFill).CornerRadius(8).BorderBrush(Theme.CardStroke).BorderThickness(1);
        var details = ScrollView(Details(result, layout, selected, select));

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
            Summary(full).Grid(row: 0),
            Toolbar(full, focused, showAll, setShowAll).Margin(0, 12, 0, 0).Grid(row: 1),
            board.Margin(0, 8, 0, 0).Grid(row: 2));
    }

    private static Element Toolbar(ChangeMap full, FocusedMap focused, bool showAll, Action<bool> setShowAll)
    {
        var shown = showAll ? full.Nodes.Count : focused.Map.Nodes.Count;
        var hidden = new List<string>();
        if (!showAll && focused.HiddenTests > 0) hidden.Add(focused.HiddenTests + (focused.HiddenTests == 1 ? " test" : " tests"));
        if (!showAll && focused.HiddenContext > 0) hidden.Add(focused.HiddenContext + " unchanged");
        var text = "Showing " + shown + " of " + full.Nodes.Count + " members" + (hidden.Count > 0 ? " · hidden: " + string.Join(", ", hidden) : "")
            + " · drag or middle-click to pan, Ctrl+wheel to zoom";
        var toggle = focused.Hidden == 0 ? (Element)TextBlock("") :
            ToggleSwitch(showAll, setShowAll, "Show everything", "Show everything", "Show tests and unchanged context");
        return Grid(
            columns: [GridSize.Star(), GridSize.Auto],
            rows: [GridSize.Auto],
            Kit.Muted(text).TextTrimming(TextTrimming.CharacterEllipsis).VerticalAlignment(VerticalAlignment.Center).Grid(column: 0),
            toggle.Margin(12, 0, 0, 0).Grid(column: 1));
    }

    private static Element Summary(ChangeMap map)
    {
        var entries = map.AffectedEntries.Select(n => n.Current.Entry!.Label).Distinct().ToArray();
        var added = map.Edges.Count(e => e.Change == ChangeKind.Added);
        var removed = map.Edges.Count(e => e.Change == ChangeKind.Removed);
        var members = map.ChangedNodes.Count();

        var chips = new List<Element>();
        foreach (var entry in entries) chips.Add(Border(TextBlock(entry).FontFamily("Cascadia Mono, Consolas").FontSize(12).Foreground(Theme.AccentText))
            .Background(Theme.SubtleFill).CornerRadius(10).Padding(8, 2).WithKey("entry-" + entry));
        if (entries.Length == 0) chips.Add(Kit.Muted("No HTTP endpoint or message consumer reaches the changed code in the analyzed projects."));

        var counts = FlexRow(
            Kit.Pill(members + (members == 1 ? " member changed" : " members changed"), members > 0 ? Tone.Warning : Tone.Neutral),
            Kit.Pill(added + (added == 1 ? " new call" : " new calls"), added > 0 ? Tone.Success : Tone.Neutral),
            Kit.Pill(removed + (removed == 1 ? " removed call" : " removed calls"), removed > 0 ? Tone.Danger : Tone.Neutral)) with { ColumnGap = 6, Wrap = FlexWrap.Wrap, RowGap = 4 };

        return Card(FlexColumn(
            FlexRow(Kit.SectionLabel("Reaches"), FlexRow(chips.ToArray()) with { ColumnGap = 6, RowGap = 4, Wrap = FlexWrap.Wrap }) with { ColumnGap = 10, Wrap = FlexWrap.Wrap, RowGap = 4 },
            counts,
            Kit.Muted(RangeText(map.Range) + " · " + CoverageText(map.Coverage))) with { RowGap = 8 });
    }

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

    private static Element Details(ChangeMapResult result, FlowLayout layout, string? selected, Action<string> select)
    {
        if (selected is not null && selected.StartsWith(FlowCanvas.EdgePrefix, StringComparison.Ordinal)
            && int.TryParse(selected[FlowCanvas.EdgePrefix.Length..], out var index) && index >= 0 && index < layout.Edges.Count)
            return EdgeDetails(result, layout, layout.Edges[index].Edge, select);

        if (selected is not null && selected.StartsWith(FlowCanvas.NodePrefix, StringComparison.Ordinal)
            && layout.Nodes.FirstOrDefault(n => n.Node.Key == selected[FlowCanvas.NodePrefix.Length..]) is { } node)
            return NodeDetails(result, layout, node.Node, select);

        return Card(FlexColumn(
            TextBlock("Reading the map").FontSize(14).SemiBold(),
            Kit.Muted("Entry points are on the left; each column is one call further in. Select a card or a dot on a line to see the code."),
            Legend("+", Tone.Success, "A call the pull request adds"),
            Legend("−", Tone.Danger, "A call the pull request removes (dashed)"),
            Legend("◇", Tone.Neutral, "An interface member and its implementation (dotted)"),
            Legend("•", Tone.Neutral, "A call that did not change")) with { RowGap = 8 });
    }

    private static Element Legend(string symbol, Tone tone, string text) =>
        FlexRow(
            FlowCanvas.Tint(Border(TextBlock(symbol).FontSize(12).SemiBold().Foreground(GitHubStyle.Fg(tone)).HorizontalAlignment(HorizontalAlignment.Center))
                .Size(20, 20).CornerRadius(10).BorderBrush(Theme.CardStroke).BorderThickness(1), tone),
            Kit.Muted(text).VerticalAlignment(VerticalAlignment.Center)) with { ColumnGap = 8 };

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

    private static Element NodeDetails(ChangeMapResult result, FlowLayout layout, FlowNode node, Action<string> select)
    {
        var d = node.Current;
        var tone = node.SignatureChanged ? Tone.Danger : FlowCanvas.ToneOf(node.Change);
        var rows = new List<Element>
        {
            TextBlock(d.DisplayName).FontSize(15).SemiBold().TextWrapping(TextWrapping.Wrap),
            Kit.Muted(string.Join(" · ", new[] { d.Kind.ToString().ToLowerInvariant(), FlowCanvas.ProjectName(d.Project) }.Where(s => s.Length > 0))),
        };
        if (d.Entry is { } entry) rows.Add(Kit.Pill(entry.Label, Tone.Accent));
        if (node.Change != ChangeKind.Unchanged)
            rows.Add(Kit.Pill(node.Change switch
            {
                ChangeKind.Added => "Added by this pull request",
                ChangeKind.Removed => "Removed by this pull request",
                _ => node.SignatureChanged ? "Signature changed" : "Body changed",
            }, tone));

        if (node.SignatureChanged && node.Base is not null && node.Head is not null)
        {
            rows.Add(Signature("Before", node.Base.Signature, Tone.Danger));
            rows.Add(Signature("After", node.Head.Signature, Tone.Success));
        }
        else
        {
            rows.Add(Signature(null, d.Signature, Tone.Neutral));
        }

        var outgoing = layout.Edges.Select((e, i) => (e.Edge, i)).Where(p => p.Edge.FromKey == node.Key || p.Edge.ToKey == node.Key).ToArray();
        if (outgoing.Length > 0)
        {
            rows.Add(Kit.SectionLabel("Calls"));
            foreach (var (edge, i) in outgoing)
            {
                var other = layout.Nodes.First(n => n.Node.Key == (edge.FromKey == node.Key ? edge.ToKey : edge.FromKey)).Node.Current;
                var arrow = edge.FromKey == node.Key ? "→ " : "← ";
                var text = arrow + other.DisplayName + edge.Change switch { ChangeKind.Added => "  (new)", ChangeKind.Removed => "  (removed)", _ => "" };
                rows.Add(Button(TextBlock(text).FontSize(12).Foreground(Kit.Fg(FlowCanvas.ToneOf(edge.Change))).TextTrimming(TextTrimming.CharacterEllipsis),
                        () => select(FlowCanvas.EdgePrefix + i))
                    .SubtleButton().HorizontalAlignment(HorizontalAlignment.Stretch).HorizontalContentAlignment(HorizontalAlignment.Left)
                    .AutomationName(text.Trim()).WithKey("link-" + i));
            }
        }

        var location = node.Head is { } head ? new CodeLocation(Side.Head, head.File, head.Span.Start) : new CodeLocation(Side.Base, node.Base!.File, node.Base.Span.Start);
        rows.Add(Component<SourcePeek, SourcePeekProps>(new SourcePeekProps(result, location, tone)).WithKey("peek-node-" + node.Key));
        return Card(FlexColumn(rows.ToArray()) with { RowGap = 8 });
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
