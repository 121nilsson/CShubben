using Cshubben.Core.Features.ChangeMap;
using Cshubben.Core.Logic;
using Cshubben.Services;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Hooks;
using Microsoft.UI.Reactor.Layout;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using static Microsoft.UI.Reactor.Factories;

namespace Cshubben.Ui.ChangeMaps;

sealed record MemberDiffProps(ChangeMapResult Result, FlowNode Node);

/// <summary>
/// What the pull request changes inside the selected member: its lines on the base against its lines on the head, read from the two pinned
/// commits, with only the changed lines and a little around them. This is what a reviewer came to the card for; the declaration alone
/// (which is all an interface member has) says nothing about the change.
/// </summary>
sealed class MemberDiffView : Component<MemberDiffProps>
{
    private const string Mono = "Cascadia Mono, Consolas, Courier New";

    public override Element Render()
    {
        var (result, node) = Props;
        var resource = UseResource<IReadOnlyList<MemberDiffLine>>(
            ct => ChangeMapLoader.MemberDiffAsync(result, node, ct),
            new object[] { result.Map.Range.BaseSha, result.Map.Range.HeadSha, node.Key });

        var d = node.Current;
        var range = result.Map.Range;
        var sides = node.Base is null ? "Head " + range.HeadSha[..7]
            : node.Head is null ? "Base " + range.BaseSha[..7]
            : range.BaseSha[..7] + " → " + range.HeadSha[..7];
        var header = FlexRow(
            Kit.Pill(sides, node.Head is null ? Tone.Neutral : Tone.Accent),
            Kit.Muted(d.File + ":" + d.Span.Start).TextTrimming(TextTrimming.CharacterEllipsis).VerticalAlignment(VerticalAlignment.Center)) with { ColumnGap = 8 };

        Element body = resource switch
        {
            AsyncValue<IReadOnlyList<MemberDiffLine>>.Data { Value.Count: > 0 } data => Lines(data.Value),
            AsyncValue<IReadOnlyList<MemberDiffLine>>.Data => Kit.Muted("The source of this file is not available here."),
            AsyncValue<IReadOnlyList<MemberDiffLine>>.Error error => Kit.Muted("Could not read the file: " + error.Exception.Message),
            _ => Kit.Muted("Reading the file…"),
        };

        return FlexColumn(header, body) with { RowGap = 6 };
    }

    private static Element Lines(IReadOnlyList<MemberDiffLine> lines)
    {
        // Same look as the source peek: the diff stripe and tint on changed lines; long lines scroll sideways instead of being cut off.
        var rows = lines.Select((line, index) =>
        {
            if (line.Kind == DiffLineKind.Gap)
            {
                return Border(Kit.Muted(line.Number == 1 ? "⋯ 1 unchanged line" : "⋯ " + line.Number + " unchanged lines").Margin(55, 0, 12, 0))
                    .Padding(0, 3).WithKey("gap-" + index);
            }

            var tone = line.Kind switch { DiffLineKind.Added => Tone.Success, DiffLineKind.Removed => Tone.Danger, _ => Tone.Neutral };
            var stripe = tone == Tone.Neutral ? Border(TextBlock("")) : Border(TextBlock("")).Background(Kit.Fg(tone));
            var mark = line.Kind switch { DiffLineKind.Added => "+", DiffLineKind.Removed => "−", _ => " " };
            var row = Grid(
                new[] { GridSize.Px(3), GridSize.Px(40), GridSize.Px(12), GridSize.Auto }, new[] { GridSize.Auto },
                stripe.Grid(column: 0),
                TextBlock(line.Number.ToString(System.Globalization.CultureInfo.InvariantCulture)).FontFamily(Mono).FontSize(12)
                    .Foreground(Theme.TertiaryText).HorizontalAlignment(HorizontalAlignment.Right).Margin(0, 0, 8, 0).Grid(column: 1),
                TextBlock(mark).FontFamily(Mono).FontSize(12).Foreground(Theme.SecondaryText).Grid(column: 2),
                TextBlock(line.Text.Length == 0 ? " " : line.Text).FontFamily(Mono).FontSize(12).Margin(0, 0, 12, 0).Grid(column: 3));
            return (tone == Tone.Neutral ? Border(row) : Border(row).Background(GitHubStyle.Bg(tone)))
                .Padding(0, 1).WithKey("line-" + index);
        }).ToArray();

        return Border(ScrollView(Border(FlexColumn(rows)).Padding(0, 6))
                .ContentOrientation(ScrollingContentOrientation.Horizontal)
                .HorizontalScrollMode(ScrollingScrollMode.Auto).VerticalScrollMode(ScrollingScrollMode.Disabled))
            .Background(Theme.SubtleFill).CornerRadius(8);
    }
}
