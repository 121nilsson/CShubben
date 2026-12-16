using System.Globalization;
using Cshubben.Core.Features.Claude;
using Cshubben.Core.Features.Errors;
using Cshubben.Core.Features.Review;
using Cshubben.Core.Model;
using Cshubben.Core.Shared;
using Cshubben.Ui.Assist;

namespace Cshubben.Services;

/// <summary>What one Claude review needs. <paramref name="Pr"/> is null when the pull request is not in the lists (no context, no lookup tools).</summary>
/// <param name="WithCode">Check the head out of the local clone and let Claude read the code around the diff.</param>
/// <param name="CodeOptional">When the checkout fails, review without the code instead of failing.</param>
sealed record ClaudeReviewInput(
    PullRequest? Pr,
    string Repo,
    int Number,
    string Title,
    string? Description,
    IReadOnlyList<DiffFile> Files,
    string HeadSha,
    bool WithCode,
    string ClonesFolder,
    ClaudeFeature Feature = ClaudeFeature.Review,
    bool CodeOptional = false);

/// <summary>What a review gave. Exactly one of <see cref="Result"/> and <see cref="Error"/> is set.</summary>
/// <param name="Note">What Claude did not see (lock files, generated code, a cut diff); empty when it saw everything.</param>
/// <param name="Basis">What else Claude was shown.</param>
/// <param name="Lookups">Whether the lookup tools worked.</param>
/// <param name="Meta">Model, time and cost.</param>
/// <param name="ReadCode">True when Claude could read the checked-out code.</param>
sealed record ClaudeReviewOutcome(FindingsResult? Result, string Error, string Note, string Basis, string Lookups, string Meta, bool ReadCode);

/// <summary>
/// One Claude review of a pull request: the diff with numbered lines, the pull request context and lookup tools when they can be had,
/// the checked-out code when asked for, and every finding checked against the diff. Shared by the review page (a button) and the
/// automatic reviews (no button). Posts nothing and never throws.
/// </summary>
static class ClaudeReviewRun
{
    public static FindingsPrompt Prompt(ClaudeReviewInput input) =>
        FindingsPrompts.Build(input.Title, input.Description, input.Files, FindingOutcomes.Store.Examples(input.Repo));

    public static string NoteFor(FindingsPrompt prompt) =>
        prompt.FilesSkipped.Count == 0 && !prompt.Truncated
            ? ""
            : "Claude did not see " + (prompt.FilesSkipped.Count == 1 ? "1 file" : prompt.FilesSkipped.Count + " files")
              + " (lock files, generated code, binaries or too large)" + (prompt.Truncated ? " and some of the diff was cut" : "") + ".";

    public static async Task<ClaudeReviewOutcome> RunAsync(ClaudeReviewInput input, FindingsPrompt prompt, CancellationToken cancellationToken)
    {
        ClaudeResult result;
        string? basis = null;
        string? lookups = null;
        var readCode = false;
        try
        {
            var claude = IntegrationServices.Claude;
            var pair = new PromptPair(prompt.SystemPrompt, prompt.UserPrompt);

            // Threads, checks, linked issues, repository rules and the lookup tools. Extra: without them the review still runs.
            PrAssistSession? session = null;
            if (input.Pr is not null && !claude.IsDemo)
            {
                try
                {
                    session = await IntegrationServices.PrAssist.OpenAsync(input.Pr, cancellationToken);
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
                Feature = input.Feature,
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
            if (input.WithCode)
            {
                try
                {
                    checkout = await CodeCheckout.OpenAsync(input.ClonesFolder, input.Repo, input.HeadSha, _ => { }, cancellationToken, CodeWorktree.PullRef(input.Number));
                    request = request with
                    {
                        SystemPrompt = request.SystemPrompt + "\n\n" + CodeWorktree.ReviewPromptRules(input.Repo, checkout.Sha, ClaudeCodeAccess.DefaultMaxTurns),
                        Code = new ClaudeCodeAccess(checkout.Folder),
                    };
                    var codeNote = "the code of " + input.Repo + " at the head " + checkout.Sha[..7] + " (Read, Grep and Glob in a temporary checkout; at most "
                        + ClaudeCodeAccess.DefaultMaxTurns + " steps and $" + ClaudeCodeAccess.DefaultBudgetUsd.ToString("0.00", CultureInfo.InvariantCulture) + ")";
                    basis = string.IsNullOrEmpty(basis) ? codeNote : basis.TrimEnd('.') + "; " + codeNote;
                    readCode = true;
                }
                catch (CodeCheckoutException ex)
                {
                    // An automatic review falls back to the diff; a review the user asked to be "with code" says why it could not be.
                    if (!input.CodeOptional) checkoutFailure = ex.Message;
                }
            }

            try
            {
                result = checkoutFailure is null
                    ? await claude.RunAsync(request, cancellationToken)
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
        catch (OperationCanceledException)
        {
            result = ClaudeResult.Fail(ClaudeErrorKind.Failed, "The review was stopped before it finished.", "", TimeSpan.Zero);
        }

        var note = NoteFor(prompt);
        if (!result.Success)
        {
            var error = result.Error == ClaudeErrorKind.AuthFailed ? ClaudeAuth.Hint : (result.ErrorMessage ?? "Claude could not review the pull request.");
            return new ClaudeReviewOutcome(null, error, note, basis ?? "", lookups ?? "", "", readCode);
        }

        if (FindingsParser.TryParse(result.Text) is not { } parsed)
            return new ClaudeReviewOutcome(null, "Claude's answer could not be read as a list of findings. Try again.", note, basis ?? "", lookups ?? "", "", readCode);

        var meta = new List<string>();
        if (result.Model.Length > 0) meta.Add(result.Model);
        meta.Add(result.Duration.TotalSeconds.ToString("0", CultureInfo.InvariantCulture) + " s");
        if (result.CostUsd > 0) meta.Add("$" + result.CostUsd.ToString("0.00", CultureInfo.InvariantCulture));
        return new ClaudeReviewOutcome(
            FindingVerifier.Verify(parsed.Summary, parsed.Findings, input.Files), "", note, basis ?? "", lookups ?? "", string.Join(" · ", meta), readCode);
    }
}
