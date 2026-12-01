using System.Collections.Concurrent;
using Cshubben.Core.Features.Errors;
using Cshubben.Core.Logic;
using Cshubben.Core.Features.Linear;
using Cshubben.Services;
using Cshubben.Ui.Assist;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Layout;
using Microsoft.UI.Xaml;
using static Microsoft.UI.Reactor.Factories;

namespace Cshubben.Ui.Pages;

/// <param name="Draft">The issue to create. Its description is already redacted.</param>
/// <param name="Key">Identifies the error group, so the state resets when another one is shown.</param>
/// <param name="Known">The issue already made for this error, found through its marker; null when there is none.</param>
/// <param name="App">The application, so its cached issues are read again after one is made.</param>
sealed record ErrorIssueProps(ErrorIssueDraft Draft, string Key, KnownIssue? Known = null, string App = "");

/// <summary>
/// "Create Linear issue" for one error group: pick a team, create, then link to the new issue. Nothing is fetched from Linear
/// until the person opens it. Hidden entirely when Linear is not connected.
/// </summary>
sealed class ErrorIssueButton : Component<ErrorIssueProps>
{
    /// <summary>
    /// Issues made from the Errors page in this session, by error group. Without it the card forgets it made an issue when it is
    /// collapsed and opened again, and a second click would make a duplicate.
    /// </summary>
    private static readonly ConcurrentDictionary<string, LinearIssue> Made = new(StringComparer.Ordinal);

    public override Element Render()
    {
        var linear = IntegrationServices.Linear;

        // Hooks first and always: whether Linear is connected can change while the page is open, and the number of hooks must not.
        var (open, setOpen) = UseState(false);
        var (team, setTeam) = UseState(0);
        var (busy, setBusy) = UseState(false, true);
        var (created, setCreated) = UseState<LinearIssue?>(Made.TryGetValue(Props.Key, out var earlier) ? earlier : null, true);
        var (error, setError) = UseState("", true);

        var teamsResource = UseResource<IReadOnlyList<LinearTeam>>(
            async ct => open && linear.IsConnected ? await linear.GetTeamsAsync(ct) : Array.Empty<LinearTeam>(),
            new object[] { Props.Key, open, linear.IsConnected });
        var teams = Parts.Peek(teamsResource) ?? Array.Empty<LinearTeam>();
        var teamsError = Parts.ErrorOf(teamsResource);

        if (!linear.IsConnected && created is null) return Empty();

        async Task Create()
        {
            if (teams.Count == 0) return;
            setBusy(true);
            setError("");
            try
            {
                var chosen = teams[Math.Clamp(team, 0, teams.Count - 1)];
                var made = await linear.CreateIssueAsync(chosen.Id, Props.Draft.Title, Props.Draft.Description, Props.Draft.Priority, CancellationToken.None);
                Made[Props.Key] = made;
                if (Props.App.Length > 0) ErrorLoop.ForgetIssues(Props.App);
                setCreated(made);
                setOpen(false);
            }
            catch (Exception ex)
            {
                setError(ex.Message);
            }

            setBusy(false);
        }

        if (created is not null)
        {
            return FlexRow(
                Kit.Muted("Created " + created.Identifier + "."),
                Button("Open in Linear", () => ExternalActions.OpenUrl(created.Url)).SubtleButton()
                    .AutomationName("Open " + created.Identifier + " in Linear"))
                with { Wrap = FlexWrap.Wrap, ColumnGap = 8, RowGap = 4 };
        }

        // Already tracked: link to the open issue instead of offering a duplicate. A closed one is shown, and a new issue can be made.
        if (Props.Known is { Done: false } known)
        {
            return FlexRow(
                Kit.Muted("Tracked in " + ErrorIssueMarker.Label(known) + "."),
                Button("Open in Linear", () => ExternalActions.OpenUrl(known.Url)).SubtleButton().AutomationName("Open " + known.Identifier + " in Linear"))
                with { Wrap = FlexWrap.Wrap, ColumnGap = 8, RowGap = 4 };
        }

        if (!open)
        {
            var create = Button("Create Linear issue", () => setOpen(true)).SubtleButton().AutomationName("Create a Linear issue for this error");
            return Props.Known is { } closed
                ? FlexRow(
                    TextBlock(closed.Identifier + " was closed (" + closed.State + "), but the error is still happening.").FontSize(12).Foreground(Kit.Fg(Tone.Warning)).TextWrapping(),
                    Button("Open " + closed.Identifier, () => ExternalActions.OpenUrl(closed.Url)).SubtleButton().AutomationName("Open " + closed.Identifier + " in Linear"),
                    create) with { Wrap = FlexWrap.Wrap, ColumnGap = 8, RowGap = 4 }
                : create;
        }

        var names = teams.Select(t => t.Key + " · " + t.Name).ToArray();
        return VStack(6,
            FlexRow(
                names.Length > 0
                    ? ComboBox(names, Math.Clamp(team, 0, names.Length - 1), setTeam).MinWidth(180)
                    : Kit.Muted(Parts.IsLoading(teamsResource) ? "Loading teams…" : teamsError is null ? "No teams found." : "Could not load the teams."),
                Button("Create issue", () => _ = Create()).AccentButton().IsEnabled(!busy && names.Length > 0),
                Button("Cancel", () => setOpen(false)).SubtleButton().IsEnabled(!busy))
                with { Wrap = FlexWrap.Wrap, ColumnGap = 8, RowGap = 4 },
            error.Length > 0 ? Kit.Muted(error).TextWrapping() : teamsError is not null ? Kit.Muted(teamsError).TextWrapping() : null);
    }
}
