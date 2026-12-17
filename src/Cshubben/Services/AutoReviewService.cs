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
/// user and asks), or the user writes such a comment themself on any pull request, Claude reviews the pull request and the result is
/// posted as one comment review with inline comments. This is the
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
            "demo:1", "w3", "acme/api", 388, "Validate webhook signatures", "https://github.com/acme/api/pull/388", "priya",
            AutoReviewState.Posted, 3, "", "", 1, now.AddHours(-9), now.AddHours(-9).AddMinutes(4)));
        store.Put(AutoReviewRecord.Start(DemoTrigger(now), DemoRunning.StartedAt));
        store.Put(new AutoReviewRecord(
            "demo:2", "w9", "acme/web", 874, "Debounce the search box", "https://github.com/acme/web/pull/874", "priya",
            AutoReviewState.Failed, 0, "New commits arrived while Claude was reading, so the review was not posted.", "", 2, now.AddHours(-2), now.AddHours(-2).AddMinutes(6)));
        return store;
    });

    /// <summary>The demo shows a review that is running, so the screenshots show how that looks.</summary>
    private static readonly AutoReviewProgress DemoRunning =
        AutoReviewProgress.Start(DemoTrigger(DateTimeOffset.UtcNow), DateTimeOffset.UtcNow.AddMinutes(-3)) with { Stage = AutoReviewStage.Reviewing };

    private static int _busy;
    private static int _version;
    private static AutoReviewProgress? _running;
    private static HubSnapshot? _lastSnapshot;
    private static readonly object ManualGate = new();
    private static readonly List<AutoReviewTrigger> Manual = new();
    private static DateTimeOffset _mentionsAt = DateTimeOffset.MinValue;
    private static IReadOnlyList<PrMention> _mentions = Array.Empty<PrMention>();

    /// <summary>What was reviewed so far. In memory only in the demo.</summary>
    public static AutoReviewStore Store => StoreLazy.Value;

    /// <summary>The review that is being made right now and the step it is on; null when none is.</summary>
    public static AutoReviewProgress? Running => AppOptions.Demo ? DemoRunning : Volatile.Read(ref _running);

    /// <summary>Raised, on any thread, when a review is asked for, starts, moves to its next step or ends.</summary>
    public static event Action? Changed;

    /// <summary>Goes up with every <see cref="Changed"/>, so the shell can tell that something changed even when <see cref="Running"/> did not.</summary>
    public static int Version => Volatile.Read(ref _version);

    /// <summary>The "Auto-review now" press waiting for this pull request, if any.</summary>
    public static AutoReviewTrigger? RequestedFor(string prId)
    {
        lock (ManualGate) return Manual.FirstOrDefault(t => t.PrId == prId);
    }

    /// <summary>
    /// "Auto-review now": Claude reviews the pull request as soon as no other review is running and posts the result in the user's name, like
    /// any automatic review. Needs writes to GitHub and Claude Code, not the switch or a marked person: the press is the request.
    /// Returns why it cannot be done, or null when it is queued (or already was).
    /// </summary>
    public static string? RequestNow(PullRequest pr)
    {
        try
        {
            var services = AppServices.Current;
            if (services.IsDemo || AppOptions.Demo) return "This is demo data: nothing is reviewed or posted.";
            if (Volatile.Read(ref _lastSnapshot) is not { } snapshot || string.IsNullOrWhiteSpace(snapshot.Viewer))
                return "Wait for the first refresh to finish, then try again.";
            if (services.GitHub is not { } hub) return "Connect GitHub first (Settings > Connections).";
            if (BlockedNow(manual: true) is { } why) return why;

            var now = DateTimeOffset.UtcNow;
            var trigger = new AutoReviewTrigger(
                AutoReviewPlanner.ManualKey(pr.Id, now), AutoReviewTriggerKind.Manual, pr.Id, pr.Repo, pr.Number, pr.Title, pr.Url, snapshot.Viewer, now);
            lock (ManualGate)
            {
                if (Manual.Any(t => t.PrId == pr.Id) || Running?.PrId == pr.Id) return null;
                Manual.Add(trigger);
            }

            RaiseChanged();
            Start(snapshot, services.Settings, hub);
            return null;
        }
        catch (Exception ex)
        {
            return ErrorText.Describe(ex);
        }
    }

    private static AutoReviewTrigger? TakeManual()
    {
        lock (ManualGate)
        {
            if (Manual.Count == 0) return null;
            var next = Manual[0];
            Manual.RemoveAt(0);
            return next;
        }
    }

    private static bool HasManual()
    {
        lock (ManualGate) return Manual.Count > 0;
    }

    /// <summary>Starts a run on the thread pool unless one is going.</summary>
    private static void Start(HubSnapshot snapshot, AppSettings settings, GitHubHubData hub)
    {
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return;
        _ = Task.Run(() => RunAsync(snapshot, settings, hub));
    }

    private static AutoReviewTrigger DemoTrigger(DateTimeOffset now) => new(
        "demo:3", AutoReviewTriggerKind.ReviewRequest, "r3", "acme/api", 401, "Add audit log for role changes",
        "https://github.com/acme/api/pull/401", "priya", now.AddMinutes(-4));

    private static void SetRunning(AutoReviewProgress? running)
    {
        Volatile.Write(ref _running, running);
        RaiseChanged();
    }

    private static void RaiseChanged()
    {
        Interlocked.Increment(ref _version);
        try
        {
            Changed?.Invoke();
        }
        catch (Exception)
        {
            // A listener that fails must not stop the review.
        }
    }

    private static void SetStage(AutoReviewStage stage)
    {
        if (Volatile.Read(ref _running) is { } running && running.Stage != stage) SetRunning(running with { Stage = stage });
    }

    /// <summary>Why nothing can be posted right now, for the settings card; null when all is well or the feature is off.</summary>
    public static string? Blocked(AppSettings settings)
    {
        // Looking for Claude Code touches the disk, and this is asked at every render of the card: only when the answer can matter.
        if (!settings.AutoReview.Enabled || !settings.AllowGitHubWrites)
            return AutoReviewPlanner.Blocked(settings.AutoReview, settings.AllowGitHubWrites, true);
        var claude = IntegrationServices.Claude;
        return AutoReviewPlanner.Blocked(settings.AutoReview, true, claude.IsDemo || claude.IsAvailable);
    }

    /// <summary>Why nothing can be posted, with the automatic review settings as shown (the demo's included); null when nothing blocks.</summary>
    /// <param name="manual">For "Auto-review now", which does not need the switch: what blocks it even while automatic reviews are off.</param>
    public static string? BlockedNow(bool manual = false) =>
        Blocked(AppServices.Current.Settings with { AutoReview = manual ? Favorites.AutoReview with { Enabled = true } : Favorites.AutoReview });

    /// <summary>
    /// Where the automatic review of one pull request stands, for the review queue and the inspector. A list reads
    /// <paramref name="records"/> (<see cref="AutoReviewStore.All"/>) and <paramref name="blocked"/> (<see cref="BlockedNow"/>) once for all its rows.
    /// </summary>
    public static AutoReviewStatus? StatusOf(PullRequest pr, HubSnapshot snapshot, IReadOnlyList<AutoReviewRecord> records, string? blocked) =>
        AutoReviewStatusOf.For(pr, snapshot, Favorites.AutoReview, records, Running, blocked, DateTimeOffset.UtcNow, StartedAt, RequestedFor(pr.Id));

    /// <summary>Call after every successful refresh. Returns at once; the work runs on the thread pool.</summary>
    public static void Tick(HubSnapshot? snapshot, AppSettings settings, bool demo, AppServices services)
    {
        try
        {
            if (demo || snapshot is null) return;
            Volatile.Write(ref _lastSnapshot, snapshot);
            var manual = HasManual();
            if ((!settings.AutoReview.Enabled && !manual) || services.GitHub is not { } hub) return;
            var claude = IntegrationServices.Claude;
            if (claude.IsDemo || !claude.IsAvailable || !settings.AllowGitHubWrites) return;
            // Nobody waits for an automatic one, so it stands back while GitHub's budget is low or used up; a press is waited for.
            if (!manual && !hub.Rest.BackgroundAllowed()) return;
            Start(snapshot, settings, hub);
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
            // A press on "Auto-review now" goes first: the user is waiting for it.
            if (TakeManual() is { } pressed)
            {
                await ReviewAsync(pressed, snapshot, hub).ConfigureAwait(false);
                return;
            }

            if (!settings.AutoReview.Enabled) return;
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
            // After the outcome is recorded, so whoever listens reads the finished record.
            if (Volatile.Read(ref _running) is not null) SetRunning(null);
            // A press that came while this ran does not wait for the next refresh.
            if (HasManual() && Volatile.Read(ref _lastSnapshot) is { } latest) Start(latest, AppServices.Current.Settings, hub);
        }
    }

    private static async Task ReviewAsync(AutoReviewTrigger trigger, HubSnapshot snapshot, GitHubHubData hub)
    {
        // Recorded first: if this cannot be written, nothing is reviewed, because a review nobody remembers could be posted twice.
        var record = AutoReviewRecord.Start(trigger, DateTimeOffset.UtcNow);
        Store.Put(record);
        SetRunning(AutoReviewProgress.Start(trigger, record.At));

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
            SetStage(AutoReviewStage.Reviewing);
            var outcome = await ClaudeReviewRun.RunAsync(input, prompt, ct, () => SetStage(AutoReviewStage.Checking)).ConfigureAwait(false);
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
            var askedForThemself = string.Equals(trigger.AskedBy, snapshot.Viewer, StringComparison.OrdinalIgnoreCase);
            if (!settings.AllowGitHubWrites)
            {
                Finish(record with { State = AutoReviewState.Skipped, Detail = "Writes to GitHub were switched off while Claude was reading.", HeadSha = context.HeadSha });
                return;
            }

            // A press on "Auto-review now" is its own permission; the others need the switch and the mark still to be there.
            if (trigger.Kind != AutoReviewTriggerKind.Manual
                && (!settings.AutoReview.Enabled || (!askedForThemself && !settings.AutoReview.Allows(trigger.AskedBy))))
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

            SetStage(AutoReviewStage.Posting);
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
