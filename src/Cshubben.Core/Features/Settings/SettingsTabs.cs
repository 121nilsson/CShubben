namespace Cshubben.Core.Features.Settings;

/// <summary>The tabs of the Settings page, so a setting is found without scrolling past every other one.</summary>
public enum SettingsTab
{
    /// <summary>GitHub, Linear and Claude: tokens, keys, models, and whether GitHub writes are allowed.</summary>
    Connections,

    /// <summary>Which repositories and organisations are watched, and which are important.</summary>
    Repositories,

    /// <summary>Favourite people, the automatic reviews they may ask for, and the review guides per repository.</summary>
    Reviews,

    /// <summary>The Errors page: Application Insights, bindings and the error loop.</summary>
    Errors,

    /// <summary>Desktop notifications and what raises them.</summary>
    Notifications,

    /// <summary>Theme, refresh, folders, diagnostics and the version.</summary>
    General,
}

/// <summary>Labels, order and the start tab of the Settings page. Pure, so the order and the startup choice are tested.</summary>
public static class SettingsTabs
{
    public static IReadOnlyList<SettingsTab> All { get; } = Enum.GetValues<SettingsTab>();

    public static string Label(SettingsTab tab) => tab.ToString();

    /// <summary>The tab at <paramref name="index"/>, or the first tab when the index is out of range.</summary>
    public static SettingsTab At(int index) => index >= 0 && index < All.Count ? All[index] : All[0];

    public static int IndexOf(SettingsTab tab) => Math.Max(0, Array.IndexOf((SettingsTab[])All, tab));

    /// <summary>
    /// The tab the page opens on from the startup options (used for screenshots): an open review guide wins, then the People
    /// and Automatic reviews view, then the repository list, then a plain <c>--tab</c> index, else the first tab.
    /// </summary>
    public static SettingsTab Start(string? openGuide, bool peopleFirst, bool reposFirst, int tabIndex) =>
        openGuide is not null || peopleFirst ? SettingsTab.Reviews
        : reposFirst ? SettingsTab.Repositories
        : At(tabIndex);
}
