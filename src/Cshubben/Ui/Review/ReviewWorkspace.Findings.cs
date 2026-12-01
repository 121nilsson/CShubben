using System.Globalization;
using Cshubben.Core.Features.Claude;
using Cshubben.Core.Features.Errors;
using Cshubben.Core.Features.Review;
using Cshubben.Core.Logic;
using Cshubben.Core.Shared;
using Cshubben.Services;
using Cshubben.Ui.Assist;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Layout;
using Microsoft.UI.Xaml;
using static Microsoft.UI.Reactor.Factories;

namespace Cshubben.Ui.Review;

sealed partial class ReviewWorkspace
{
    // ------------------------------------------------------------------ Claude review: findings the diff backs up

    private static string FindingKey(ReviewFinding f) => f.Path + "|" + f.Side + "|" + f.Line.ToString(CultureInfo.InvariantCulture) + "|" + f.Title;

    /// <summary>The header button: shows the last review when there is one, otherwise starts a new one.</summary>
    private void OpenFindings()
    {
        if (S.Findings is { } existing && !existing.Running && (existing.Result is not null || existing.Error.Length > 0))
        {
            Update(s => s with { Findings = existing with { Hidden = false } });
            return;
        }

        StartFindings();
    }

    private void StartFindings() => StartFindings(false);

    /// <summary>True when the head of the pull request can be checked out from a local clone for Claude to read.</summary>
    private bool CodeReviewAvailable =>
        !IntegrationServices.Claude.IsDemo && Props.Pr is not null && CodeWorktree.IsCommit(Props.Context.HeadSha)
        && CodeCheckout.Available(AppServices.Current.Settings.ClonesFolder, Target.Repo);

    private void StartFindings(bool withCode)
    {
        if (S.Findings is { Running: true }) return;

        var title = Props.Pr?.Title ?? (Target.Title.Length > 0 ? Target.Title : Target.Label);
        var description = Props.Pr?.Description ?? Props.Context.Description;
        var files = Props.Full.Files;
        var pr = Props.Pr;
        var prompt = FindingsPrompts.Build(title, description, files, FindingOutcomes.Store.Examples(Target.Repo));

        Update(s => s with { Findings = new FindingsState { Running = true, WithCode = withCode, Note = NoteFor(prompt) } });
        var headSha = Props.Context.HeadSha;
        var repo = Target.Repo;
        var number = Target.Number;
        var clonesFolder = AppServices.Current.Settings.ClonesFolder;
        Run(async () =>
        {
            ClaudeResult result;
            string? basis = null;
            string? lookups = null;
            try
            {
                var claude = IntegrationServices.Claude;
                var pair = new PromptPair(prompt.SystemPrompt, prompt.UserPrompt);

                // Threads, checks, linked issues, repository rules and the lookup tools. Extra: without them the review still runs.
                PrAssistSession? session = null;
                if (pr is not null && !claude.IsDemo)
                {
                    try
                    {
                        session = await IntegrationServices.PrAssist.OpenAsync(pr, CancellationToken.None);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        session = null;
                    }
                }

                if (session is not null)
                {
                    pair = Prompts.WithPrContext(pair, session.Context);
                    basis = session.Context.Describe();
                }

                var request = new ClaudeRequest(pair.SystemPrompt, pair.UserPrompt)
                {
                    Feature = ClaudeFeature.Review,
                    Timeout = ClaudeRequest.ReviewTimeout,
                    KeepOnlyGitHubLinks = false,
                };

                PrToolSet? tools = null;
                McpToolHost? host = null;
                string? startFailure = null;
                var connections = 0;
                if (session is not null)
                {
                    tools = new PrToolSet(session.Backend);
                    host = McpToolHost.TryStart(tools, PrToolSet.ServerName, PrToolSet.QualifiedNames, PrToolSet.MaxCalls + 3, out startFailure);
                    if (host is not null)
                    {
                        var withTools = Prompts.WithPrTools(pair);
                        request = request with { SystemPrompt = withTools.SystemPrompt, Tools = host.Access };
                    }
                }

                // Review with code: the head of the pull request in a temporary worktree that Claude may read (Read, Grep, Glob; nothing else).
                CodeCheckout? checkout = null;
                string? checkoutFailure = null;
                if (withCode)
                {
                    try
                    {
                        checkout = await CodeCheckout.OpenAsync(clonesFolder, repo, headSha, _ => { }, CancellationToken.None, CodeWorktree.PullRef(number));
                        request = request with
                        {
                            SystemPrompt = request.SystemPrompt + "\n\n" + CodeWorktree.ReviewPromptRules(repo, checkout.Sha, ClaudeCodeAccess.DefaultMaxTurns),
                            Code = new ClaudeCodeAccess(checkout.Folder),
                        };
                        var codeNote = "the code of " + repo + " at the head " + checkout.Sha[..7] + " (Read, Grep and Glob in a temporary checkout; at most "
                            + ClaudeCodeAccess.DefaultMaxTurns + " steps and $" + ClaudeCodeAccess.DefaultBudgetUsd.ToString("0.00", CultureInfo.InvariantCulture) + ")";
                        basis = string.IsNullOrEmpty(basis) ? codeNote : basis.TrimEnd('.') + "; " + codeNote;
                    }
                    catch (CodeCheckoutException ex)
                    {
                        checkoutFailure = ex.Message;
                    }
                }

                try
                {
                    result = checkoutFailure is null
                        ? await claude.RunAsync(request, CancellationToken.None)
                        : ClaudeResult.Fail(ClaudeErrorKind.Failed, "The code could not be checked out: " + checkoutFailure, "", TimeSpan.Zero);
                }
                finally
                {
                    connections = host?.Connections ?? 0;
                    host?.Dispose();
                    checkout?.Dispose();
                }

                lookups = ToolStatus.Describe(tools is not null, startFailure, connections, tools is null ? null : PrToolSet.Describe(tools.Calls));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                result = ClaudeResult.Fail(ClaudeErrorKind.Failed, ex.Message, "", TimeSpan.Zero);
            }

            var next = new FindingsState { Note = NoteFor(prompt), Basis = basis ?? "", Lookups = lookups ?? "" };
            if (!result.Success)
            {
                next = next with { Error = result.Error == ClaudeErrorKind.AuthFailed ? ClaudeAuth.Hint : (result.ErrorMessage ?? "Claude could not review the pull request.") };
            }
            else if (FindingsParser.TryParse(result.Text) is not { } parsed)
            {
                next = next with { Error = "Claude's answer could not be read as a list of findings. Try again." };
            }
            else
            {
                var meta = new List<string>();
                if (result.Model.Length > 0) meta.Add(result.Model);
                meta.Add(result.Duration.TotalSeconds.ToString("0", CultureInfo.InvariantCulture) + " s");
                if (result.CostUsd > 0) meta.Add("$" + result.CostUsd.ToString("0.00", CultureInfo.InvariantCulture));
                next = next with { Result = FindingVerifier.Verify(parsed.Summary, parsed.Findings, files), Meta = string.Join(" · ", meta) };
            }

            Update(s => s with { Findings = next });
        }, s => s with { Findings = null });
    }

    private static string NoteFor(FindingsPrompt prompt) =>
        prompt.FilesSkipped.Count == 0 && !prompt.Truncated
            ? ""
            : "Claude did not see " + (prompt.FilesSkipped.Count == 1 ? "1 file" : prompt.FilesSkipped.Count + " files")
              + " (lock files, generated code, binaries or too large)" + (prompt.Truncated ? " and some of the diff was cut" : "") + ".";

    /// <summary>Keeps what happened to a finding, so the next review in this repository learns from it. A full disk must not break the review.</summary>
    private void RememberOutcome(ReviewFinding finding, bool added)
    {
        try
        {
            FindingOutcomes.Store.Record(new FindingOutcome(Target.Repo, finding.Severity, finding.Title, added, DateTimeOffset.UtcNow));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not kept; the finding was handled all the same.
        }
    }

    private void AddFinding(ReviewFinding finding)
    {
        RememberOutcome(finding, true);
        var comment = new PendingComment(Guid.NewGuid().ToString("N"), finding.Path, finding.Line, finding.Side, null, FindingText.CommentBody(finding), DateTimeOffset.UtcNow);
        Update(s => s with
        {
            Session = s.Session.AddPending(comment),
            Findings = s.Findings is null ? null : s.Findings with { Handled = s.Findings.Handled.Append(FindingKey(finding)).ToList() },
            Info = "Added as a draft comment on " + FindingText.Where(finding) + ". It is posted only when you submit the review.",
        });
    }

    private void DismissFinding(ReviewFinding finding)
    {
        RememberOutcome(finding, false);
        DismissInState(finding);
    }

    private void DismissInState(ReviewFinding finding) =>
        Update(s => s with { Findings = s.Findings is null ? null : s.Findings with { Handled = s.Findings.Handled.Append(FindingKey(finding)).ToList() } });

    /// <summary>Opens the file at the line of a finding, with the cursor on it, and puts the panel out of the way.</summary>
    private void GoToFinding(ReviewFinding finding)
    {
        var file = Props.Full.Files.FirstOrDefault(f => f.Path == finding.Path);
        string? key = null;
        if (file is not null)
        {
            key = ReviewRows.Flatten(file, RowOptions(file)).OfType<LineRow>()
                .FirstOrDefault(r => finding.Side == DiffSide.Right
                    ? r.Line.NewNumber == finding.Line && r.Line.Kind != DiffLineKind.Remove
                    : r.Line.OldNumber == finding.Line && r.Line.Kind != DiffLineKind.Add)?.Key;
        }

        var inView = Files.Any(f => f.Path == finding.Path);
        Update(s => s with
        {
            ShowSince = inView ? s.ShowSince : false,
            SelectedPath = finding.Path,
            CursorKey = key,
            ScrollKey = key,
            ScrollNonce = s.ScrollNonce + 1,
            Screen = 1,
            Composer = null,
            Findings = s.Findings is null ? null : s.Findings with { Hidden = true },
        });
    }

    private Element BuildFindingsPanel(FindingsState state)
    {
        var claude = IntegrationServices.Claude;
        void Close() => Update(s => s with { Findings = s.Findings is null ? null : s.Findings with { Hidden = true } });

        var body = new List<Element?>();
        if (state.Running)
        {
            body.Add(Parts.Busy(state.WithCode
                ? "Checking the pull request out and letting Claude read the diff and the code around it… this can take several minutes."
                : "Claude is reading the diff… this can take a few minutes for a big pull request."));
        }
        else if (state.Error.Length > 0)
        {
            body.Add(Parts.Banner("No review", state.Error, Tone.Danger));
        }
        else if (state.Result is { } result)
        {
            if (result.Summary.Length > 0) body.Add(TextBlock(result.Summary).FontSize(13).TextWrapping());

            var open = result.Verified.Where(f => !state.Handled.Contains(FindingKey(f))).ToList();
            if (result.Verified.Count == 0)
                body.Add(Kit.Muted(result.Rejected.Count == 0 ? "Claude found nothing it could tie to a line of the diff." : "None of Claude's points could be tied to a line of the diff."));
            else if (open.Count == 0)
                body.Add(Kit.Muted("All findings are handled."));

            foreach (var finding in open) body.Add(FindingCard(finding));

            if (result.Rejected.Count > 0)
            {
                body.Add(Kit.Muted(result.Rejected.Count + (result.Rejected.Count == 1 ? " point was dropped" : " points were dropped") + " because the diff does not back them up: "
                    + string.Join("; ", result.Rejected.Take(4).Select(r => FindingText.Where(r.Finding) + " (" + r.Reason.TrimEnd('.').ToLowerInvariant() + ")"))
                    + (result.Rejected.Count > 4 ? "; …" : "") + ".").TextWrapping());
            }

            if (state.Basis.Length > 0) body.Add(Kit.Muted("Also shown to Claude: " + state.Basis.Replace("Also shown to Claude: ", "")).TextWrapping());
            if (state.Lookups.Length > 0) body.Add(Kit.Muted(state.Lookups).TextWrapping());
            if (state.Meta.Length > 0) body.Add(Kit.Muted(state.Meta));

            var score = FindingOutcomes.Store.Counts();
            if (score.Added + score.Dismissed > 0)
                body.Add(Kit.Muted("So far you made " + score.Added + " of Claude's findings into comments and dismissed " + score.Dismissed
                    + ". A few of each are shown to Claude as examples the next time in this repository.").TextWrapping());
        }

        var unavailable = claude.IsAvailable ? null : Parts.Banner("Claude Code is not installed", "Install Claude Code and sign in (claude auth login) to review with Claude.", Tone.Warning);

        var card = ReviewKit.Overlay(VStack(10,
            Grid(
                columns: [GridSize.Star(), GridSize.Auto],
                rows: [GridSize.Auto],
                HStack(8, TextBlock("✦").Foreground(Theme.AccentText), BodyStrong("Claude review of " + Target.Label))
                    .VAlign(VerticalAlignment.Center).Grid(column: 0),
                HStack(4,
                    Button(state.Running ? "Working…" : "Review again", StartFindings).SubtleButton().IsEnabled(!state.Running && claude.IsAvailable).AutomationName("Run the Claude review again"),
                    CodeReviewAvailable
                        ? Button("Review with code", () => StartFindings(true)).SubtleButton().IsEnabled(!state.Running && claude.IsAvailable)
                            .ToolTip("Checks the head of the pull request out of your local clone into a temporary folder and lets Claude read the code around the diff (read only). Slower and costs more.")
                            .AutomationName("Review again with Claude reading the code of the pull request")
                        : null,
                    Button("Close", Close).SubtleButton().AutomationName("Close the Claude review")).Grid(column: 1)),
            unavailable,
            state.Note.Length > 0 ? Kit.Muted(state.Note).TextWrapping() : null,
            ScrollView(VStack(10, body.Where(e => e is not null).Select(e => e!).ToArray())).MaxHeight(420),
            Kit.Muted("Every point is checked against the diff: the quoted line must be on the line it names. Nothing is posted: \"Add as comment\" makes a draft in your pending review, which you can edit and which goes out only when you submit.")
                .TextWrapping()));

        return card.HAlign(HorizontalAlignment.Center).VAlign(VerticalAlignment.Bottom).MaxWidth(780).Margin(16);
    }

    private Element FindingCard(ReviewFinding finding)
    {
        var tone = finding.Severity switch
        {
            FindingSeverity.Bug => Tone.Danger,
            FindingSeverity.Risk => Tone.Warning,
            FindingSeverity.Question => Tone.Accent,
            _ => Tone.Neutral,
        };

        return Border(VStack(6,
                FlexRow(
                    Kit.Pill(FindingText.Label(finding.Severity), tone),
                    Kit.Muted(FindingText.Where(finding)).VAlign(VerticalAlignment.Center)) with { Wrap = FlexWrap.Wrap, ColumnGap = 8, RowGap = 4 },
                BodyStrong(finding.Title).TextWrapping(),
                TextBlock(finding.Body).FontSize(13).TextWrapping(),
                Border(TextBlock(finding.Quote).FontFamily("Cascadia Mono").FontSize(12).TextWrapping()).Padding(8, 4).CornerRadius(4).Background(Theme.SubtleFill),
                FlexRow(
                    Button("Add as comment", () => AddFinding(finding)).AccentButton().AutomationName("Add as a draft comment: " + finding.Title),
                    Button("Go to line", () => GoToFinding(finding)).SubtleButton().AutomationName("Go to " + FindingText.Where(finding)),
                    Button("Dismiss", () => DismissFinding(finding)).SubtleButton().AutomationName("Dismiss: " + finding.Title))
                    with { Wrap = FlexWrap.Wrap, ColumnGap = 6, RowGap = 4 }))
            .Padding(12, 10).CornerRadius(6).BorderThickness(1).BorderBrush(Theme.CardStroke)
            .WithKey(FindingKey(finding));
    }
}
