using Cshubben.Core.Features.ChangeMap;
using Cshubben.Core.Logic;
using Cshubben.Services;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Hooks;
using Microsoft.UI.Reactor.Layout;
using Microsoft.UI.Xaml;
using static Microsoft.UI.Reactor.Factories;

namespace Cshubben.Ui.ChangeMaps;

sealed record SourcePeekProps(ChangeMapResult Result, CodeLocation Location, Tone Tone);

/// <summary>
/// The lines around a call site or declaration, read from the pinned commit of the side it is on ("Base 4e1c2a9" or "Head 9f8e7d6"),
/// with the line itself marked in the colour of the change.
/// </summary>
sealed class SourcePeek : Component<SourcePeekProps>
{
    private const string Mono = "Cascadia Mono, Consolas, Courier New";

    public override Element Render()
    {
        var (result, location, tone) = Props;
        var resource = UseResource<IReadOnlyList<SourceLine>>(
            ct => ChangeMapLoader.PeekAsync(result, location, ct),
            new object[] { result.Map.Range.HeadSha, location.Side, location.File, location.Line });

        var sha = location.Side == Side.Base ? result.Map.Range.BaseSha : result.Map.Range.HeadSha;
        var header = FlexRow(
            Kit.Pill(location.Side == Side.Base ? "Base " + sha[..7] : "Head " + sha[..7], location.Side == Side.Base ? Tone.Neutral : Tone.Accent),
            Kit.Muted(location.File + ":" + location.Line).TextTrimming(TextTrimming.CharacterEllipsis).VerticalAlignment(VerticalAlignment.Center)) with { ColumnGap = 8 };

        Element body = resource switch
        {
            AsyncValue<IReadOnlyList<SourceLine>>.Data { Value.Count: > 0 } data => Lines(data.Value, tone),
            AsyncValue<IReadOnlyList<SourceLine>>.Data => Kit.Muted("The source of this file is not available here."),
            AsyncValue<IReadOnlyList<SourceLine>>.Error error => Kit.Muted("Could not read the file: " + error.Exception.Message),
            _ => Kit.Muted("Reading the file…"),
        };

        return FlexColumn(header, body) with { RowGap = 6 };
    }

    private static Element Lines(IReadOnlyList<SourceLine> lines, Tone tone)
    {
        var rows = lines.Select(line =>
        {
            var row = Grid(
                new[] { GridSize.Px(36), GridSize.Star() }, new[] { GridSize.Auto },
                TextBlock(line.Number.ToString(System.Globalization.CultureInfo.InvariantCulture)).FontFamily(Mono).FontSize(12)
                    .Foreground(Theme.TertiaryText).HorizontalAlignment(HorizontalAlignment.Right).Margin(0, 0, 10, 0),
                TextBlock(line.Text.Length == 0 ? " " : line.Text).FontFamily(Mono).FontSize(12)
                    .TextTrimming(TextTrimming.CharacterEllipsis).Grid(column: 1));
            return (line.IsTarget ? Border(row).Background(GitHubStyle.Bg(tone)).CornerRadius(4) : Border(row))
                .Padding(0, 1).WithKey("line-" + line.Number);
        }).ToArray();

        return Border(FlexColumn(rows)).Background(Theme.SubtleFill).CornerRadius(6).Padding(4, 6);
    }
}
