using Cshubben.Core.Features.Claude;
using Cshubben.Core.Features.Errors;
using Cshubben.Core.Features.Notes;
using Cshubben.Core.Features.Settings;
using Cshubben.Ui.Assist;

namespace Cshubben.Services;

/// <summary>
/// The automatic first look at an application that starts to spike. It gathers the same evidence as the Errors page (spike timeline,
/// the application's errors, deployments, the log lines around the main error), asks Claude for a short structured answer with a cheap
/// model and no tools, and keeps it in <see cref="Store"/>. Once per application, error and deployment. Never throws; null means "no triage".
/// </summary>
static class ErrorTriageService
{
    private static readonly Lazy<ErrorTriageStore> StoreLazy =
        new(() => new ErrorTriageStore(ErrorTriageStore.DefaultPath(AppPaths.DataDirectory)));

    /// <summary>The triages made so far and what the user said about them.</summary>
    public static ErrorTriageStore Store => StoreLazy.Value;

    /// <summary>How long the toast waits for a triage before it is shown without one.</summary>
    public static readonly TimeSpan ToastWait = TimeSpan.FromSeconds(60);

    public static async Task<ErrorTriage?> RunAsync(
        AppServices services, ErrorsSettings errors, IErrorSource source, string sourceKey, ErrorsSnapshot snapshot, AppSpike spike, CancellationToken cancellationToken)
    {
        try
        {
            var claude = IntegrationServices.Claude;
            if (claude.IsDemo || !claude.IsAvailable) return null;

            var now = DateTimeOffset.UtcNow;
            var window = snapshot.Window;

            var groups = await PageCaches.ErrorGroups.GetAsync(
                ErrorsServices.GroupsKey(sourceKey, spike.App), PageCaches.ErrorsTtl, () => source.LoadGroupsAsync(spike.App, cancellationToken)).ConfigureAwait(false);
            var complete = GroupSampling.IsComplete(groups, source.LineLimit);
            var top = ErrorTriageSelection.Pick(groups, window, now, complete);
            if (top is null) return null;

            var deploys = await ErrorsServices.DeploysAsync(services, errors, sourceKey, spike.App, source.IsDemo, cancellationToken).ConfigureAwait(false);
            var lastWeek = await ErrorsServices.LastWeekAsync(source, sourceKey, window, cancellationToken).ConfigureAwait(false);

            var onset = SpikeOnset.Find(spike.Counts, window);
            var spikeLink = onset is { } began ? DeployCorrelation.Link(deploys, began, DeployCorrelation.SpikeWindow, window.Step) : null;
            var firstSeen = DeployCorrelation.FirstSeenLink(deploys, top, window, complete);
            var weekly = WeeklyBaseline.Compare(spike, window, lastWeek);
            var weeklyLine = lastWeek is { LogsReachBack: false } ? WeeklyBaseline.Unavailable : WeeklyBaseline.Line(weekly);

            // Once per application, error and deployment: the deployment that lines up with the spike, else the one that was running.
            var suspect = spikeLink?.Deploy.Sha ?? firstSeen?.Deploy.Sha ?? DeployCorrelation.Before(deploys, now)?.Sha;
            var key = ErrorTriageKey.For(spike.App, top.Key, suspect);
            if (Store.Find(key) is { } known) return known.Triage;

            var evidence = new ErrorEvidence(spike, window, onset, spikeLink, weeklyLine, complete, groups, deploys)
                .ForGroup(GroupStatuses.Of(top, window, now, complete), firstSeen);
            if (top.Samples is { Count: > 0 } samples)
                evidence = evidence with { LogContext = await ErrorsServices.LogContextAsync(services, errors, spike.App, samples[0], cancellationToken).ConfigureAwait(false) };
            if (SuspectCommits.When(top, evidence.Status, onset, firstSeen) is { } suspectsAt)
                evidence = evidence with { Suspects = await ErrorLoop.SuspectsAsync(services, errors, spike.App, top, suspectsAt, deploys, source.IsDemo).ConfigureAwait(false) };

            var prompt = ErrorTriagePrompts.Build(spike.App, top, evidence, now, Store.Examples(spike.App));
            var request = new ClaudeRequest(prompt.SystemPrompt, prompt.UserPrompt)
            {
                Feature = ClaudeFeature.ErrorTriage,
                Timeout = TimeSpan.FromSeconds(90),
                KeepOnlyGitHubLinks = false,
            };

            var result = await claude.RunAsync(request, cancellationToken).ConfigureAwait(false);
            if (!result.Success) return null;

            var triage = ErrorTriageParser.TryParse(result.Text, spike.App, top.Key, DateTimeOffset.UtcNow, result.Model);
            if (triage is null) return null;

            Store.Add(new TriageRecord(key, triage));
            return triage;
        }
        catch (Exception)
        {
            // A convenience on top of the toast: the spike is reported either way.
            return null;
        }
    }
}
