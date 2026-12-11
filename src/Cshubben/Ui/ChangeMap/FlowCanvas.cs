using Cshubben.Core.Features.ChangeMap;
using Cshubben.Core.Logic;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Layout;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using static Microsoft.UI.Reactor.Factories;

namespace Cshubben.Ui.ChangeMaps;

/// <summary>
/// Draws a laid-out flow: node cards on a canvas, calls as curves (new calls green, removed calls red and dashed, the rest quiet), and a
/// small dot on each call that opens its source line. Pure function of the layout and the selection.
/// </summary>
static class FlowCanvas
{
    public const string NodePrefix = "n:";
    public const string EdgePrefix = "e:";

    public static Element Build(FlowLayout layout, string? selected, Action<string> select)
    {
        var children = new List<Element>();
        for (var i = 0; i < layout.Edges.Count; i++) children.AddRange(Edge(layout.Edges[i], selected == EdgePrefix + i));
        foreach (var node in layout.Nodes) children.Add(Node(node, selected == NodePrefix + node.Node.Key, select));
        for (var i = 0; i < layout.Edges.Count; i++) children.Add(CallDot(layout, i, selected == EdgePrefix + i, select));
        return Canvas(children.ToArray()).Size(layout.Width, layout.Height);
    }

    public static Tone ToneOf(ChangeKind change) => change switch
    {
        ChangeKind.Added => Tone.Success,
        ChangeKind.Removed => Tone.Danger,
        ChangeKind.Modified => Tone.Warning,
        _ => Tone.Neutral,
    };

    /// <summary>The quiet card colour for neutral, the git tint for the rest.</summary>
    public static T Tint<T>(T element, Tone tone) where T : Element =>
        tone == Tone.Neutral ? element.Background(Theme.CardBackground) : element.Background(GitHubStyle.Bg(tone));

    public static string ProjectName(string project) =>
        project == ProjectScope.RootProject ? "" : Path.GetFileNameWithoutExtension(project);

    private static IEnumerable<Element> Edge(PlacedEdge placed, bool selected)
    {
        var edge = placed.Edge;
        var tone = ToneOf(edge.Change);
        var changed = edge.Change != ChangeKind.Unchanged;
        var thickness = (changed ? 2.25 : 1.25) + (selected ? 1.5 : 0);
        var brush = GitHubStyle.Fg(tone);
        var curve = Path2D().Stroke(brush).StrokeThickness(thickness).StrokeEndLineCap(PenLineCap.Round).StrokeStartLineCap(PenLineCap.Round)
            .Opacity(changed || selected ? 1 : 0.55)
            .Set(p => p.Data = FlowGeometry.From(placed.Curve, filled: false));
        if (edge.Change == ChangeKind.Removed) curve = curve.StrokeDashArray(new[] { 3.0, 2.5 });
        else if (edge.Kind == ReferenceKind.ImplementedBy) curve = curve.StrokeDashArray(new[] { 0.5, 2.5 }).StrokeDashCap(PenLineCap.Round);
        yield return curve;
        yield return Path2D().Fill(brush).Opacity(changed || selected ? 1 : 0.55).Set(p => p.Data = FlowGeometry.From(placed.Arrow, filled: true));
    }

    private static Element CallDot(FlowLayout layout, int index, bool selected, Action<string> select)
    {
        var placed = layout.Edges[index];
        var edge = placed.Edge;
        var from = layout.Nodes.First(n => n.Node.Key == edge.FromKey).Node.Current;
        var to = layout.Nodes.First(n => n.Node.Key == edge.ToKey).Node.Current;
        var (symbol, tone) = edge.Change switch
        {
            ChangeKind.Added => ("+", Tone.Success),
            ChangeKind.Removed => ("−", Tone.Danger),
            _ => (edge.Kind == ReferenceKind.ImplementedBy ? "◇" : "•", Tone.Neutral),
        };
        var size = edge.Change == ChangeKind.Unchanged ? 18.0 : 22.0;
        var verb = edge.Kind == ReferenceKind.ImplementedBy ? " is implemented by " : " calls ";
        var state = edge.Change switch { ChangeKind.Added => "New call: ", ChangeKind.Removed => "Removed call: ", _ => "" };
        var label = state + from.DisplayName + verb + to.DisplayName;

        var face = Border(TextBlock(symbol).FontSize(edge.Change == ChangeKind.Unchanged ? 11 : 14).SemiBold()
                .Foreground(GitHubStyle.Fg(tone)).HorizontalAlignment(HorizontalAlignment.Center).VerticalAlignment(VerticalAlignment.Center))
            .Size(size, size).CornerRadius(size / 2)
            .BorderBrush(selected ? Theme.Accent : Theme.CardStroke).BorderThickness(selected ? 2 : 1);
        return Button(Tint(face, tone), () => select(EdgePrefix + index)).SubtleButton().Padding(0)
            .ToolTip(label).AutomationName(label)
            .Canvas(placed.Middle.X - size / 2, placed.Middle.Y - size / 2)
            .WithKey("dot-" + index);
    }

    private static Element Node(PlacedNode placed, bool selected, Action<string> select)
    {
        var node = placed.Node;
        var d = node.Current;
        var tone = node.SignatureChanged ? Tone.Danger : ToneOf(node.Change);
        var pill = node.Change switch
        {
            ChangeKind.Added => "New",
            ChangeKind.Removed => "Removed",
            ChangeKind.Modified when node.SignatureChanged => "Signature",
            ChangeKind.Modified => "Changed",
            _ => null,
        };
        var glyph = d.Entry?.Kind switch
        {
            EntryKind.HttpEndpoint => "",
            EntryKind.MessageConsumer => "",
            _ => d.Kind is DeclarationKind.Constructor ? "" : "",
        };
        var project = ProjectName(d.Project);
        var where = project.Length == 0 ? d.ShortContainer : d.ShortContainer + " · " + project;
        Element third = d.Entry is { } entry
            ? TextBlock(entry.Label).FontFamily("Cascadia Mono, Consolas").FontSize(12).Foreground(Theme.AccentText).TextTrimming(TextTrimming.CharacterEllipsis)
            : placed.HiddenCallers > 0
                ? Kit.Muted("+" + placed.HiddenCallers + " more callers not drawn")
                : Kit.Muted(Path.GetFileName(d.File) + ":" + d.Span.Start);

        var title = Grid(
            new[] { GridSize.Auto, GridSize.Star(), GridSize.Auto }, new[] { GridSize.Auto },
            Kit.Glyph(glyph, 13).Foreground(Theme.SecondaryText).VerticalAlignment(VerticalAlignment.Center).Margin(0, 0, 6, 0),
            TextBlock(d.Name).FontSize(14).SemiBold().TextTrimming(TextTrimming.CharacterEllipsis).Grid(column: 1),
            (pill is null ? (Element)TextBlock("") : Kit.Pill(pill, tone)).Grid(column: 2));

        var card = Border(
                FlexColumn(
                    title,
                    Kit.Muted(where).TextTrimming(TextTrimming.CharacterEllipsis),
                    third) with { RowGap = 2 })
            .Size(placed.Width, placed.Height)
            .Padding(12, 9)
            .CornerRadius(8)
            .Background(node.Change == ChangeKind.Unchanged ? Theme.CardBackground : Kit.Bg(tone))
            .BorderBrush(selected ? Theme.Accent : node.Change == ChangeKind.Unchanged ? Theme.CardStroke : Kit.Fg(tone))
            .BorderThickness(selected ? 2 : node.Change == ChangeKind.Unchanged ? 1 : 1.5)
            .Opacity(node.Change == ChangeKind.Removed ? 0.8 : 1);

        var label = d.DisplayName + (pill is null ? "" : ", " + pill) + (d.Entry is { } e ? ", " + e.Label : "");
        return Button(card, () => select(NodePrefix + node.Key)).SubtleButton().Padding(0)
            .AutomationName(label)
            .Canvas(placed.X, placed.Y)
            .WithKey("node-" + node.Key);
    }
}
