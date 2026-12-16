using Cshubben.Core.Composition;
using Cshubben.Core.Data;
using Cshubben.Core.Features.AutoReview;
using Cshubben.Core.Features.Claude;
using Cshubben.Core.Features.Errors;
using Cshubben.Core.Features.GitHub;
using Cshubben.Core.Features.Notes;
using Cshubben.Core.Features.Notifications;
using Cshubben.Core.Features.Review;
using Cshubben.Core.Features.Settings;
using Cshubben.Core.Model;
using Cshubben.Ui.Assist;

namespace Cshubben.Services;

/// <summary>
/// Automatic reviews: when a marked favourite asks for the user's review (a personal review request, or a comment that mentions the
/// user and asks), Claude reviews the pull request and the result is posted as one comment review with inline comments. This is the
/// only place where the app posts to GitHub without a button press, so it does nothing unless the feature is on, writes to GitHub
/// are allowed and Claude Code is installed; it never approves or requests changes; every posted review says that it is automatic.
/// Called at every refresh. One review at a time, never throws, and every request is recorded before any work starts so the same
/// request cannot give two reviews.
/// </summary>
static class AutoReviewService
{
    /// <summary>How often GitHub is asked for pull requests that mention the user.</summary>
    public static readonly TimeSpan MentionEvery = TimeSpan.FromMinutes(2);

    /// <summary>The mention search never looks further back than this, however long the feature has been on.</summary>
    public static readonly TimeSpan MentionLookback = TimeSpan.FromDays(7);

    private static readonly TimeSpan ReviewTimeout = TimeSpan.FromMinutes(25);
    private static readonly DateTimeOffset StartedAt = DateTimeOffset.UtcNow;

    private static readonly Lazy<AutoReviewStore> StoreLazy = new(() =>
    {
        if (!AppOptions.Demo) return new AutoReviewStore(AutoReviewStore.DefaultPath(AppPaths.DataDirectory));

        // The demo shows what the list looks like; nothing is read from or written to disk.
        var store = new AutoReviewStore(null);
        var now = DateTimeOffset.UtcNow;
        store.Put(new AutoReviewRecord(
            "demo:1", "r3", "acme/api", 401, "Add audit log for role changes", "https://github.com/acme/api/pull/401", "priya",
            AutoReviewState.Posted, 3, "", "", 1, now.AddHours(-9), now.AddHours(-9).AddMinutes(4)));
        store.Put(new AutoReviewRecord(
            "demo:2", "w9", "acme/web", 874, "Debounce the search box", "https://github.com/acme/web/pull/874", "priya",
            AutoReviewState.Failed, 0, "New commits arrived while Claude was reading, so the review was not posted.", "", 2, now.AddHours(-2), now.AddHours(-2).AddMinutes(6)));
        return store;
    });

    private static int _busy;
    private static DateTimeOffset _mentionsAt = DateTimeOffset.MinValue;
    private static IReadOnlyList<PrMention> _mentions = Array.Empty<PrMention>();

    /// <summary>What was reviewed so far. In memory only in the demo.</summary>
    public static AutoReviewStore Store => StoreLazy.Value;

    /// <summary>True while a review is being made.</summary>
    public static bool IsBusy => Volatile.Read(ref _busy) != 0;

    /// <summary>Why nothing can be posted right now, for the settings card; null when all is well or the feature is off.</summary>
    public static string? Blocked(AppSettings settings)
    {
        // Looking for Claude Code touches the disk, and this is asked at every render of the card: only when the answer can matter.
        if (!settings.AutoReview.Enabled || !settings.AllowGitHubWrites)
            return AutoReviewPlanner.Blocked(settings.AutoReview, settings.AllowGitHubWrites, true);
        var claude = IntegrationServices.Claude;
        return AutoReviewPlanner.Blocked(settings.AutoReview, true, claude.IsDemo || claude.IsAvailable);
    }

    /// <summary>Call after every successful refresh. Returns at once; the work runs on the thread pool.</summary>
    public static void Tick(HubSnapshot? snapshot, AppSettings settings, bool demo, AppServices services)
    {
        try
        {
            if (demo || snapshot is null || !settings.AutoReview.Enabled || services.GitHub is not { } hub) return;
            var claude = IntegrationServices.Claude;
            if (claude.IsDemo || !claude.IsAvailable) return;
            if (AutoReviewPlanner.Blocked(settings.AutoReview, settings.AllowGitHubWrites, true) is not null) return;
            // Nobody waits for this, so it stands back while GitHub's budget is low or used up.
            if (!hub.Rest.BackgroundAllowed()) return;
            if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return;
            _ = Task.Run(() => RunAsync(snapshot, settings, hub));
        }
        catch (Exception)
        {
            // Never break refreshing.
        }
    }

    private static async Task RunAsync(HubSnapshot snapshot, AppSettings settings, GitHubHubData hub)
    {
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (now - _mentionsAt >= MentionEvery)
            {
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                    var since = settings.AutoReview.Since ?? StartedAt;
                    if (now - since > MentionLookback) since = now - MentionLookback;
                    var data = await hub.GraphQl.QueryAsync(MentionSearch.Query, MentionSearch.Variables(snapshot.Viewer, since), true, timeout.Token).ConfigureAwait(false);
                    _mentions = MentionSearch.Parse(data);
                    _mentionsAt = now;
                }
                catch (Exception)
                {
                    // Offline, rate limited or too slow: the review requests in the snapshot are still answered, and this is tried again.
                }
            }

            var triggers = AutoReviewPlanner.Plan(snapshot, _mentions, settings.AutoReview, Store.All(), now, StartedAt);
            if (triggers.Count == 0) return;

            // One per refresh: the next one starts when this one is done and the lists were read again.
            await ReviewAsync(triggers[0], snapshot, hub).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // A convenience; the request stays recorded as started and is tried once more later.
        }
        finally
        {
            Interlocked.Exchange(ref _busy, 0);
        }
    }

    private static async Task ReviewAsync(AutoReviewTrigger trigger, HubSnapshot snapshot, GitHubHubData hub)
    {
        // Recorded first: if this cannot be written, nothing is reviewed, because a review nobody remembers could be posted twice.
        var record = AutoReviewRecord.Start(trigger, DateTimeOffset.UtcNow);
        Store.Put(record);

        string failure;
        try
        {
            using var timeout = new CancellationTokenSource(ReviewTimeout);
            var ct = timeout.Token;
            var review = new GitHubReviewData(hub.Rest, hub.GraphQl, hub.Writer) { DryRun = true };
            var target = new ReviewTarget(trigger.PrId, trigger.Repo, trigger.Number, trigger.Url, trigger.Title);

            var context = await review.GetContextAsync(target, ct).ConfigureAwait(false);
            var diff = await review.GetPullRequestFilesAsync(target, ct).ConfigureAwait(false);
            if (diff.Files.Count == 0)
            {
                Finish(record with { State = AutoReviewState.Failed, Detail = "The pull request has no diff to review.", HeadSha = context.HeadSha });
                return;
            }

            var settings = AppServices.Current.Settings;
            var pr = snapshot.Find(trigger.PrId) ?? new PullRequest(
                trigger.PrId, PrRole.ReviewRequested, trigger.Repo, trigger.Number, trigger.Title, trigger.Url, "", false,
                trigger.At, trigger.At, 0, 0, diff.Files.Count, ReviewDecision.None, CiState.Unknown, MergeState.Unknown, 0, 0, "", context.Description);

            var input = new ClaudeReviewInput(
                pr, trigger.Repo, trigger.Number, trigger.Title, context.Description, diff.Files, context.HeadSha,
                WithCode: CodeWorktree.IsCommit(context.HeadSha) && CodeCheckout.Available(settings.ClonesFolder, trigger.Repo),
                settings.ClonesFolder, ClaudeFeature.AutoReview, CodeOptional: true);
            var prompt = ClaudeReviewRun.Prompt(input);
            var outcome = await ClaudeReviewRun.RunAsync(input, prompt, ct).ConfigureAwait(false);
            if (outcome.Result is not { } result)
            {
                Finish(record with { State = AutoReviewState.Failed, Detail = outcome.Error, HeadSha = context.HeadSha });
                return;
            }

            // Nobody reads an automatic review before it is posted, so findings that were not checked a second time are not posted at all.
            if (outcome.Unchecked)
            {
                Finish(record with { State = AutoReviewState.Failed, Detail = "Claude's findings could not be checked a second time, so nothing was posted.", HeadSha = context.HeadSha });
                return;
            }

            // The review took minutes. Post only if it is still wanted and still about the code that is there.
            settings = AppServices.Current.Settings;
            if (!settings.AutoReview.Enabled || !settings.AllowGitHubWrites || !settings.AutoReview.Allows(trigger.AskedBy))
            {
                Finish(record with { State = AutoReviewState.Skipped, Detail = "Automatic reviews were switched off while Claude was reading.", HeadSha = context.HeadSha });
                return;
            }

            var after = await review.GetContextAsync(target, ct).ConfigureAwait(false);
            if (!string.Equals(after.HeadSha, context.HeadSha, StringComparison.OrdinalIgnoreCase))
            {
                Finish(record with { State = AutoReviewState.Failed, Detail = "New commits arrived while Claude was reading, so the review was not posted.", HeadSha = context.HeadSha });
                return;
            }

            var comments = result.Verified
                .Select(f => new PendingComment(Guid.NewGuid().ToString("N"), f.Path, f.Line, f.Side, null, FindingText.CommentBody(f), DateTimeOffset.UtcNow))
                .ToList();

            review.DryRun = false;
            try
            {
                var body = AutoReviewText.Body(result.Summary, comments.Count, trigger.AskedBy, snapshot.Viewer, outcome.Note);
                await review.SubmitReviewAsync(target, Cshubben.Core.Features.Review.ReviewVerdict.Comment, body, comments, null, ct).ConfigureAwait(false);
            }
            catch (GitHubException) when (comments.Count > 0)
            {
                // GitHub answered and refused (a line it will not take a comment on refuses the whole review, so nothing was posted):
                // the same points go into the text instead. A network failure is not retried here: the review may have arrived.
                var written = result.Verified.Select(f => FindingText.CommentBody(f) + "\n\n`" + FindingText.Where(f) + "`").ToList();
                var body = AutoReviewText.Body(result.Summary, 0, trigger.AskedBy, snapshot.Viewer, outcome.Note, written);
                await review.SubmitReviewAsync(target, Cshubben.Core.Features.Review.ReviewVerdict.Comment, body, Array.Empty<PendingComment>(), null, ct).ConfigureAwait(false);
            }

            Finish(record with { State = AutoReviewState.Posted, Comments = comments.Count, HeadSha = context.HeadSha });
            return;
        }
        catch (OperationCanceledException)
        {
            failure = "It took too long and was stopped.";
        }
        catch (Exception ex)
        {
            failure = ErrorText.Describe(ex);
        }

        Finish(record with { State = AutoReviewState.Failed, Detail = failure });
    }

    /// <summary>Keeps the outcome and tells the user. A second failure of the same request is the last word on it, so only that one is announced.</summary>
    private static void Finish(AutoReviewRecord record)
    {
        var done = record with { At = DateTimeOffset.UtcNow };
        try
        {
            Store.Put(done);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The "started" record is on disk, which is enough to keep this request from being answered twice in a row.
        }

        var detail = done.State switch
        {
            AutoReviewState.Posted => AutoReviewText.PostedDetail(done.Comments, done.AskedBy),
            AutoReviewState.Failed when done.Attempts >= AutoReviewPlanner.MaxAttempts => AutoReviewText.FailedDetail(done.AskedBy, done.Detail),
            _ => null,
        };
        if (detail is null) return;

        NotificationsHub.OnExtra(
            new[]
            {
                new NotificationEvent(
                    "auto-review:" + done.Key + ":" + done.State, NotificationKind.AutoReview, done.PrId, done.Repo, done.Number, done.Title, done.Url, detail),
            },
            AppServices.Current.Settings);
    }
}
