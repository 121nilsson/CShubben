using System.Security.Cryptography;
using System.Text;

namespace Cshubben.Services;

/// <summary>
/// One running app per data folder. Two at once both wrote settings.json, the notification history and the read state (the
/// last one won), polled GitHub twice and showed every toast twice. A second start now asks the first to show its window
/// and ends. The names are per Windows session, so another signed-in user is not affected.
/// </summary>
sealed class SingleInstance : IDisposable
{
    private readonly Mutex _mutex;
    private readonly EventWaitHandle _show;
    private volatile bool _disposed;

    private SingleInstance(Mutex mutex, EventWaitHandle show)
    {
        _mutex = mutex;
        _show = show;
    }

    /// <summary>The part of the names that depends on the data folder, so a copy with another folder is another app.</summary>
    public static string KeyFor(string dataDirectory)
    {
        var full = Path.GetFullPath(dataDirectory).TrimEnd('\\', '/').ToUpperInvariant();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(full)), 0, 8);
    }

    /// <summary>
    /// Becomes the one instance, or returns null when another one is running. <paramref name="askToShow"/> then asks that
    /// one to bring its window forward. Waits up to <paramref name="wait"/> first, because right after an update or a
    /// restart the old process may still be on its way out. Must be called on the thread that lives as long as the app.
    /// </summary>
    public static SingleInstance? Acquire(string key, bool askToShow, TimeSpan wait)
    {
        var mutex = new Mutex(false, "Local\\Cshubben.Instance." + key);
        var show = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\Cshubben.Show." + key);
        if (Take(mutex, TimeSpan.Zero)) return new SingleInstance(mutex, show);

        if (askToShow) show.Set();
        if (Take(mutex, wait))
        {
            show.Reset(); // nobody was left to hear it
            return new SingleInstance(mutex, show);
        }

        show.Dispose();
        mutex.Dispose();
        return null;
    }

    /// <summary>Calls <paramref name="show"/> (on a background thread) each time a later start asks for the window.</summary>
    public void ListenForShow(Action show)
    {
        var thread = new Thread(() =>
        {
            while (!_disposed)
            {
                try
                {
                    if (!_show.WaitOne(TimeSpan.FromSeconds(30)) || _disposed) continue;
                    show();
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                catch (Exception)
                {
                    // Showing the window is a nicety; keep listening.
                }
            }
        })
        {
            IsBackground = true,
            Name = "Cshubben single instance",
        };
        thread.Start();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            _mutex.ReleaseMutex();
        }
        catch (Exception ex) when (ex is ApplicationException or ObjectDisposedException)
        {
            // Not ours to release (another thread): it is released when the process ends.
        }

        _mutex.Dispose();
        _show.Dispose();
    }

    private static bool Take(Mutex mutex, TimeSpan wait)
    {
        try
        {
            return mutex.WaitOne(wait);
        }
        catch (AbandonedMutexException)
        {
            return true; // the previous owner died without releasing it; it is ours now
        }
    }
}
