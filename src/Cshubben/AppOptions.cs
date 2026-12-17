using Cshubben.Core.Data;
using Cshubben.Core.Model;

namespace Cshubben;

/// <summary>The pages in the sidebar.</summary>
public enum Page { Overview, Feed, Notifications, Mine, Reviews, AutoReviews, Review, ChangeMap, Drift, Errors, Linear, Notes, Stats, Claude, Settings }

/// <summary>
/// Startup options. Used by CI to take screenshots of a specific page:
/// <c>Cshubben.exe --demo --start reviews --select r3 --tab 0</c>.
/// </summary>
public static class AppOptions
{
    public static Page StartPage { get; private set; } = Page.Overview;
    public static string? SelectedPr { get; private set; }
    public static int StartTab { get; private set; }

    /// <summary>Set by <c>--issue ENG-1</c>: opens that Linear issue in the side panel of the Linear page (screenshots).</summary>
    public static string? SelectedIssue { get; private set; }

    /// <summary>Set by <c>--theme light|dark</c>: overrides the saved theme (used for screenshots).</summary>
    public static string? Theme { get; private set; }

    /// <summary>Set by <c>--file part-of-path</c>: the review page opens on the first changed file whose path contains it.</summary>
    public static string? StartFile { get; private set; }

    /// <summary>Set by <c>--member Name</c>: the change map opens with the first member of that name selected (screenshots).</summary>
    public static string? StartMember { get; private set; }

    /// <summary>Set by <c>--findings</c>: the review page starts the Claude review at once (screenshots).</summary>
    public static bool OpenFindings { get; private set; }

    /// <summary>Set by <c>--repos</c>: the Settings page opens on the Repositories tab (screenshots).</summary>
    public static bool ReposFirst { get; private set; }

    /// <summary>Set by <c>--people</c>: the Settings page opens on the Reviews tab, People and Automatic reviews first (screenshots).</summary>
    public static bool PeopleFirst { get; private set; }

    /// <summary>Set by <c>--guide acme/api</c>: the Settings page opens that review guide and shows the base review prompt (screenshots).</summary>
    public static string? OpenGuide { get; private set; }

    /// <summary>Set by <c>--palette [query]</c>: start with the command palette open (used for screenshots).</summary>
    public static string? PaletteQuery { get; private set; }

    /// <summary>True when <c>--demo</c> was passed: demo data, no network, no real settings or credentials.</summary>
    public static bool Demo { get; private set; }

    /// <summary>
    /// Set by <c>--smoke</c>: run the read-only diagnostics without a window, write <c>smoke-report.txt</c> to the data folder and exit.
    /// </summary>
    public static bool Smoke { get; private set; }

    /// <summary>
    /// Demo data, kept only so older call sites still compile. Pages must read the live snapshot from
    /// <c>PageContext.Snapshot</c> instead.
    /// </summary>
    [Obsolete("Read the snapshot from PageContext.Snapshot.")]
    public static HubSnapshot Snapshot { get; private set; } = new DemoData().Build();

    public static void Parse(string[] args)
    {
        for (var i = 1; i < args.Length; i++)
        {
            var next = i + 1 < args.Length ? args[i + 1] : null;
            switch (args[i])
            {
                case "--demo":
                    Demo = true;
                    break;
                case "--smoke":
                    Smoke = true;
                    break;
                case "--start" when next is not null && Enum.TryParse<Page>(next, ignoreCase: true, out var page):
                    StartPage = page;
                    break;
                case "--select" when next is not null:
                    SelectedPr = next;
                    break;
                case "--issue" when next is not null:
                    SelectedIssue = next;
                    break;
                case "--theme" when next is not null:
                    Theme = Cshubben.Core.Features.Settings.ThemeChoice.Normalize(next);
                    break;
                case "--file" when next is not null:
                    StartFile = next;
                    break;
                case "--member" when next is not null:
                    StartMember = next;
                    break;
                case "--findings":
                    OpenFindings = true;
                    break;
                case "--repos":
                    ReposFirst = true;
                    break;
                case "--people":
                    PeopleFirst = true;
                    break;
                case "--guide" when next is not null:
                    OpenGuide = next;
                    break;
                case "--palette":
                    PaletteQuery = next is not null && !next.StartsWith("--", StringComparison.Ordinal) ? next : "";
                    break;
                case "--tab" when next is not null && int.TryParse(next, out var tab):
                    StartTab = tab;
                    break;
            }
        }
    }
}
