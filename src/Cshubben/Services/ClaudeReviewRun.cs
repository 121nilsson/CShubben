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
    bool CodeOptional = false)
{
    /// <summary>An automatic review is posted as it is, so it is written for the author; a review from the button is a draft for the reviewer.</summary>
    public FindingsAudience Audience => Feature == ClaudeFeature.AutoReview ? FindingsAudience.Author : FindingsAudience.Reviewer;
}

/// <summary>What a review gave. Exactly one of <see cref="Result"/> and <see cref="Error"/> is set.</summary>
/// <param name="Note">What Claude did not see (lock files, generated code, a cut diff); empty when it saw everything.</param>
/// <param name="Basis">What else Claude was shown.</param>
/// <param name="Lookups">Whether the lookup tools worked.</param>
/// <param name="Meta">Model, time and cost, of the review and the second look together.</param>
/// <param name="ReadCode">True when Claude could read the checked-out code.</param>
sealed record ClaudeReviewOutcome(FindingsResult? Result, string Error, string Note, string Basis, string Lookups, string Meta, bool ReadCode)
{
    /// <summary>What the second look did: how many findings held, or why it could not be made. Empty when there was nothing to check.</summary>
    public string Check { get; init; } = "";

    /// <summary>True when there are findings and the second look failed, so nobody has tried to show that they are wrong.</summary>
    public bool Unchecked { get; init; }
}

/// <summary>
/// One Claude review of a pull request, in two runs. The first reads the diff with numbered lines, the pull request context and lookup tools
/// when they can be had, and the checked-out code when asked for, and every finding is tied to a line of the diff. The second gets those
/// findings without having written them and tries to show that each is wrong; what it refutes is dropped. Shared by the review page
/// (a button) and the automatic reviews (no button). Posts nothing and never throws.
/// </summary>
static class ClaudeReviewRun
{
    /// <summary>The second look reads less than the review (the diff and a few findings), so it gets less time.</summary>
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(600);

    public static FindingsPrompt Prompt(ClaudeReviewInput input) =>
        FindingsPrompts.Build(input.Title, input.Description, input.Files, FindingOutcomes.Store.Examples(input.Repo), input.Audience);

    public static string NoteFor(FindingsPrompt prompt) =>
        prompt.FilesSkipped.Count == 0 && !prompt.Truncated
            ? ""
            : "Claude did not see " + (prompt.FilesSkipped.Count == 1 ? "1 file" : prompt.FilesSkipped.Count + " files")
              + " (lock files, generated code, binaries or too large)" + (prompt.Truncated ? " and some of the diff was cut" : "") + ".";

    /// <param name="secondLookStarted">Called, on whatever thread the run is on, when the review is done and the second look starts.</param>
    public static async Task<ClaudeReviewOutcome> RunAsync(
        ClaudeReviewInput input, FindingsPrompt prompt, CancellationToken cancellationToken, Action? secondLookStarted = null)
    {
        var note = NoteFor(prompt);
        string basis = "";
        string lookups = "";
        var readCode = false;
        CodeCheckout? checkout = null;
        try
        {
            var claude = IntegrationServices.Claude;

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

            var pair = new PromptPair(prompt.SystemPrompt, prompt.UserPrompt);
            if (session is not null)
            {
                pair = Prompts.WithPrContext(pair, session.Context);
                basis = session.Context.Describe();
            }

            // The user's own guide for this repository and its organisation: in the system prompt, because it is theirs, not the author's.
            var guide = ReviewGuideText.Section(ReviewGuides.Store.For(input.Repo));
            if (guide.Length > 0)
            {
                pair = pair with { SystemPrompt = pair.SystemPrompt + "\n\n" + guide };
                var guideNote = "your review guide for " + string.Join(" and ", ReviewGuides.Store.For(input.Repo).Select(g => g.Scope));
                basis = basis.Length == 0 ? guideNote : basis.TrimEnd('.') + "; " + guideNote;
            }

            // The task again, after all the data.
            pair = pair with { UserPrompt = pair.UserPrompt + "\n\n" + FindingsPrompts.Closing };

            // Review with code: the head of the pull request in a temporary worktree that Claude may read (Read, Grep, Glob; nothing else).
            // Both runs read the same checkout.
            if (input.WithCode)
            {
                try
                {
                    checkout = await CodeCheckout.OpenAsync(input.ClonesFolder, input.Repo, input.HeadSha, _ => { }, cancellationToken, CodeWorktree.PullRef(input.Number));
                    var codeNote = "the code of " + input.Repo + " at the head " + checkout.Sha[..7] + " (Read, Grep and Glob in a temporary checkout; at most "
                        + ClaudeCodeAccess.DefaultMaxTurns + " steps and $" + ClaudeCodeAccess.DefaultBudgetUsd.ToString("0.00", CultureInfo.InvariantCulture) + ")"
                        + (ReviewGuides.ClonesToRead(input.ClonesFolder) is null ? "" : " and your local clones of the other repositories");
                    basis = basis.Length == 0 ? codeNote : basis.TrimEnd('.') + "; " + codeNote;
                    readCode = true;
                }
                catch (CodeCheckoutException ex)
                {
                    // An automatic review falls back to the diff; a review the user asked to be "with code" says why it could not be.
                    if (!input.CodeOptional)
                        return new ClaudeReviewOutcome(null, "The code could not be checked out: " + ex.Message, note, basis, "", "", false);
                }
            }

            var (first, firstLookups) = await AskAsync(claude, input, pair, ClaudeRequest.ReviewTimeout, session, checkout, cancellationToken);
            lookups = firstLookups;
            if (!first.Success)
            {
                var error = first.Error == ClaudeErrorKind.AuthFailed ? ClaudeAuth.Hint : (first.ErrorMessage ?? "Claude could not review the pull request.");
                return new ClaudeReviewOutcome(null, error, note, basis, lookups, "", readCode);
            }

            if (FindingsParser.TryParse(first.Text) is not { } parsed)
                return new ClaudeReviewOutcome(null, "Claude's answer could not be read as a list of findings. Try again.", note, basis, lookups, "", readCode);

            var result = FindingVerifier.Verify(parsed.Summary, parsed.Findings, input.Files);
            if (result.Verified.Count == 0)
                return new ClaudeReviewOutcome(result, "", note, basis, lookups, Meta(first), readCode);

            // The second look: a run that did not write the findings tries to show that each one is wrong.
            var checking = FindingCheckPrompts.Build(result.Verified, input.Files, input.Audience);
            var checkPair = new PromptPair(
                checking.SystemPrompt + (guide.Length > 0 ? "\n\n" + guide : ""),
                checking.UserPrompt + "\n" + FindingCheckPrompts.Closing);
            secondLookStarted?.Invoke();
            var (second, _) = await AskAsync(claude, input, checkPair, CheckTimeout, session, checkout, cancellationToken);
            if (second.Success && FindingCheckParser.TryParse(second.Text) is { } checks)
            {
                var checkedResult = FindingChecker.Apply(result, checks);
                return new ClaudeReviewOutcome(checkedResult, "", note, basis, lookups, Meta(first, second), readCode)
                {
                    Check = FindingChecker.Describe(result.Verified.Count, checkedResult.Refuted.Count),
                };
            }

            var why = second.Success ? "its answer could not be read" : (second.ErrorMessage ?? "Claude did not answer").TrimEnd('.');
            return new ClaudeReviewOutcome(result, "", note, basis, lookups, Meta(first, second), readCode)
            {
                Check = "The findings were not checked a second time (" + why + "), so nobody has tried to show that they are wrong.",
                Unchecked = true,
            };
        }
        catch (OperationCanceledException)
        {
            return new ClaudeReviewOutcome(null, "The review was stopped before it finished.", note, basis, lookups, "", readCode);
        }
        catch (Exception ex)
        {
            return new ClaudeReviewOutcome(null, ex.Message, note, basis, lookups, "", readCode);
        }
        finally
        {
            checkout?.Dispose();
        }
    }

    /// <summary>
    /// One run, with its own lookup tools (so each run has its own budget of lookups) and the shared checkout when there is one.
    /// Returns the answer and a line about how the lookups went.
    /// </summary>
    private static async Task<(ClaudeResult Result, string Lookups)> AskAsync(
        IClaudeAssistant claude, ClaudeReviewInput input, PromptPair pair, TimeSpan timeout, PrAssistSession? session, CodeCheckout? checkout,
        CancellationToken cancellationToken)
    {
        var request = new ClaudeRequest(pair.SystemPrompt, pair.UserPrompt)
        {
            Feature = input.Feature,
            Timeout = timeout,
            // The answer is JSON that quotes lines of code: links are filtered per field when it is read (FindingsParser), not in the raw text.
            KeepOnlyGitHubLinks = false,
        };

        PrToolSet? tools = null;
        McpToolHost? host = null;
        string? startFailure = null;
        if (session is not null)
        {
            tools = new PrToolSet(session.Backend);
            host = McpToolHost.TryStart(tools, PrToolSet.ServerName, PrToolSet.QualifiedNames, PrToolSet.MaxCalls + 3, out startFailure);
            if (host is not null)
                request = request with { SystemPrompt = Prompts.WithPrTools(pair, forFindings: true).SystemPrompt, Tools = host.Access };
        }

        if (checkout is not null)
        {
            // The other local clones too, so a change to a contract can be checked against the repositories that use it.
            var clones = ReviewGuides.ClonesToRead(input.ClonesFolder);
            request = request with
            {
                SystemPrompt = request.SystemPrompt + "\n\n" + CodeWorktree.ReviewPromptRules(input.Repo, checkout.Sha, ClaudeCodeAccess.DefaultMaxTurns)
                    + (clones is null ? "" : " " + ReviewGuideText.OtherRepositories(clones)),
                Code = new ClaudeCodeAccess(checkout.Folder) { ReadAlso = clones is null ? Array.Empty<string>() : new[] { clones } },
            };
        }

        var connections = 0;
        ClaudeResult result;
        try
        {
            result = await claude.RunAsync(request, cancellationToken);
        }
        finally
        {
            connections = host?.Connections ?? 0;
            host?.Dispose();
        }

        // Null when the run had no lookup tools (the demo, a pull request that is not in the lists).
        return (result, ToolStatus.Describe(tools is not null, startFailure, connections, tools is null ? null : PrToolSet.Describe(tools.Calls)) ?? "");
    }

    /// <summary>Model, time and cost of the runs together.</summary>
    private static string Meta(params ClaudeResult[] runs)
    {
        var meta = new List<string>();
        var model = runs.Select(r => r.Model).FirstOrDefault(m => m.Length > 0);
        if (model is not null) meta.Add(model);
        meta.Add(runs.Sum(r => r.Duration.TotalSeconds).ToString("0", CultureInfo.InvariantCulture) + " s");
        var cost = runs.Sum(r => r.CostUsd);
        if (cost > 0) meta.Add("$" + cost.ToString("0.00", CultureInfo.InvariantCulture));
        return string.Join(" · ", meta);
    }
}
