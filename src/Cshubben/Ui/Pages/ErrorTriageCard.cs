using Cshubben.Core.Features.Errors;
using Cshubben.Core.Logic;
using Cshubben.Services;
using Cshubben.Ui.Assist;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Layout;
using Microsoft.UI.Xaml;
using static Microsoft.UI.Reactor.Factories;

namespace Cshubben.Ui.Pages;

sealed record ErrorTriageCardProps(TriageRecord Record, string? Repo, bool Demo);

/// <summary>
/// Claude's automatic first look at a spiking application: the headline, the likely cause, the deployment it suspects and one next step.
/// "Was it right?" saves the answer next to the triage; those answers are the set of known cases that later triage is judged against.
/// A pointer, not a diagnosis: the analysis below goes deeper.
/// </summary>
sealed class ErrorTriageCard : Component<ErrorTriageCardProps>
{
    public static Element Build(ErrorTriageCardProps props) =>
        Component<ErrorTriageCard, ErrorTriageCardProps>(props).WithKey("triage|" + props.Record.Key);

    public override Element Render()
    {
        var record = Props.Record;
        var triage = record.Triage;
        var (verdict, setVerdict) = UseState(record.Verdict);
        var (error, setError) = UseState("", true);

        void Rate(TriageVerdict value)
        {
            // The demo record is not on disk; rating it only changes the card.
            if (!Props.Demo)
            {
                try
                {
                    ErrorTriageService.Store.Rate(record.Key, value);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    setError("Could not save the answer: " + ex.Message);
                    return;
                }
            }

            setError("");
            setVerdict(value);
        }

        var tone = triage.Confidence switch
        {
            TriageConfidence.High => Tone.Success,
            TriageConfidence.Medium => Tone.Warning,
            _ => Tone.Neutral,
        };

        var commitUrl = triage.Deploy is null ? null : ErrorLinks.CommitUrl(Props.Repo, triage.Deploy);
        var score = Props.Demo ? (Right: 0, Wrong: 0) : ErrorTriageService.Store.Score();
        var rated = score.Right + score.Wrong;

        return Border(VStack(8,
                FlexRow(
                    Kit.Muted("✦ CLAUDE'S FIRST LOOK").VAlign(VerticalAlignment.Center),
                    Kit.Pill(ErrorTriageText.Confidence(triage.Confidence), tone))
                    with { Wrap = FlexWrap.Wrap, ColumnGap = 8, RowGap = 4 },
                BodyStrong(triage.Headline).TextWrapping(),
                TextBlock(triage.Cause).FontSize(13).TextWrapping(),
                triage.Deploy is null ? null : Kit.Muted("Suspected deployment: " + (triage.Deploy.Length > 7 ? triage.Deploy[..7] : triage.Deploy)).TextWrapping(),
                triage.NextStep.Length == 0 ? null : TextBlock("Next: " + triage.NextStep).FontSize(13).SemiBold().TextWrapping(),
                Kit.Muted("Made " + triage.At.ToLocalTime().ToString("HH:mm")
                        + (triage.Model.Length > 0 ? " · " + triage.Model : "")
                        + " · a first look from the spike data, not a full analysis")
                    .TextWrapping(),
                FlexRow(
                    verdict == TriageVerdict.Unrated ? Kit.Muted("Was it right?").VAlign(VerticalAlignment.Center) : Kit.Muted(verdict == TriageVerdict.Right ? "Saved: right." : "Saved: wrong.").VAlign(VerticalAlignment.Center),
                    Button("Right", () => Rate(TriageVerdict.Right)).SubtleButton().IsEnabled(verdict != TriageVerdict.Right).AutomationName("This first look was right"),
                    Button("Wrong", () => Rate(TriageVerdict.Wrong)).SubtleButton().IsEnabled(verdict != TriageVerdict.Wrong).AutomationName("This first look was wrong"),
                    commitUrl is null ? null : Button("Open deploy on GitHub", () => ExternalActions.OpenUrl(commitUrl)).SubtleButton().AutomationName("Open the suspected deployment on GitHub"))
                    with { Wrap = FlexWrap.Wrap, ColumnGap = 4, RowGap = 4 },
                rated > 0 ? Kit.Muted(score.Right + " right and " + score.Wrong + " wrong so far").TextWrapping() : null,
                error.Length > 0 ? Kit.Muted(error).TextWrapping() : null))
            .Background(Theme.SubtleFill).CornerRadius(6).Padding(12, 10);
    }
}
