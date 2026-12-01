using Cshubben.Core.Shared;
using System.Globalization;
using Cshubben.Core.Features.Claude;
using Cshubben.Core.Features.Errors;
using Cshubben.Core.Features.GitHub;
using Cshubben.Core.Features.Notes;
using Cshubben.Core.Features.Settings;
using Cshubben.Core.Logic;
using Cshubben.Services;
using Cshubben.Ui.Assist;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Layout;
using Microsoft.UI.Xaml;
using static Microsoft.UI.Reactor.Factories;

namespace Cshubben.Ui.Pages;

sealed record ErrorAnalysisProps(AppServices Services, ErrorsSettings Errors, AppSpike App, ErrorGroup Group, ErrorEvidence? Evidence = null);

/// <summary>An analysis kept for the session, with what it was based on.</summary>
sealed record ErrorAnalysisCache(ClaudeResult Result, string Basis, DateTimeOffset At, int Redactions = 0, string? Lookups = null);

/// <summary>
/// "Ask Claude" for one error. Never runs on its own. On the button it reads the code from GitHub (the commit that was deployed,
/// found from the deployments of the bound repository, and the default branch), builds the prompt with <see cref="ErrorPrompts"/>
/// and shows Claude's answer. Reads only; nothing is written to GitHub.
/// </summary>
sealed class ErrorAnalysisPanel : Component<ErrorAnalysisProps>
{
    private static readonly Dictionary<string, ErrorAnalysisCache> Cache = new(StringComparer.Ordinal);

    public static Element Build(ErrorAnalysisProps props) => Component<ErrorAnalysisPanel, ErrorAnalysisProps>(props);

    public override Element Render()
    {
        var services = Props.Services;
        var errors = Props.Errors;
        var app = Props.App;
        var group = Props.Group;
        var claude = IntegrationServices.Claude;

        var key = app.App + "|" + group.Key + "|" + group.FirstSeen.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        Cache.TryGetValue(key, out var cached);

        var (running, setRunning) = UseState(false, true);
        var (stage, setStage) = UseState("", true);
        var (error, setError) = UseState("", true);
        var (tick, setTick) = UseState(0, true);
        var (copied, setCopied) = UseState(false);
        var (saved, setSaved) = UseState("", true);

        void Save()
        {
            if (cached is not { } c) return;
            try
            {
                var draft = ErrorNote.Build(app.App, group, c.Result.Text, c.Basis, c.Lookups, c.Result.Model, c.At);
                var note = Note.Create(draft.Title, draft.Body, draft.Tags, Array.Empty<NoteLink>(), false);
                NotesPage.Store.SaveAsync(note).GetAwaiter().GetResult();
                setSaved("Saved to notes.");
            }
            catch (Exception ex)
            {
                setSaved("Could not save: " + ex.Message);
            }
        }

        // The deeper analysis needs a local clone of the bound repository (Settings: local clones folder) to check the deployed commit out of.
        var boundRepo = RepoBindings.RepoForNamespace(errors, group.Method) ?? RepoBindings.RepoFor(errors, app.App);
        var deepAvailable = !claude.IsDemo && boundRepo is not null && CodeCheckout.Available(services.Settings.ClonesFolder, boundRepo);

        async Task Run(bool deep)
        {
            setRunning(true);
            setError("");
            setSaved("");
            try
            {
                var repo = RepoBindings.RepoForNamespace(errors, group.Method) ?? RepoBindings.RepoFor(errors, app.App);
                var environment = ErrorEnvironment.Guess(errors.Workspace, errors.ResourceGroup, errors.Namespace);

                ErrorCodeContext? context = null;
                var basis = "No repository is bound, so Claude only saw the log lines.";
                if (repo is not null && services.GitHub is { } hub)
                {
                    setStage("Finding the deployed version of " + repo + "…");
                    try
                    {
                        context = await new ErrorContextLoader(hub.Rest).LoadAsync(repo, group.File, environment, group.FirstSeen, CancellationToken.None);
                        basis = context.Note;
                    }
                    catch (Exception ex) when (ex is GitHubException or HttpRequestException or ArgumentException)
                    {
                        basis = "The code could not be read from GitHub (" + ErrorText.Describe(ex) + "), so Claude only saw the log lines.";
                    }
                }
                else if (repo is not null)
                {
                    basis = "Not connected to GitHub, so Claude only saw the log lines.";
                }

                // What the application logged just before the error. Extra context: when it cannot be read the analysis still runs.
                var evidence = Props.Evidence;
                if (evidence is not null && group.Samples is { Count: > 0 } samples)
                {
                    setStage("Reading the log lines around the error…");
                    var around = await ErrorsServices.LogContextAsync(services, errors, app.App, samples[0], CancellationToken.None);
                    evidence = evidence with { LogContext = around };
                }

                // The commits of the deployment the error came with, ranked against its stack trace (shared with the panel, read once).
                if (evidence is not null && SuspectCommits.When(group, evidence.Status, evidence.Onset, evidence.FirstSeenDeploy) is { } suspectsAt)
                {
                    setStage("Looking for the change that caused it…");
                    var demoData = ErrorsServices.SourceFor(services, errors)?.Source.IsDemo == true;
                    evidence = evidence with { Suspects = await ErrorLoop.SuspectsAsync(services, errors, app.App, group, suspectsAt, evidence.Deploys, demoData) };
                }

                if (evidence is not null) basis += " " + ErrorEvidenceText.Describe(evidence, group);

                setStage("Claude is analysing the error…");
                var prompt = ErrorPrompts.Analyze(app.App, group, context, DateTimeOffset.UtcNow, evidence);
                // Lookup tools: a loopback server of this app, so every answer is redacted and cut before Claude sees it.
                ErrorToolSet? tools = null;
                McpToolHost? host = null;
                string? startFailure = null;
                var connections = 0;
                var request = new ClaudeRequest(prompt.SystemPrompt, prompt.UserPrompt) { Feature = ClaudeFeature.ErrorAnalysis };
                if (!claude.IsDemo && ErrorsServices.SourceFor(services, errors) is { } resolved && group.Samples is { Count: > 0 } found)
                {
                    var repos = errors.Bindings.Select(b => b.Repo).Concat(errors.Namespaces.Select(n => n.Repo))
                        .Where(r => !string.IsNullOrEmpty(r)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    var backend = new ErrorToolBackend(
                        resolved.Source, services.GitHub?.Rest, app.App, errors.Bindings.Select(b => b.App).ToList(), found[0].At,
                        repo, repos, context?.Deployed?.Sha, context?.DefaultBranch ?? "main", found[0].OperationId);
                    tools = new ErrorToolSet(backend);
                    host = McpToolHost.TryStart(tools, ErrorToolSet.ServerName, ErrorToolSet.QualifiedNames, ErrorToolSet.MaxCalls + 3, out startFailure);
                    if (host is not null)
                    {
                        prompt = ErrorPrompts.WithTools(prompt);
                        request = new ClaudeRequest(prompt.SystemPrompt, prompt.UserPrompt)
                        {
                            Feature = ClaudeFeature.ErrorAnalysis,
                            Tools = host.Access,
                            Timeout = ClaudeRequest.ReviewTimeout,
                        };
                    }
                }

                // Deeper analysis: the deployed commit in a temporary worktree that Claude may read (Read, Grep, Glob; nothing else).
                CodeCheckout? checkout = null;
                if (deep)
                {
                    try
                    {
                        if (repo is null) throw new CodeCheckoutException("No repository is bound to this application, so there is no code to check out.");

                        // Without a known deployment, the latest commit of the default branch: closer to the truth than no code at all.
                        var sha = context?.Deployed?.Sha;
                        var latest = false;
                        if (sha is null)
                        {
                            setStage("No deployment found: finding the latest commit of " + repo + "…");
                            sha = await ErrorLoop.LatestCommitAsync(services, repo, context?.DefaultBranch, CancellationToken.None);
                            latest = sha is not null;
                        }

                        checkout = await CodeCheckout.OpenAsync(services.Settings.ClonesFolder, repo, sha, setStage, CancellationToken.None);
                        if (latest) basis += " No deployment was found, so Claude read the latest commit of the default branch, which may differ from what ran.";
                        request = request with
                        {
                            SystemPrompt = request.SystemPrompt + "\n\n" + CodeWorktree.PromptRules(repo, checkout.Sha, ClaudeCodeAccess.DefaultMaxTurns, deployed: !latest),
                            Code = new ClaudeCodeAccess(checkout.Folder),
                            Timeout = ClaudeRequest.ReviewTimeout,
                        };
                        basis += " Claude could also read the code of " + repo + " at " + checkout.Sha[..7] + " (Read, Grep and Glob in a temporary checkout; at most "
                            + ClaudeCodeAccess.DefaultMaxTurns + " steps and $" + ClaudeCodeAccess.DefaultBudgetUsd.ToString("0.00", CultureInfo.InvariantCulture) + ").";
                        setStage("Claude is reading the code and analysing the error…");
                    }
                    catch (CodeCheckoutException ex)
                    {
                        host?.Dispose();
                        setError(ex.Message);
                        setRunning(false);
                        setTick(tick + 1);
                        return;
                    }
                }

                ClaudeResult result;
                try
                {
                    result = await claude.RunAsync(request, CancellationToken.None);
                }
                finally
                {
                    connections = host?.Connections ?? 0;
                    host?.Dispose();
                    checkout?.Dispose();
                }

                if (!result.Success)
                    setError(result.Error == ClaudeErrorKind.AuthFailed ? ClaudeAuth.Hint : (result.ErrorMessage ?? "Claude could not analyse the error."));
                else
                    Cache[key] = new ErrorAnalysisCache(result, basis, DateTimeOffset.UtcNow, prompt.Redactions, ToolStatus.Describe(tools is not null, startFailure, connections, tools is null ? null : ErrorToolSet.Describe(tools.Calls)));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                setError(ex.Message);
            }

            setRunning(false);
            setTick(tick + 1);
        }

        if (!claude.IsAvailable)
        {
            return Parts.Banner("Claude Code is not installed",
                "Install Claude Code and sign in (claude auth login) to analyse errors here.", Tone.Warning);
        }

        var button = FlexRow(
            Button(running ? "Working…" : cached is null ? "✦ Ask Claude to analyse" : "Analyse again", () => _ = Run(false))
                .AccentButton().IsEnabled(!running).AutomationName("Ask Claude to analyse this error"),
            deepAvailable
                ? Button("Analyse with code", () => _ = Run(true)).SubtleButton().IsEnabled(!running)
                    .ToolTip("Checks the deployed commit (or, when no deployment is known, the latest commit of the default branch) out in a temporary folder and lets Claude read it (read only). Slower and costs more.")
                    .AutomationName("Analyse this error with Claude reading the deployed code")
                : null) with { Wrap = FlexWrap.Wrap, ColumnGap = 8, RowGap = 4 };

        Element? body = null;
        if (running)
        {
            body = Parts.Busy(stage.Length > 0 ? stage : "Working…");
        }
        else if (cached is { } c)
        {
            var meta = new List<string>();
            if (c.Result.Model.Length > 0) meta.Add(c.Result.Model);
            meta.Add(c.Result.Duration.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture) + " s");
            if (c.Result.CostUsd > 0) meta.Add("$" + c.Result.CostUsd.ToString("0.000", CultureInfo.InvariantCulture));
            if (claude.IsDemo) meta.Add("demo answer");

            body = VStack(8,
                Border(Kit.Md(c.Result.Text)).Padding(12).CornerRadius(6).Background(Theme.SubtleFill),
                Kit.Muted("Based on: " + c.Basis).TextWrapping(),
                c.Lookups is { } lookups ? Kit.Muted(lookups).TextWrapping() : null,
                c.Redactions > 0
                    ? Kit.Muted(c.Redactions + (c.Redactions == 1 ? " sensitive value was" : " sensitive values were") + " hidden before the log text was sent to Claude.").TextWrapping()
                    : null,
                Kit.Muted(string.Join(" · ", meta)),
                FlexRow(
                    Button("✎ Save to notes", Save).SubtleButton().AutomationName("Save the analysis to notes"),
                    Button(copied ? "Copied" : "Copy answer", () => setCopied(ExternalActions.Copy(c.Result.Text))).SubtleButton()
                        .AutomationName("Copy the analysis"),
                    saved.Length > 0 ? Kit.Muted(saved).VAlign(VerticalAlignment.Center) : null)
                    with { Wrap = FlexWrap.Wrap, ColumnGap = 4, RowGap = 4 });
        }

        return VStack(8,
            button,
            error.Length > 0 ? Parts.Banner("No analysis", error, Tone.Danger) : null,
            body);
    }
}
