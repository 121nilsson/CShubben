namespace Cshubben.Core.Features.Settings;

/// <summary>
/// How often the hub reloads its data. While the window is in front it uses the chosen interval. In the background
/// (unfocused, minimized or hidden in the tray) it keeps going so notifications still arrive, only more slowly to spare the API;
/// with notifications off nothing needs fresh data in the background, so it slows down further.
/// </summary>
public static class RefreshPolicy
{
    /// <summary>Shortest interval in the background while notifications are on.</summary>
    public const int BackgroundSeconds = 120;

    /// <summary>Interval in the background when notifications are off.</summary>
    public const int IdleSeconds = 600;

    /// <summary>Seconds between refreshes for this state.</summary>
    public static int IntervalSeconds(int chosenSeconds, bool windowActive, bool notificationsOn)
    {
        var chosen = Math.Max(15, chosenSeconds);
        if (windowActive) return chosen;
        return Math.Max(chosen, notificationsOn ? BackgroundSeconds : IdleSeconds);
    }

    /// <summary>
    /// True when a refresh is due. Time since the last refresh keeps counting in the background, so coming back to a window
    /// whose data is older than the foreground interval refreshes on the next tick.
    /// </summary>
    public static bool IsDue(int secondsSinceRefresh, int chosenSeconds, bool windowActive, bool notificationsOn) =>
        secondsSinceRefresh >= IntervalSeconds(chosenSeconds, windowActive, notificationsOn);
}
