using Cshubben.Core.Features.ChangeMap;
using Cshubben.Core.Logic;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Layout;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI.Text;
using static Microsoft.UI.Reactor.Factories;

namespace Cshubben.Ui.ChangeMaps;

/// <summary>
/// Draws a laid-out flow. Cards stay on the plain card surface; a change shows as a stripe in the diff colour on the left edge, the way a
/// diff marks a line. New calls are green, removed calls red and dashed, the rest thin and grey. Selecting a card or a call lights up the
/// route through it, from the entry points to what it reaches, and fades the other calls; the other cards only step back a little, so they
/// stay readable. Pure function of the layout and the selection.
/// </summary>
static class FlowCanvas
{
    public const string NodePrefix = "n:";
    public const string EdgePrefix = "e:";

    /// <summary>The check on a card or a row the reader has marked as viewed.</summary>
    public static TextBlockElement ViewedMark() => Kit.Glyph("\uE73E", 12).Foreground(Theme.SecondaryText);

    public static Element Build(
        FlowLayout layout, IReadOnlyDictionary<string, CardSignal> signals, IReadOnlySet<string> viewed, string? selected, Action<string> select)
    {
        var focus = Focus(layout, selected);
        var children = new List<Element>();
        for (var i = 0; i < layout.Edges.Count; i++)
            children.AddRange(Edge(layout.Edges[i], selected == EdgePrefix + i, focus is null || focus.Edges.Contains(i), focus is not null));
        foreach (var node in layout.Nodes)
            children.Add(Node(node, signals.GetValueOrDefault(node.Node.Key), viewed.Contains(node.Node.Key), selected == NodePrefix + node.Node.Key, focus is null || focus.Nodes.Contains(node.Node.Key), select));
        for (var i = 0; i < layout.Edges.Count; i++)
        {
            // Dots only where there is something to look at: changed calls, and the calls that touch the selection itself.
            var edge = layout.Edges[i].Edge;
            if (edge.Change != ChangeKind.Unchanged || (focus is not null && focus.Direct.Contains(i)))
                children.Add(CallDot(layout, i, selected == EdgePrefix + i, select));
        }

        return Canvas(children.ToArray()).Size(layout.Width, layout.Height);
    }

    public static Tone ToneOf(ChangeKind change) => change switch
    {
        ChangeKind.Added => Tone.Success,
        ChangeKind.Removed => Tone.Danger,
        ChangeKind.Modified => Tone.Warning,
        _ => Tone.Neutral,
    };

    public static Tone ToneOf(FlowNode node) => node.SignatureChanged ? Tone.Danger : ToneOf(node.Change);

    /// <summary>What the card says about its change, or null when it did not change.</summary>
    public static string? ChangeWord(FlowNode node) => node.Change switch
    {
        ChangeKind.Added => "New",
        ChangeKind.Removed => "Removed",
        ChangeKind.Modified when node.SignatureChanged => "Signature",
        ChangeKind.Modified => "Changed",
        _ => null,
    };

    /// <summary>The quiet card colour for neutral, the git tint for the rest.</summary>
    public static T Tint<T>(T element, Tone tone) where T : Element =>
        tone == Tone.Neutral ? element.Background(Theme.CardBackground) : element.Background(GitHubStyle.Bg(tone));

    public static string ProjectName(string project) =>
        project == ProjectScope.RootProject ? "" : Path.GetFileNameWithoutExtension(project);

    /// <summary>The route through the selection (see <see cref="FlowTrace"/>), or null when nothing on the canvas is selected.</summary>
    private static TracedPath? Focus(FlowLayout layout, string? selected)
    {
        if (selected is null) return null;
        var edges = layout.Edges.Select(e => e.Edge).ToArray();
        if (selected.StartsWith(NodePrefix, StringComparison.Ordinal))
        {
            // A member picked from the list under the drawing is not on the canvas: nothing to light up, so nothing fades.
            var key = selected[NodePrefix.Length..];
            return layout.Nodes.Any(n => n.Node.Key == key) ? FlowTrace.Node(edges, key) : null;
        }

        return selected.StartsWith(EdgePrefix, StringComparison.Ordinal) && int.TryParse(selected[EdgePrefix.Length..], out var index)
            && index >= 0 && index < edges.Length
            ? FlowTrace.Edge(edges, index)
            : null;
    }

    private static IEnumerable<Element> Edge(PlacedEdge placed, bool selected, bool lit, bool tracing)
    {
        var edge = placed.Edge;
        var changed = edge.Change != ChangeKind.Unchanged;
        var thickness = changed ? 2.0 : 1.0;
        if (selected) thickness += 1;

        // An unchanged call is quiet until it is part of the traced route; then it has to carry the eye along it.
        if (tracing && lit && !changed) thickness = 1.5;
        var opacity = !lit ? 0.18 : changed || tracing ? 1 : 0.5;
        var brush = GitHubStyle.Fg(ToneOf(edge.Change));
        var curve = Path2D().Stroke(brush).StrokeThickness(thickness).StrokeEndLineCap(PenLineCap.Round).StrokeStartLineCap(PenLineCap.Round)
            .Opacity(opacity)
            .Set(p => p.Data = FlowGeometry.From(placed.Curve, filled: false));
        if (edge.Change == ChangeKind.Removed) curve = curve.StrokeDashArray(new[] { 3.0, 2.5 });
        else if (edge.Kind == ReferenceKind.ImplementedBy) curve = curve.StrokeDashArray(new[] { 0.5, 3.0 }).StrokeDashCap(PenLineCap.Round);
        yield return curve;
        yield return Path2D().Fill(brush).Opacity(opacity).Set(p => p.Data = FlowGeometry.From(placed.Arrow, filled: true));
    }

    private static Element CallDot(FlowLayout layout, int index, bool selected, Action<string> select)
    {
        var placed = layout.Edges[index];
        var edge = placed.Edge;
        var from = layout.Nodes.First(n => n.Node.Key == edge.FromKey).Node.Current;
        var to = layout.Nodes.First(n => n.Node.Key == edge.ToKey).Node.Current;
        var tone = ToneOf(edge.Change);
        var size = edge.Change == ChangeKind.Unchanged ? 16.0 : 20.0;
        var verb = edge.Kind == ReferenceKind.ImplementedBy ? " is implemented by " : " calls ";
        var state = edge.Change switch { ChangeKind.Added => "New call: ", ChangeKind.Removed => "Removed call: ", _ => "" };
        var label = state + from.DisplayName + verb + to.DisplayName;

        // Icon-font glyphs and plain shapes sit in the middle of their box; a "+" in a text font sits on the baseline, off centre.
        Element mark = edge.Change switch
        {
            ChangeKind.Added => Kit.Glyph("", 10).Foreground(GitHubStyle.Fg(tone)),
            ChangeKind.Removed => Kit.Glyph("", 10).Foreground(GitHubStyle.Fg(tone)),
            _ when edge.Kind == ReferenceKind.ImplementedBy => Border(TextBlock("")).Size(6, 6).CornerRadius(3).BorderBrush(Theme.SecondaryText).BorderThickness(1),
            _ => Border(TextBlock("")).Size(4, 4).CornerRadius(2).Background(Theme.SecondaryText),
        };
        var face = Border(mark.HorizontalAlignment(HorizontalAlignment.Center).VerticalAlignment(VerticalAlignment.Center))
            .Size(size, size).CornerRadius(size / 2)
            .BorderBrush(selected ? Theme.Accent : Theme.CardStroke).BorderThickness(selected ? 2 : 1);
        return Button(Tint(face, tone), () => select(EdgePrefix + index)).SubtleButton().Padding(0).BorderThickness(0)
            .MinWidth(0).MinHeight(0).Size(size, size)
            .ToolTip(label).AutomationName(label)
            .Canvas(placed.Middle.X - size / 2, placed.Middle.Y - size / 2)
            .WithKey("dot-" + index);
    }

    /// <summary>The lines a change adds and removes inside a member, in the diff colours; nothing when it has none.</summary>
    public static Element? DiffSize(FlowNode node)
    {
        var parts = new List<Element>();
        if (node.AddedLines > 0) parts.Add(TextBlock("+" + node.AddedLines).FontSize(12).Foreground(Kit.Fg(Tone.Success)));
        if (node.RemovedLines > 0) parts.Add(TextBlock("\u2212" + node.RemovedLines).FontSize(12).Foreground(Kit.Fg(Tone.Danger)));
        return parts.Count == 0 ? null : HStack(4, parts.ToArray());
    }

    /// <summary>What a card says about tests: a quiet count, or a warning when a changed member has none. Null when there is nothing to say.</summary>
    public static Element? TestNote(CardSignal? signal)
    {
        if (signal is null) return null;
        if (signal.Tests > 0) return Kit.Muted(signal.Tests == 1 ? "1 test" : signal.Tests + " tests");
        return signal.NoTestFound ? TextBlock("No test found").FontSize(12).Foreground(Kit.Fg(Tone.Warning)) : null;
    }

    private static Element Node(PlacedNode placed, CardSignal? signal, bool viewed, bool selected, bool lit, Action<string> select)
    {
        var node = placed.Node;
        var d = node.Current;
        var tone = ToneOf(node);
        var word = ChangeWord(node);
        var isTests = node.Key == ChangeMapFocus.TestsKey;
        var glyph = isTests ? "" : d.Entry?.Kind switch
        {
            EntryKind.HttpEndpoint => "",
            EntryKind.MessageConsumer => "",
            _ => d.Kind is DeclarationKind.Constructor ? "" : "",
        };
        var project = ProjectName(d.Project);
        // The project is in the tooltip and the side panel; on the card it only pushed the type's name out of sight.
        var where = isTests ? "Call the members on the right" : node.Via is { } via ? d.ShortContainer + " · via " + via.ShortContainer : d.ShortContainer;

        var name = TextBlock(d.Name).FontSize(14).SemiBold().TextWrapping().MaxLines(2).TextTrimming(TextTrimming.CharacterEllipsis);
        if (node.Change == ChangeKind.Removed) name = name.TextDecorations(TextDecorations.Strikethrough);

        Element detail = d.Entry is { } entry
            ? TextBlock(entry.Label).FontFamily("Cascadia Mono, Consolas").FontSize(12).Foreground(Theme.AccentText).TextTrimming(TextTrimming.CharacterEllipsis)
            : placed.HiddenCallers > 0
                ? Kit.Muted("+" + placed.HiddenCallers + (placed.HiddenCallers == 1 ? " caller not drawn" : " callers not drawn"))
                : TestNote(signal) ?? TextBlock("");
        var changeParts = new List<Element>();
        if (word is not null) changeParts.Add(TextBlock(word).FontSize(12).SemiBold().Foreground(Kit.Fg(tone)));
        if (DiffSize(node) is { } size) changeParts.Add(size);
        var change = HStack(6, changeParts.ToArray());

        var body = FlexColumn(
            Grid(
                [GridSize.Auto, GridSize.Star(), GridSize.Auto], [GridSize.Auto],
                Kit.Glyph(glyph, 13).Foreground(Theme.SecondaryText).VerticalAlignment(VerticalAlignment.Center).Margin(0, 0, 8, 0),
                name.Grid(column: 1),
                (viewed ? (Element)ViewedMark().VerticalAlignment(VerticalAlignment.Top).Margin(8, 4, 0, 0) : TextBlock("")).Grid(column: 2)),
            Kit.Muted(where).TextTrimming(TextTrimming.CharacterEllipsis),
            Grid(
                [GridSize.Star(), GridSize.Auto], [GridSize.Auto],
                detail.Grid(column: 0),
                change.Margin(8, 0, 0, 0).Grid(column: 1)))
            with { RowGap = 2 };

        // The stripe sits inside the hairline, so its outer corners follow the card's radius minus the border.
        var inset = selected ? 2.0 : 1.0;
        var stripe = word is null
            ? (Element)TextBlock("")
            : Border(TextBlock("")).Background(Kit.Fg(tone)).CornerRadius(8 - inset, 0, 0, 8 - inset);
        var card = Border(
                Grid(
                    [GridSize.Px(3), GridSize.Star()], [GridSize.Star()],
                    stripe.Grid(column: 0),
                    Border(body.VerticalAlignment(VerticalAlignment.Center)).Padding(12, 8, 12, 8).Grid(column: 1)))
            .Size(placed.Width, placed.Height)
            .CornerRadius(8)
            .Background(Theme.CardBackground)
            .BorderBrush(selected ? Theme.Accent : Theme.CardStroke)
            .BorderThickness(inset)
            .Opacity(lit ? 1 : 0.8);

        var label = (isTests ? d.Name : d.DisplayName) + (word is null ? "" : ", " + word) + (d.Entry is { } e ? ", " + e.Label : "") + (viewed ? ", viewed" : "");
        return Button(card, () => select(NodePrefix + node.Key)).SubtleButton().Padding(0).BorderThickness(0)
            .MinWidth(0).MinHeight(0).Size(placed.Width, placed.Height)
            .ToolTip(isTests ? d.Name : project.Length == 0 ? d.DisplayName : d.DisplayName + " · " + project).AutomationName(label)
            .Canvas(placed.X, placed.Y)
            .WithKey("node-" + node.Key);
    }
}
