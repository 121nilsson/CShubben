using Cshubben.Core.Composition;
using Cshubben.Core.Features.Settings;
using Cshubben.Core.Logic;
using Cshubben.Core.Model;
using Cshubben.Ui;
using Cshubben.Ui.ChangeMaps;
using Cshubben.Ui.Pages;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using static Microsoft.UI.Reactor.Factories;

namespace Cshubben.Services;

/// <summary>Everything a page needs from the shell. Pages read data from here, never from <see cref="AppOptions"/>.</summary>
/// <param name="Snapshot">The current data (an empty snapshot until the first load finishes; see <see cref="Loaded"/>).</param>
/// <param name="Loaded">False while the very first load is still running.</param>
/// <param name="SelectedId">Id of the PR open in the inspector, if any.</param>
/// <param name="Select">Opens a PR in the inspector.</param>
/// <param name="Services">Composition root: writer, secrets, settings store, connection tests.</param>
/// <param name="Settings">Current app settings.</param>
/// <param name="SaveSettings">Persists new settings and re-renders the shell.</param>
/// <param name="Refresh">Reloads the data now.</param>
/// <param name="OpenSettings">Goes to the Settings page (for "fix your token" buttons).</param>
/// <param name="Go">Goes to another page (the Overview queue uses it to open Drift, Errors or Linear).</param>
sealed record PageContext(
    HubSnapshot Snapshot,
    bool Loaded,
    string? SelectedId,
    Action<string> Select,
    AppServices Services,
    AppSettings Settings,
    Action<AppSettings> SaveSettings,
    Action Refresh,
    Action OpenSettings,
    bool CompactRows = false,
    Action<Page>? Go = null);

/// <summary>A count shown next to a sidebar entry.</summary>
sealed record PageBadge(int Count, Tone Tone);

/// <summary>
/// One page in the app. Add a page by adding a value to <see cref="Page"/> and one line to <see cref="PageRegistry.All"/>.
/// </summary>
/// <param name="Id">The page (also what <c>--start</c> accepts).</param>
/// <param name="Section">Sidebar group title. Entries with the same section are grouped in registry order.</param>
/// <param name="Glyph">Segoe Fluent Icons character.</param>
/// <param name="Label">Sidebar text.</param>
/// <param name="Build">Builds the page from the shared context.</param>
/// <param name="Badge">Optional count for the sidebar.</param>
/// <param name="NeedsData">When true the shell shows a loading state until the first snapshot arrived.</param>
/// <param name="Pinned">Pinned entries sit at the bottom of the sidebar, below the spacer.</param>
/// <param name="Visible">Optional switch from the settings. A page that is not visible has no sidebar entry and no palette entry.</param>
sealed record PageDef(
    Page Id,
    string Section,
    string Glyph,
    string Label,
    Func<PageContext, Element> Build,
    Func<PageContext, PageBadge?>? Badge = null,
    bool NeedsData = false,
    bool Pinned = false,
    Func<AppSettings, bool>? Visible = null)
{
    /// <summary>True unless the page has a switch in the settings and it is off.</summary>
    public bool IsVisible(AppSettings settings) => Visible is null || Visible(settings);
}

static class PageRegistry
{
    public static readonly IReadOnlyList<PageDef> All = new List<PageDef>
    {
        new(Page.Overview, "Overview", "", "Overview",
            c => OverviewPage.Build(c.Snapshot, c.SelectedId, c.Select, c.CompactRows, WatchSignals.Current, c.Go),
            OverviewBadge, NeedsData: true),
        new(Page.Feed, "Overview", "", "Feed",
            c => FeedPage.Build(c.Snapshot, c.Select), NeedsData: true),
        new(Page.Notifications, "Overview", "", "Notifications",
            c => Component<NotificationsPage, PageContext>(c),
            _ => NotificationHistory.Store.UnreadCount() is var unread && unread > 0 ? new PageBadge(unread, Tone.Accent) : null),

        new(Page.Mine, "Pull requests", "", "My PRs",
            c => PrListPages.Mine(c.Snapshot, c.SelectedId, c.Select, c.CompactRows),
            c => new PageBadge(c.Snapshot.Authored.Count, Tone.Neutral), NeedsData: true),
        new(Page.Reviews, "Pull requests", "", "Review queue",
            c => PrListPages.Reviews(c.Snapshot, c.SelectedId, c.Select, c.CompactRows),
            c => new PageBadge(WaitingOnYou(c.Snapshot), Tone.Accent), NeedsData: true),
        new(Page.AutoReviews, "Pull requests", "", "Auto reviews",
            AutoReviewsPage.Build, AutoReviewsPage.Badge, Visible: AutoReviewsPage.Visible),

        new(Page.Review, "Pull requests", "\uE943", "Code review", BuildReview),
        new(Page.ChangeMap, "Pull requests", "\uE81E", "Change map",
            c => Component<ChangeMapPage, PageContext>(c).WithKey("changemap-" + (c.SelectedId ?? AppOptions.SelectedPr ?? "none"))),

        new(Page.Drift, "Workspace", "\uE898", "Drift",
            c => Component<DriftPage, PageContext>(c)),
        new(Page.Errors, "Workspace", "", "Errors",
            ErrorsPage.Build, ErrorsPage.Badge, Visible: s => s.Errors.Enabled),
        new(Page.Linear, "Workspace", "", "Linear",
            ctx => LinearPage.Build(ctx.Snapshot, null, ctx.Select, ctx.OpenSettings)),
        new(Page.Notes, "Workspace", "", "Notes",
            _ => Component<NotesPage>()),
        new(Page.Stats, "Workspace", "", "Stats",
            ctx => Component<StatsPageHost, PageContext>(ctx)),

        new(Page.Claude, "Workspace", "\uE8BD", "Claude",
            c => Component<DigestPage, PageContext>(c)),

        new(Page.Settings, "", "", "Settings",
            c => Component<SettingsPage, PageContext>(c), Pinned: true),
    };

    private static GitHubReviewData? _liveReview;

    /// <summary>Code review page for the selected PR (or the first review request). Keyed by PR so state resets per PR.</summary>
    private static Element BuildReview(PageContext c)
    {
        ReviewPage.Snapshot = c.Snapshot;
        ReviewPage.PullRequestId = c.SelectedId ?? AppOptions.SelectedPr;
        ReviewPage.InitialFile = null;
        ReviewPage.OpenSettings = c.OpenSettings;
        if (c.Services.GitHub is { } hub)
        {
            // Writes are refused (not simulated) until the user opts in from Settings, so nothing is sent by accident
            // and nothing is reported as sent that was not.
            _liveReview ??= new GitHubReviewData(hub.Rest, hub.GraphQl, hub.Writer) { DryRun = true };
            _liveReview.DryRun = !c.Services.Settings.AllowGitHubWrites;
            ReviewPage.Data = _liveReview;
        }

        return Component<ReviewPage>().WithKey(ReviewPage.PullRequestId ?? "none");
    }

    public static PageDef? Find(Page id)
    {
        foreach (var def in All)
            if (def.Id == id) return def;
        return null;
    }

    /// <summary>Review-queue entries that need the viewer: not reviewed yet, or updated since the review.</summary>
    /// <summary>The Overview badge: how many rows the "Do next" queue shows (snoozed ones left out), red when something in it is broken for others.</summary>
    public static PageBadge? OverviewBadge(PageContext c)
    {
        var now = DateTimeOffset.UtcNow;
        var queue = QueueSnoozes.Store.Filter(NeedsYouQueue.Build(c.Snapshot, WatchSignals.Current, c.Snapshot.At), now);
        if (queue.Count == 0) return null;
        return new PageBadge(queue.Count, queue.Any(i => i.Tone == Tone.Danger) ? Tone.Danger : Tone.Warning);
    }

    public static int WaitingOnYou(HubSnapshot snap) => OverviewModel.Compute(snap).ReviewsForYou.Count;
}
