using System.Globalization;
using Cshubben.Core.Composition;
using Cshubben.Core.Features.Notes;
using Cshubben.Core.Features.Start;
using Cshubben.Core.Logic;
using Cshubben.Core.Model;
using Cshubben.Ui.Assist;
using Cshubben.Ui.Palette;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Layout;
using Microsoft.UI.Xaml;
using Windows.System;
using static Microsoft.UI.Reactor.Factories;

namespace Cshubben.Ui.Pages;

/// <summary>
/// The parts of the start page around the queue: the hero line at the top, the lane of your own pull requests, the quiet health tiles.
/// All plain functions from data to elements; the words and the grouping come from <see cref="StartBrief"/> and <see cref="FlightLane"/>.
/// </summary>
static class StartParts
{
    /// <summary>
    /// The date, one or two sentences on what needs you (made by the app, free), Claude's own headline under it when a briefing has been
    /// written, and on the right the number of things that need you.
    /// </summary>
    public static Element Hero(HubSnapshot snap, IReadOnlyList<NeedItem> queue, NeedsSignals? signals)
    {
        var count = queue.Count;
        var tone = queue.Count == 0 ? Tone.Neutral : queue[0].Tone == Tone.Danger ? Tone.Danger : Tone.Warning;
        var claude = BriefingCard.Cached?.Result.Headline is { Length: > 0 } h ? h : null;

        var words = VStack(6,
            Kit.Muted(StartBrief.DateLine(snap.At.ToLocalTime())),
            TextBlock(StartBrief.Headline(queue, signals)).FontSize(20).TextWrapping().MaxLines(3).TextTrimming(TextTrimming.WordEllipsis),
            claude is null
                ? null
                : HStack(6,
                    TextBlock("✦").Foreground(Theme.AccentText).VAlign(VerticalAlignment.Top),
                    Kit.Muted("Claude: " + claude).TextWrapping().MaxLines(2).TextTrimming(TextTrimming.CharacterEllipsis)));

        var ring = VStack(4,
            Border(TextBlock(count.ToString(CultureInfo.InvariantCulture)).FontSize(22).SemiBold()
                    .Foreground(count > 0 ? Kit.Fg(tone) : Theme.SecondaryText)
                    .HAlign(HorizontalAlignment.Center).VAlign(VerticalAlignment.Center))
                .Width(64).Height(64).CornerRadius(32)
                .WithBorder(count > 0 ? Kit.Fg(tone) : Theme.ControlStroke, 3),
            Kit.Muted(count == 1 ? "needs you" : "need you").HAlign(HorizontalAlignment.Center))
            .AutomationName(count + (count == 1 ? " thing needs you" : " things need you"));

        return Grid(
                columns: [GridSize.Star(), GridSize.Auto],
                rows: [GridSize.Auto],
                words.VAlign(VerticalAlignment.Center).Grid(column: 0),
                ring.Margin(16, 0, 0, 0).VAlign(VerticalAlignment.Top).Grid(column: 1))
            .Margin(0, 0, 0, 16);
    }

    public const int MaxChips = 4;

    /// <summary>
    /// "Your work in flight": five stages side by side, each with its count and a chip per pull request (number, title in the tooltip).
    /// Colour only on the stages that need you: blocked, changes, ready.
    /// </summary>
    public static Element Lane(HubSnapshot snap, string? selectedId, Action<string> onSelect)
    {
        var lane = FlightLane.Build(snap.Authored);
        if (lane.All(c => c.Prs.Count == 0)) return Empty();

        Element Column(FlightColumn col)
        {
            var chips = col.Prs.Take(MaxChips)
                .Select(pr => Button(TextBlock("#" + pr.Number.ToString(CultureInfo.InvariantCulture)).FontSize(12), () => onSelect(pr.Id))
                    .SubtleButton().Padding(6, 2)
                    .Selected(pr.Id == selectedId)
                    .ToolTip(pr.Repo + "#" + pr.Number + " " + pr.Title)
                    .AutomationName(col.Label + ": " + pr.Repo + " number " + pr.Number + ", " + pr.Title)
                    .WithKey(pr.Id))
                .ToList<Element>();
            if (col.Prs.Count > MaxChips)
                chips.Add(Kit.Muted("+" + (col.Prs.Count - MaxChips)).VAlign(VerticalAlignment.Center).Margin(2, 0, 0, 0));

            var n = col.Prs.Count;
            return Border(VStack(4,
                    Kit.Muted(col.Label).TextTrimming(TextTrimming.CharacterEllipsis),
                    TextBlock(n.ToString(CultureInfo.InvariantCulture)).FontSize(20).SemiBold()
                        .Foreground(n > 0 && col.Tone != Tone.Neutral ? Kit.Fg(col.Tone) : n > 0 ? Theme.PrimaryText : Theme.SecondaryText),
                    chips.Count == 0 ? null : FlexRow(chips.ToArray()) with { Wrap = FlexWrap.Wrap, ColumnGap = 2, RowGap = 2 }))
                .Background(Kit.Bg(col.Tone)).CornerRadius(8).Padding(10, 8)
                .WithKey(col.Stage.ToString());
        }

        var columns = lane.Select((col, i) => Column(col).Margin(i == 0 ? 0 : 4, 0, i == lane.Count - 1 ? 0 : 4, 0).Grid(column: i)).ToArray();
        return Card(VStack(10,
            Kit.Heading2("Your work in flight", snap.Authored.Count),
            Grid(
                columns: lane.Select(_ => GridSize.Star()).ToArray(),
                rows: [GridSize.Auto],
                columns)));
    }

    /// <summary>Main, errors and Linear in one quiet row. Grey when fine or not yet known; colour only on trouble.</summary>
    public static Element Health(NeedsSignals? signals, Action<Page>? go)
    {
        Element Tile(HealthTile tile, Page page)
        {
            var content = VStack(2,
                Kit.Muted(tile.Label),
                TextBlock(tile.Value).FontSize(16).SemiBold()
                    .Foreground(tile.Tone == Tone.Neutral ? Theme.SecondaryText : Kit.Fg(tile.Tone))
                    .TextTrimming(TextTrimming.CharacterEllipsis),
                Kit.Muted(tile.Hint).TextTrimming(TextTrimming.CharacterEllipsis).ToolTip(tile.Hint));
            return Button(content, () => go?.Invoke(page))
                .SubtleButton()
                .HAlign(HorizontalAlignment.Stretch).HorizontalContentAlignment(HorizontalAlignment.Left)
                .Background(Kit.Bg(tile.Tone)).CornerRadius(8).Padding(12, 8)
                .AutomationName(tile.Label + ": " + tile.Value + ". " + tile.Hint)
                .Flex(grow: 1, basis: 180)
                .WithKey(tile.Label);
        }

        var tiles = StartBrief.Health(signals);
        Page PageFor(string label) => label switch
        {
            "Errors" => Page.Errors,
            "Linear" => Page.Linear,
            _ => Page.Drift,
        };

        return FlexRow(tiles.Select(t => Tile(t, PageFor(t.Label))).ToArray()) with { Wrap = FlexWrap.Wrap, ColumnGap = 8, RowGap = 8 };
    }
}

sealed record CaptureProps(Action<Page>? Go);

/// <summary>
/// The capture bar at the foot of the start page: type a thought, press Enter (a note) or Save idea, and it is in Notes
/// (<see cref="QuickCapture"/> makes the note). Nothing leaves the machine.
/// </summary>
sealed class CaptureBar : Component<CaptureProps>
{
    public static Element Build(Action<Page>? go) => Component<CaptureBar, CaptureProps>(new CaptureProps(go));

    public override Element Render()
    {
        var (text, setText) = UseState("");
        var (status, setStatus) = UseState("");

        async Task Save(CaptureKind kind)
        {
            var note = QuickCapture.ToNote(text, kind, DateTimeOffset.UtcNow);
            if (note is null)
            {
                setStatus("Type something first.");
                return;
            }

            try
            {
                await NotesPage.Store.SaveAsync(note);
                setText("");
                setStatus(kind == CaptureKind.Idea ? "Idea saved to notes." : "Saved to notes.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                setStatus("Couldn't save the note: " + ex.Message);
            }
        }

        var box = TextBox(text, t => { setText(t); if (status.Length > 0) setStatus(""); },
                placeholderText: "Capture a thought, an idea or a PR to remember. Enter saves a note.")
            .AutomationName("Capture a note")
            .OnPreviewKeyDown((s, e) =>
            {
                if (e.Key == VirtualKey.Enter && !KeyInput.IsDown(VirtualKey.Shift))
                {
                    _ = Save(CaptureKind.Note);
                    e.Handled = true;
                }
            });

        return Card(VStack(6,
            Grid(
                columns: [GridSize.Star(), GridSize.Auto, GridSize.Auto],
                rows: [GridSize.Auto],
                box.VAlign(VerticalAlignment.Center).Grid(column: 0),
                Button("Save note", () => _ = Save(CaptureKind.Note)).Margin(8, 0, 0, 0).VAlign(VerticalAlignment.Center)
                    .AutomationName("Save as a note").Grid(column: 1),
                Button("Save idea", () => _ = Save(CaptureKind.Idea)).Margin(8, 0, 0, 0).VAlign(VerticalAlignment.Center)
                    .AutomationName("Save as an idea").Grid(column: 2)),
            status.Length == 0
                ? null
                : HStack(6,
                    Kit.Muted(status).VAlign(VerticalAlignment.Center),
                    Props.Go is null ? null : Button("Open notes", () => Props.Go(Page.Notes)).SubtleButton().AutomationName("Open the Notes page"))))
            .Padding(12, 10);
    }
}
