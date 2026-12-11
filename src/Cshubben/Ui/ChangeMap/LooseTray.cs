using Cshubben.Core.Features.ChangeMap;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Layout;
using Microsoft.UI.Xaml;
using static Microsoft.UI.Reactor.Factories;

namespace Cshubben.Ui.ChangeMaps;

/// <summary>
/// The changed members no drawn call touches, as a compact list under the drawing: one block per type, one row per member. They are part of
/// the change but not of a flow, so they are listed where they can be read at a glance instead of filling the entry column with cards.
/// Pure function of the groups and the selection.
/// </summary>
static class LooseTray
{
    public static Element Build(IReadOnlyList<LooseGroup> groups, IReadOnlySet<string> viewed, string? selected, Action<string> select)
    {
        var count = groups.Sum(g => g.Members.Count == 0 ? 1 : g.Members.Count);
        var header = FlexRow(
            TextBlock("Not connected (" + count + ")").FontSize(12).SemiBold().Foreground(Theme.SecondaryText),
            Kit.Muted("Changed members with no call drawn to or from them").TextTrimming(TextTrimming.CharacterEllipsis)) with { ColumnGap = 8 };
        var blocks = FlexRow(groups.Select(g => Group(g, viewed, selected, select)).ToArray()) with { ColumnGap = 12, RowGap = 12, Wrap = FlexWrap.Wrap };

        return Border(FlexColumn(header, ScrollView(blocks).MaxHeight(184)) with { RowGap = 8 })
            .Background(Theme.LayerFill).CornerRadius(8).BorderBrush(Theme.CardStroke).BorderThickness(1).Padding(12, 8, 12, 8);
    }

    private static Element Group(LooseGroup group, IReadOnlySet<string> viewed, string? selected, Action<string> select)
    {
        var project = FlowCanvas.ProjectName(group.Project);
        var rows = new List<Element>
        {
            group.Type is { } type
                ? Row(type, group.Title, strong: true, viewed.Contains(type.Key), selected, select)
                : TextBlock(group.Title).FontSize(12).SemiBold().TextTrimming(TextTrimming.CharacterEllipsis).Margin(15, 4, 4, 4)
                    .ToolTip(project.Length == 0 ? group.Key : group.Key + " · " + project),
        };
        foreach (var member in group.Members) rows.Add(Row(member, member.Current.Name, strong: false, viewed.Contains(member.Key), selected, select));
        return (FlexColumn(rows.ToArray()) with { RowGap = 0 }).Width(248).WithKey("loose-" + group.Key);
    }

    /// <summary>One member (or the type itself): the diff stripe, the name, and how many lines it changes. Opens it in the side panel.</summary>
    private static Element Row(FlowNode node, string text, bool strong, bool viewed, string? selected, Action<string> select)
    {
        var word = FlowCanvas.ChangeWord(node);
        var stripe = word is null ? Border(TextBlock("")) : Border(TextBlock("")).Background(Kit.Fg(FlowCanvas.ToneOf(node))).CornerRadius(1.5);
        var name = TextBlock(text).FontSize(12).TextTrimming(TextTrimming.CharacterEllipsis);
        if (strong) name = name.SemiBold();
        if (node.Change == ChangeKind.Removed) name = name.TextDecorations(Windows.UI.Text.TextDecorations.Strikethrough);
        if (selected == FlowCanvas.NodePrefix + node.Key) name = name.Foreground(Theme.AccentText);
        var row = Grid(
            [GridSize.Px(3), GridSize.Star(), GridSize.Auto, GridSize.Auto], [GridSize.Auto],
            stripe.Margin(0, 2, 0, 2).Grid(column: 0),
            name.Margin(8, 0, 0, 0).Grid(column: 1),
            (viewed ? (Element)FlowCanvas.ViewedMark().VerticalAlignment(VerticalAlignment.Center).Margin(8, 0, 0, 0) : TextBlock("")).Grid(column: 2),
            (FlowCanvas.DiffSize(node) ?? TextBlock("")).Margin(8, 0, 0, 0).Grid(column: 3));
        var label = node.Current.DisplayName + (word is null ? "" : ", " + word) + (viewed ? ", viewed" : "");
        return Button(row, () => select(FlowCanvas.NodePrefix + node.Key))
            .SubtleButton().Padding(4, 4).HorizontalAlignment(HorizontalAlignment.Stretch).HorizontalContentAlignment(HorizontalAlignment.Stretch)
            .AutomationName(label).ToolTip(label).WithKey("loose-row-" + node.Key);
    }
}
