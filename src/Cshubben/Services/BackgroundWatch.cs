using Cshubben.Core.Composition;
using Cshubben.Core.Features.Errors;
using Cshubben.Core.Features.Notifications;
using Cshubben.Core.Features.Pipeline;
using Cshubben.Core.Features.Settings;
using Cshubben.Core.Model;
using Cshubben.Ui.Assist;

namespace Cshubben.Services;

/// <summary>
/// Looks at Drift (important repos only), the error logs and Linear in the background, so a red main branch, a failed deployment,
/// an error spike, a newly assigned issue or an out-of-sync pull request can raise a toast even when those pages are closed.
/// Called at every refresh attempt, also one that failed or was skipped: error logs and Linear are not GitHub, so they are
/// still watched while GitHub is down, rate limited or rejects the token (<see cref="WatchSchedule"/>).
/// Throttled, one check at a time per source, and it never throws. The first check after start is a baseline and shows nothing.
/// The Linear result also fills the page cache, so the Linear page opens at once.
/// </summary>
static class BackgroundWatch
{
    private const int MaxDriftRepos = 8;
    private const int MaxTriagePerCheck = 2;

    private static int _driftBusy;
    private static int _linearBusy;
    private static int _errorsBusy;
    private static DateTimeOffset _errorsAt = DateTimeOffset.MinValue;
    private static IReadOnlyList<WatchedErrorSpike>? _errorsBefore;
    private static IReadOnlyList<WatchedNewError>? _newErrorsBefore;

    /// <summary>A kind of error first seen this recently (and not in the days before) is reported as new.</summary>
    public static readonly TimeSpan NewErrorWithin = TimeSpan.FromHours(1);
    private static string _errorsKey = "";
    private static DateTimeOffset _driftAt = DateTimeOffset.MinValue;
    private static DateTimeOffset _linearAt = DateTimeOffset.MinValue;
    private static IReadOnlyList<WatchedRepoState>? _driftBefore;
    private static WatchedLinear? _linearBefore;

    /// <summary>
    /// Call at every refresh attempt. <paramref name="snapshot"/> is the latest one there is (null before the first load) and
    /// <paramref name="gitHubReachable"/> is false when the refresh failed or is paused. Returns at once; the checks run on the thread pool.
    /// </summary>
    public static void Tick(HubSnapshot? snapshot, AppSettings settings, bool demo, AppServices? services = null, bool gitHubReachable = true)
    {
        try
        {
            if (demo || !settings.Notifications || !NotificationsHub.IsLive) return;
            var prefs = NotificationsHub.Effective(settings, NotificationsHub.Prefs);
            var now = DateTimeOffset.UtcNow;
            var wants = new WatchWants(
                prefs.MainRed || prefs.DeployFailed,
                (prefs.ErrorSpike || prefs.NewError) && services is not null && settings.Errors.Enabled,
                prefs.LinearAssigned || prefs.LinearOutOfSync);
            // Nobody waits for the Drift check, so it also stands back while GitHub's budget is low or used up.
            var gitHubOpen = gitHubReachable && (services?.GitHub?.Rest.BackgroundAllowed() ?? true);
            var due = WatchSchedule.Due(now, new WatchLast(_driftAt, _errorsAt, _linearAt), wants, gitHubOpen, snapshot is not null);

            if (due.Drift)
            {
                var repos = ImportantRepos(settings);
                if (repos.Count > 0 && Interlocked.CompareExchange(ref _driftBusy, 1, 0) == 0)
                {
                    _driftAt = now;
                    _ = Task.Run(() => CheckDriftAsync(repos, settings));
                }
            }

            if (due.Errors && services is not null
                && ErrorsServices.SourceFor(services, settings.Errors) is { } errors
                && Interlocked.CompareExchange(ref _errorsBusy, 1, 0) == 0)
            {
                _errorsAt = now;
                _ = Task.Run(() => CheckErrorsAsync(errors.Source, errors.Key, settings, services, prefs.NewError));
            }

            if (due.Linear && snapshot is not null && Interlocked.CompareExchange(ref _linearBusy, 1, 0) == 0)
            {
                _linearAt = now;
                _ = Task.Run(() => CheckLinearAsync(snapshot, settings));
            }
        }
        catch (Exception)
        {
            // A convenience; never break refreshing.
        }
    }

    /// <summary>Important repos that are valid and not muted, at most <see cref="MaxDriftRepos"/>.</summary>
    public static IReadOnlyList<string> ImportantRepos(AppSettings settings) =>
        settings.ImportantRepos
            .Where(r => RepoList.IsRepo(r) && !RepoList.IsMuted(settings, r))
            .Take(MaxDriftRepos)
            .ToList();

    private static async Task CheckDriftAsync(IReadOnlyList<string> repos, AppSettings settings)
    {
        try
        {
            var data = PipelineServices.Data;
            if (data.IsDemo) return;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var activities = await data.GetDriftAsync(repos, timeout.Token).ConfigureAwait(false);
            // A repo that could not be read keeps its last known state, so main turning red while it was unreadable is still reported.
            var state = WatchDiff.KeepUnread(_driftBefore, WatchSources.FromDrift(DriftReport.Build(activities, DateTimeOffset.UtcNow)), repos);
            WatchSignals.SetRepos(state);
            var events = WatchDiff.Drift(_driftBefore, state);
            _driftBefore = state;
            NotificationsHub.OnExtra(events, settings);
        }
        catch (Exception)
        {
            // Try again at the next refresh.
        }
        finally
        {
            Interlocked.Exchange(ref _driftBusy, 0);
        }
    }

    /// <summary>
    /// Reads the error counts (the same data and cache as the Errors page, so it opens at once) and reports applications that began
    /// to spike, and kinds of error first seen in the latest hour that the logs did not show in the days before (when
    /// <paramref name="newErrors"/>). Only a saved sign-in is used, so a background check never opens a browser. The first check is a baseline.
    /// </summary>
    private static async Task CheckErrorsAsync(IErrorSource source, string key, AppSettings settings, AppServices services, bool newErrors)
    {
        try
        {
            // A different source or other settings is a new baseline, not a change.
            if (!string.Equals(_errorsKey, key, StringComparison.Ordinal))
            {
                _errorsBefore = null;
                _newErrorsBefore = null;
                _errorsKey = key;
            }

            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
                var snapshot = await PageCaches.Errors.GetAsync(key, PageCaches.ErrorsTtl, () => source.LoadAsync(timeout.Token)).ConfigureAwait(false);
                var state = WatchSources.FromErrors(snapshot);
                WatchSignals.SetSpikes(state);
                var events = WatchDiff.Errors(_errorsBefore, state, DateTimeOffset.UtcNow);
                _errorsBefore = state;
                if (events.Count > 0 && settings.Errors.AutoTriage) events = await AddTriageAsync(events, snapshot, source, key, settings, services).ConfigureAwait(false);
                NotificationsHub.OnExtra(events, settings);
            }
            catch (Exception)
            {
                // Not signed in, offline or the service is down: try again later. Keep the last state, so an outage is not a new spike.
            }

            if (newErrors)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
                await CheckNewErrorsAsync(source, settings, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // A convenience; never break the next check.
        }
        finally
        {
            Interlocked.Exchange(ref _errorsBusy, 0);
        }
    }

    /// <summary>
    /// Reports kinds of error that are new (see <see cref="IErrorSource.LoadNewSignaturesAsync"/>). Separate from the spike check, so a
    /// workspace that refuses this query still gets spike toasts. Keeps the last state when it fails, so an outage is not news.
    /// </summary>
    private static async Task CheckNewErrorsAsync(IErrorSource source, AppSettings settings, CancellationToken cancellationToken)
    {
        try
        {
            var found = await source.LoadNewSignaturesAsync(NewErrorWithin, cancellationToken).ConfigureAwait(false);
            var state = WatchSources.FromNewErrors(found, DateTimeOffset.UtcNow);
            var events = WatchDiff.NewErrors(_newErrorsBefore, state);
            _newErrorsBefore = state;
            NotificationsHub.OnExtra(events, settings);
        }
        catch (Exception)
        {
            // Not signed in, a query the workspace refuses, or too slow: try again at the next check.
        }
    }

    /// <summary>
    /// Gives each new spike toast Claude's first look, when it is switched on. At most <see cref="MaxTriagePerCheck"/> per check, each given
    /// <see cref="ErrorTriageService.ToastWait"/>; a spike without an answer is reported as it was. The triage is kept either way, so the
    /// Errors page shows it even when the toast did not wait for it.
    /// </summary>
    private static async Task<IReadOnlyList<Cshubben.Core.Features.Notifications.NotificationEvent>> AddTriageAsync(
        IReadOnlyList<Cshubben.Core.Features.Notifications.NotificationEvent> events,
        ErrorsSnapshot snapshot, IErrorSource source, string key, AppSettings settings, AppServices services)
    {
        var result = new List<Cshubben.Core.Features.Notifications.NotificationEvent>(events.Count);
        var done = 0;
        foreach (var e in events)
        {
            var spike = e.Kind == Cshubben.Core.Features.Notifications.NotificationKind.ErrorSpike && done < MaxTriagePerCheck
                ? snapshot.Apps.FirstOrDefault(a => string.Equals(a.App, e.PrId, StringComparison.OrdinalIgnoreCase))
                : null;
            if (spike is null)
            {
                result.Add(e);
                continue;
            }

            done++;
            using var wait = new CancellationTokenSource(ErrorTriageService.ToastWait);
            var triage = await ErrorTriageService.RunAsync(services, settings.Errors, source, key, snapshot, spike, wait.Token).ConfigureAwait(false);
            result.Add(triage is null ? e : e with { Title = e.Title + "\n" + ErrorTriageText.ToastLine(triage) });
        }

        return result;
    }

    private static async Task CheckLinearAsync(HubSnapshot snapshot, AppSettings settings)
    {
        try
        {
            var data = IntegrationServices.Linear;
            if (!data.IsConnected || data.IsDemo) return;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var board = await data.LoadAsync(snapshot, timeout.Token).ConfigureAwait(false);
            PageCaches.Linear.Set(PageKeys.Linear(snapshot.Viewer, false), board);
            var state = WatchSources.FromLinear(board.Issues, board.RecentlyDone, board.Prs);
            WatchSignals.SetLinear(state);
            var events = WatchDiff.Linear(_linearBefore, state);
            _linearBefore = state;
            NotificationsHub.OnExtra(events, settings);
        }
        catch (Exception)
        {
            // Try again at the next refresh.
        }
        finally
        {
            Interlocked.Exchange(ref _linearBusy, 0);
        }
    }
}
