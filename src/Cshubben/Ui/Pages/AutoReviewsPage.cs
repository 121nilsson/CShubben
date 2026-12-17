using System.Globalization;
using Cshubben.Core.Composition;
using Cshubben.Core.Features.AutoReview;
using Cshubben.Core.Features.Settings;
using Cshubben.Core.Logic;
using Cshubben.Core.Shared;
using Cshubben.Services;
using Cshubben.Ui.Assist;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Layout;
using Microsoft.UI.Xaml;
using static Microsoft.UI.Reactor.Factories;

namespace Cshubben.Ui.Pages;

/// <summary>
/// The log of automatic reviews: what Claude reviewed and posted in the user's name, day by day, with why a review was not posted.
/// The running review sits on top. A plain function of the record of reviews; the shell re-renders it when a review starts, moves on or ends.
/// </summary>
static class AutoReviewsPage
{
    public static Element Build(PageContext c)
    {
        var now = DateTimeOffset.UtcNow;
        var auto = Favorites.AutoReview;
        var records = AutoReviewService.Store.All();
        var running = AutoReviewService.Running;
        var blocked = AutoReviewService.BlockedNow();
        // The running review has its own card on top; its "started" record would only repeat it.
        var days = AutoReviewLog.ByDay(records.Where(r => running is null || r.Key != running.Key), now, TimeZoneInfo.Local);

        var who = auto.People.Count == 0
            ? "Nobody is marked yet, so only your own \"review, please\" comments start one."
            : "May ask: " + string.Join(", ", auto.People.Select(p => "@" + p.Login)) + ".";
        var state = auto.Enabled
            ? "On. " + AutoReviewPlanner.UsedToday(records, now).ToString(CultureInfo.InvariantCulture) + " of "
              + auto.MaxPerDay.ToString(CultureInfo.InvariantCulture) + " used in the last 24 hours. " + who
            : "Off: nothing is reviewed automatically. Switch it on under Settings > Reviews.";

        var top = Card(VStack(10,
            Grid(
                columns: [GridSize.Star(), GridSize.Auto],
                rows: [GridSize.Auto],
                VStack(4,
                    BodyStrong(AutoReviewLog.SummaryText(AutoReviewLog.Summary(records, now))),
                    Kit.Muted(state).TextWrapping()).Grid(column: 0),
                Button("Settings", () => { SettingsPage.ShowTab(SettingsTab.Reviews); c.OpenSettings(); })
                    .VAlign(VerticalAlignment.Top).Margin(12, 0, 0, 0).AutomationName("Automatic review settings").Grid(column: 1)),
            auto.Enabled && blocked is not null ? Parts.Banner("Nothing will be posted", blocked, Tone.Warning) : null));

        var sections = new List<Element> { Kit.PageHeader("Automatic reviews", "What Claude reviewed and posted in your name, newest first"), top.Margin(0, 0, 0, 12) };
        if (running is not null) sections.Add(RunningCard(running, now, c).Margin(0, 0, 0, 12));

        if (days.Count == 0 && running is null)
        {
            sections.Add(Card(VStack(6,
                BodyStrong("No automatic reviews yet"),
                Kit.Muted("When a marked favourite asks for your review, or you write \"@you review, please\" on a pull request, Claude reviews it and "
                    + "the review shows up here: what was posted, how many comments, and why one was not posted.").TextWrapping())));
        }

        foreach (var day in days)
        {
            sections.Add(Card(FlexColumn(
                Kit.Heading2(day.Label, day.Records.Count).Margin(0, 0, 0, 8),
                VStack(0, day.Records.Select(r => Row(r, now, c).WithKey(r.Key)).ToArray()).Margin(-12, 0, -12, 0))).Margin(0, 0, 0, 12).WithKey(day.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
        }

        return ScrollView(Kit.Capped(FlexColumn(sections.ToArray()).FlexPadding(24, 16)));
    }

    /// <summary>The sidebar count: 1 while a review is running, so the user sees that Claude is at work.</summary>
    public static PageBadge? Badge(PageContext c) => AutoReviewService.Running is null ? null : new PageBadge(1, Tone.Accent);

    /// <summary>The page is listed once automatic reviews are on, or when there are reviews to look back on.</summary>
    public static bool Visible(AppSettings settings) =>
        settings.AutoReview.Enabled || Favorites.AutoReview.Enabled || AutoReviewService.Store.Recent(1).Count > 0;

    private static Element RunningCard(AutoReviewProgress running, DateTimeOffset now, PageContext c)
    {
        var what = running.Repo + " #" + running.Number.ToString(CultureInfo.InvariantCulture);
        return Card(Grid(
            columns: [GridSize.Px(28), GridSize.Star(), GridSize.Auto],
            rows: [GridSize.Auto],
            ProgressRing().IsActive().Width(18).Height(18).VAlign(VerticalAlignment.Center).Grid(column: 0),
            VStack(2,
                TextBlock(what + "  " + running.Title).SemiBold().TextTrimming(TextTrimming.CharacterEllipsis),
                Kit.Muted("@" + running.AskedBy + " asked · " + AutoReviewText.RunningLine(running, now)).TextWrapping()).Grid(column: 1),
            Actions(running.PrId, running.Url, what, c).VAlign(VerticalAlignment.Center).Margin(12, 0, 0, 0).Grid(column: 2)));
    }

    /// <summary>One review: what, who asked and when, the outcome, the full reason when it was not posted, and the commit it read.</summary>
    private static Element Row(AutoReviewRecord record, DateTimeOffset now, PageContext c)
    {
        var what = record.Repo + " #" + record.Number.ToString(CultureInfo.InvariantCulture);
        var (word, tone) = record.State switch
        {
            AutoReviewState.Posted => ("Posted", Tone.Success),
            AutoReviewState.Failed => ("Not posted", Tone.Warning),
            AutoReviewState.Skipped => ("Skipped", Tone.Neutral),
            _ => ("Did not finish", Tone.Warning),
        };
        var comments = record.State != AutoReviewState.Posted ? "" : record.Comments switch
        {
            <= 0 => "No comments · ",
            1 => "1 comment · ",
            _ => record.Comments.ToString(CultureInfo.InvariantCulture) + " comments · ",
        };
        var facts = comments + "@" + record.AskedBy + " asked " + AutoReviewStatusOf.Ago(record.AskedAt, now)
            + (record.Attempts > 1 ? " · try " + record.Attempts.ToString(CultureInfo.InvariantCulture) : "")
            + (AutoReviewLog.ShortSha(record.HeadSha) is { Length: > 0 } sha ? " · commit " + sha : "");
        var time = TimeZoneInfo.ConvertTime(record.At, TimeZoneInfo.Local).ToString("HH:mm", CultureInfo.InvariantCulture);

        var content = Grid(
            columns: [GridSize.Px(104), GridSize.Star(), GridSize.Auto, GridSize.Px(48)],
            rows: [GridSize.Auto],
            Kit.Pill(word, tone).HAlign(HorizontalAlignment.Left).VAlign(VerticalAlignment.Top).Margin(0, 2, 0, 0).Grid(column: 0),
            VStack(2,
                TextBlock(what + "  " + record.Title).SemiBold().TextTrimming(TextTrimming.CharacterEllipsis),
                Kit.Muted(facts).TextWrapping(),
                record.Detail.Length > 0 ? Kit.Muted(record.Detail).Foreground(Kit.Fg(tone)).TextWrapping() : null).Grid(column: 1),
            Actions(record.PrId, record.Url, what, c).VAlign(VerticalAlignment.Top).Margin(12, 0, 0, 0).Grid(column: 2),
            Kit.Muted(time).HAlign(HorizontalAlignment.Right).VAlign(VerticalAlignment.Top).Margin(0, 2, 0, 0).Grid(column: 3));

        return Border(content).Padding(12, 8).WithKey(record.Key);
    }

    /// <summary>Open on GitHub, where the review is; and in the app when the pull request is in the current data.</summary>
    private static Element Actions(string prId, string url, string what, PageContext c)
    {
        var inApp = c.Snapshot.Find(prId) is not null;
        return HStack(4,
            inApp ? Button("Show", () => c.Select(prId)).SubtleButton().AutomationName("Show " + what + " in the app") : null,
            url.Length > 0 ? Button("GitHub", () => Shell.OpenUrl(url)).SubtleButton().AutomationName("Open " + what + " on GitHub") : null);
    }
}
