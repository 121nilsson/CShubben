namespace Cshubben.Core.Features.Notifications;

/// <summary>Which background checks the user's notification settings ask for.</summary>
public sealed record WatchWants(bool Drift, bool Errors, bool Linear);

/// <summary>When each background check last started.</summary>
public sealed record WatchLast(DateTimeOffset Drift, DateTimeOffset Errors, DateTimeOffset Linear);

/// <summary>
/// Decides which background checks are due. Pure. The checks do not all depend on GitHub: error logs and Linear are other
/// services, so they keep running while GitHub is down, rate limited or rejects the token; only Drift (which reads GitHub)
/// waits. Linear compares issues with pull requests, so it needs a snapshot, but an older one will do.
/// </summary>
public static class WatchSchedule
{
    public static readonly TimeSpan DriftEvery = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan LinearEvery = TimeSpan.FromMinutes(3);
    public static readonly TimeSpan ErrorsEvery = TimeSpan.FromMinutes(5);

    public static WatchWants Due(DateTimeOffset now, WatchLast last, WatchWants wants, bool gitHubReachable, bool hasSnapshot)
    {
        ArgumentNullException.ThrowIfNull(last);
        ArgumentNullException.ThrowIfNull(wants);
        return new WatchWants(
            wants.Drift && gitHubReachable && now - last.Drift >= DriftEvery,
            wants.Errors && now - last.Errors >= ErrorsEvery,
            wants.Linear && hasSnapshot && now - last.Linear >= LinearEvery);
    }
}
