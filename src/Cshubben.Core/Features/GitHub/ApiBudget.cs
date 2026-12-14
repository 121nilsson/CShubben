using System.Text.Json;

namespace Cshubben.Core.Features.GitHub;

/// <summary>
/// Remembers when GitHub said "stop", so the app stops asking until then. Without it only the shell's own refresh
/// paused: the background checks, page loads and prefetch kept sending requests that could only fail, and GitHub
/// answers requests made while limited with longer limits. GitHub counts REST, search and GraphQL separately, so a
/// used-up budget pauses its own kind; a secondary limit (too many requests too fast) pauses everything. Thread safe.
/// </summary>
public sealed class RateLimitGate
{
    public const string Core = "core";
    public const string Search = "search";
    public const string GraphQl = "graphql";

    /// <summary>GitHub asks for at least a minute when a secondary limit gives no Retry-After.</summary>
    public static readonly TimeSpan DefaultPause = TimeSpan.FromMinutes(1);

    /// <summary>A budget resets within the hour, so anything longer is a bad clock or a bad header.</summary>
    public static readonly TimeSpan LongestPause = TimeSpan.FromMinutes(61);

    private readonly object _gate = new();
    private readonly Dictionary<string, DateTimeOffset> _until = new(StringComparer.Ordinal);
    private DateTimeOffset _allUntil = DateTimeOffset.MinValue;

    /// <summary>Which of GitHub's budgets a URL is counted against.</summary>
    public static string ResourceOf(string url)
    {
        var path = url.StartsWith(GitHubRest.ApiBase, StringComparison.Ordinal) ? url.Substring(GitHubRest.ApiBase.Length) : url;
        if (path.StartsWith("/graphql", StringComparison.Ordinal)) return GraphQl;
        if (path.StartsWith("/search/", StringComparison.Ordinal)) return Search;
        return Core;
    }

    /// <summary>When requests of this kind may be sent again, or null when they may be sent now.</summary>
    public DateTimeOffset? BlockedUntil(string resource, DateTimeOffset now)
    {
        lock (_gate)
        {
            var until = _allUntil;
            if (_until.TryGetValue(resource, out var own) && own > until) until = own;
            return until > now ? until : null;
        }
    }

    /// <summary>
    /// GitHub refused a request because of a limit. A Retry-After means a secondary limit: everything waits that long.
    /// A used-up budget with a reset time makes that kind wait for the reset. Anything else is a secondary limit
    /// without a time: everything waits a minute. Returns when requests of this kind may be sent again.
    /// </summary>
    public DateTimeOffset Limited(string resource, DateTimeOffset now, RateLimitInfo? rate, TimeSpan? retryAfter)
    {
        lock (_gate)
        {
            if (retryAfter is { } wait && wait > TimeSpan.Zero)
            {
                _allUntil = Later(_allUntil, now + Shorter(wait, LongestPause));
            }
            else if (rate is { Remaining: 0, ResetAt: { } reset } && reset > now)
            {
                var until = Shorter(reset - now + TimeSpan.FromSeconds(1), LongestPause);
                _until[resource] = Later(_until.TryGetValue(resource, out var before) ? before : DateTimeOffset.MinValue, now + until);
            }
            else
            {
                _allUntil = Later(_allUntil, now + DefaultPause);
            }

            var result = _allUntil;
            if (_until.TryGetValue(resource, out var own) && own > result) result = own;
            return result;
        }
    }

    private static DateTimeOffset Later(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    private static TimeSpan Shorter(TimeSpan a, TimeSpan b) => a < b ? a : b;
}

/// <summary>Whether there is budget to spend on work nobody is waiting for. Pure.</summary>
public static class ApiBudget
{
    /// <summary>Background work stops below this share of the hourly budget, so what is left is for what the user does.</summary>
    public const double ReserveShare = 0.10;

    public const int ReserveAtLeast = 50;

    /// <summary>True when the last answer shows little left of a budget that has not reset yet.</summary>
    public static bool Low(RateLimitInfo? rate, DateTimeOffset now)
    {
        if (rate?.Remaining is not { } left) return false;
        if (rate.ResetAt is { } reset && reset <= now) return false; // that hour is over; the numbers are stale
        var reserve = Math.Max(ReserveAtLeast, (int)((rate.Limit ?? 0) * ReserveShare));
        return left < reserve;
    }
}

/// <summary>
/// Answers to GETs with their ETags, so the next GET of the same URL can ask "changed since?" and get a 304 without a
/// body. GitHub does not count a 304 against the hourly budget, which is what makes polling Drift every few minutes
/// affordable. Bounded by entry count and by size; the least recently used goes first. Thread safe.
/// </summary>
public sealed class ConditionalCache
{
    private sealed record Entry(string ETag, JsonElement? Json, int Size)
    {
        public long Used { get; set; }
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly int _maxEntries;
    private readonly long _maxSize;
    private long _size;
    private long _tick;

    public ConditionalCache(int maxEntries = 300, long maxSize = 24_000_000)
    {
        _maxEntries = Math.Max(1, maxEntries);
        _maxSize = Math.Max(1, maxSize);
    }

    public int Count
    {
        get { lock (_gate) return _entries.Count; }
    }

    public bool TryGet(string url, out string etag, out JsonElement? json)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(url, out var entry))
            {
                entry.Used = ++_tick;
                etag = entry.ETag;
                json = entry.Json;
                return true;
            }
        }

        etag = string.Empty;
        json = null;
        return false;
    }

    /// <param name="size">Roughly how much memory the answer takes (its length as text).</param>
    public void Put(string url, string etag, JsonElement? json, int size)
    {
        if (string.IsNullOrWhiteSpace(etag)) return;
        lock (_gate)
        {
            Remove(url);
            if (size > _maxSize) return;
            _entries[url] = new Entry(etag, json, size) { Used = ++_tick };
            _size += size;
            while (_entries.Count > _maxEntries || _size > _maxSize)
                Remove(_entries.MinBy(e => e.Value.Used).Key);
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
            _size = 0;
        }
    }

    private void Remove(string url)
    {
        if (!_entries.Remove(url, out var old)) return;
        _size -= old.Size;
    }
}
