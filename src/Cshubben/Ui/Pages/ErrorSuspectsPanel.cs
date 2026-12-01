using Cshubben.Core.Features.Errors;
using Cshubben.Core.Logic;
using Cshubben.Core.Features.Settings;
using Cshubben.Services;
using Cshubben.Ui.Assist;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Layout;
using Microsoft.UI.Xaml;
using static Microsoft.UI.Reactor.Factories;

namespace Cshubben.Ui.Pages;

/// <param name="At">When the error started (see <see cref="SuspectCommits.When"/>).</param>
sealed record ErrorSuspectsProps(AppServices Services, ErrorsSettings Errors, string App, ErrorGroup Group, DateTimeOffset At, IReadOnlyList<DeployedVersion> Deploys, bool Demo);

/// <summary>
/// "Suspect changes": the commits of the deployment an error came with that touch its stack trace, best first, each with why and links to
/// the pull request and the commit. Read when the error is opened; hidden when there is nothing to compare (no repository, no deployment).
/// </summary>
sealed class ErrorSuspectsPanel : Component<ErrorSuspectsProps>
{
    public override Element Render()
    {
        var p = Props;
        var resource = UseResource<SuspectReport?>(
            async _ => await ErrorLoop.SuspectsAsync(p.Services, p.Errors, p.App, p.Group, p.At, p.Deploys, p.Demo),
            new object[] { p.App, p.Group.Key, p.At, p.Deploys.Count });

        var label = TextBlock("Suspect changes").FontSize(12).SemiBold().Foreground(Theme.SecondaryText);
        if (Parts.IsLoading(resource)) return FlexColumn(label, Parts.Busy("Looking for the change that caused it…")) with { RowGap = 4 };
        if (Parts.Peek(resource) is not { } report) return Empty();

        var repo = RepoBindings.RepoForNamespace(p.Errors, p.Group.Method) ?? RepoBindings.RepoFor(p.Errors, p.App);
        var range = report.To is not { } to
            ? "the default branch's last " + (int)SuspectCommits.HistoryReach.TotalDays + " days before the error (no deployment found)"
            : report.From is { } from
                ? "deploy " + Short(to.Sha) + " · " + report.CommitsInRange + (report.CommitsInRange == 1 ? " commit" : " commits") + " since " + Short(from.Sha)
                : "deployed commit " + Short(to.Sha);

        if (report.Suspects.Count == 0)
        {
            return FlexColumn(label, Kit.Muted("No commit in " + range + " changed a file of the stack trace, so the cause is probably elsewhere (data, configuration or another service).").TextWrapping())
                with { RowGap = 4 };
        }

        var rows = report.Suspects.Select((s, i) =>
        {
            var c = s.Commit;
            var pr = ErrorLinks.PullUrl(repo, c.PullRequest);
            var commit = ErrorLinks.CommitUrl(repo, c.Sha);
            var title = (c.PullRequest is { } n ? "#" + n + " " : "") + (c.Message.Length > 0 ? c.Message : Short(c.Sha));
            return VStack(2,
                TextBlock(title).FontSize(13).SemiBold().TextWrapping().Foreground(i == 0 ? Kit.Fg(Tone.Warning) : Theme.PrimaryText),
                Kit.Muted(Short(c.Sha) + (c.Author.Length > 0 ? " · " + c.Author : "") + (c.At is { } at ? " · " + ErrorsText.Ago(at, DateTimeOffset.UtcNow) : "")),
                Kit.Muted(string.Join("; ", s.Reasons)).TextWrapping(),
                FlexRow(
                    pr is null ? null : Button("Open pull request", () => ExternalActions.OpenUrl(pr)).SubtleButton().AutomationName("Open pull request " + c.PullRequest + " on GitHub"),
                    commit is null ? null : Button("Open commit", () => ExternalActions.OpenUrl(commit)).SubtleButton().AutomationName("Open commit " + Short(c.Sha) + " on GitHub"))
                    with { Wrap = FlexWrap.Wrap, ColumnGap = 8, RowGap = 4 }).WithKey(c.Sha);
        }).ToArray();

        return FlexColumn(
            label,
            Kit.Muted("Commits in " + range + " that touch the stack trace, most likely first.").TextWrapping(),
            VStack(10, rows)) with { RowGap = 6 };
    }

    private static string Short(string sha) => sha.Length > 7 ? sha[..7] : sha;
}
