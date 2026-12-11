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
/// diff marks a line. New calls are green, removed calls red and dashed, the rest thin and grey. Selecting a card or a call lights up its
/// calls and fades the rest. Pure function of the layout and the selection.
/// </summary>
static class FlowCanvas
{
    public const string NodePrefix = "n:";
    public const string EdgePrefix = "e:";

    public static Element Build(FlowLayout layout, string? selected, Action<string> select)
    {
        var focus = Focus(layout, selected);
        var children = new List<Element>();
        for (var i = 0; i < layout.Edges.Count; i++)
            children.AddRange(Edge(layout.Edges[i], selected == EdgePrefix + i, focus is null || focus.Value.Edges.Contains(i)));
        foreach (var node in layout.Nodes)
            children.Add(Node(node, selected == NodePrefix + node.Node.Key, focus is null || focus.Value.Nodes.Contains(node.Node.Key), select));
        for (var i = 0; i < layout.Edges.Count; i++)
        {
            // Dots only where there is something to look at: changed calls, and every call of the selection.
            var edge = layout.Edges[i].Edge;
            if (edge.Change != ChangeKind.Unchanged || (focus is not null && focus.Value.Edges.Contains(i)))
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

    /// <summary>The cards and calls around the selection, or null when nothing is selected.</summary>
    private static (HashSet<string> Nodes, HashSet<int> Edges)? Focus(FlowLayout layout, string? selected)
    {
        if (selected is null) return null;
        var nodes = new HashSet<string>(StringComparer.Ordinal);
        var edges = new HashSet<int>();
        if (selected.StartsWith(NodePrefix, StringComparison.Ordinal))
        {
            var key = selected[NodePrefix.Length..];
            nodes.Add(key);
            for (var i = 0; i < layout.Edges.Count; i++)
            {
                var e = layout.Edges[i].Edge;
                if (e.FromKey != key && e.ToKey != key) continue;
                edges.Add(i);
                nodes.Add(e.FromKey);
                nodes.Add(e.ToKey);
            }
        }
        else if (selected.StartsWith(EdgePrefix, StringComparison.Ordinal) && int.TryParse(selected[EdgePrefix.Length..], out var index)
                 && index >= 0 && index < layout.Edges.Count)
        {
            edges.Add(index);
            nodes.Add(layout.Edges[index].Edge.FromKey);
            nodes.Add(layout.Edges[index].Edge.ToKey);
        }
        else
        {
            return null;
        }

        return (nodes, edges);
    }

    private static IEnumerable<Element> Edge(PlacedEdge placed, bool selected, bool lit)
    {
        var edge = placed.Edge;
        var changed = edge.Change != ChangeKind.Unchanged;
        var thickness = changed ? 2.0 : 1.0;
        if (selected) thickness += 1;
        var opacity = !lit ? 0.18 : changed ? 1 : 0.5;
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

    private static Element Node(PlacedNode placed, bool selected, bool lit, Action<string> select)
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
        var where = isTests ? "Call the members on the right" : project.Length == 0 ? d.ShortContainer : d.ShortContainer + " · " + project;

        var name = TextBlock(d.Name).FontSize(14).SemiBold().TextTrimming(TextTrimming.CharacterEllipsis);
        if (node.Change == ChangeKind.Removed) name = name.TextDecorations(TextDecorations.Strikethrough);

        Element detail = d.Entry is { } entry
            ? TextBlock(entry.Label).FontFamily("Cascadia Mono, Consolas").FontSize(12).Foreground(Theme.AccentText).TextTrimming(TextTrimming.CharacterEllipsis)
            : placed.HiddenCallers > 0
                ? Kit.Muted("+" + placed.HiddenCallers + (placed.HiddenCallers == 1 ? " caller not drawn" : " callers not drawn"))
                : TextBlock("");

        var body = FlexColumn(
            Grid(
                [GridSize.Auto, GridSize.Star()], [GridSize.Auto],
                Kit.Glyph(glyph, 13).Foreground(Theme.SecondaryText).VerticalAlignment(VerticalAlignment.Center).Margin(0, 0, 8, 0),
                name.Grid(column: 1)),
            Kit.Muted(where).TextTrimming(TextTrimming.CharacterEllipsis),
            Grid(
                [GridSize.Star(), GridSize.Auto], [GridSize.Auto],
                detail.Grid(column: 0),
                (word is null ? (Element)TextBlock("") : TextBlock(word).FontSize(12).SemiBold().Foreground(Kit.Fg(tone)).Margin(8, 0, 0, 0)).Grid(column: 1)))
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
                    Border(body).Padding(12, 8, 12, 8).Grid(column: 1)))
            .Size(placed.Width, placed.Height)
            .CornerRadius(8)
            .Background(Theme.CardBackground)
            .BorderBrush(selected ? Theme.Accent : Theme.CardStroke)
            .BorderThickness(inset)
            .Opacity(lit ? 1 : 0.6);

        var label = (isTests ? d.Name : d.DisplayName) + (word is null ? "" : ", " + word) + (d.Entry is { } e ? ", " + e.Label : "");
        return Button(card, () => select(NodePrefix + node.Key)).SubtleButton().Padding(0).BorderThickness(0)
            .MinWidth(0).MinHeight(0).Size(placed.Width, placed.Height)
            .ToolTip(isTests ? d.Name : d.DisplayName).AutomationName(label)
            .Canvas(placed.X, placed.Y)
            .WithKey("node-" + node.Key);
    }
}
