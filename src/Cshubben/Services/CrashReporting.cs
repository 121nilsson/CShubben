using Cshubben.Core.Features.Diagnostics;
using Cshubben.Core.Features.Notes;
using Microsoft.UI.Xaml;

namespace Cshubben.Services;

/// <summary>
/// Catches errors nothing else caught and saves them with <see cref="CrashLog"/> in the data folder (logs/). An error on the
/// UI thread is survived when it is a single one (<see cref="CrashPolicy"/>) and reported through <see cref="Reported"/> so
/// the shell can say so; one on another thread ends the process as before, but now leaves a report. Never throws.
/// </summary>
static class CrashReporting
{
    private static readonly List<DateTimeOffset> UiErrors = new();
    private static AppServices? _services;
    private static bool _uiHooked;

    public static string Directory => CrashLog.DirectoryIn(AppPaths.DataDirectory);

    /// <summary>Raised (on the UI thread) with the report's path when a UI error was survived. Null when it could not be saved.</summary>
    public static event Action<string?>? Reported;

    /// <summary>Call once at start, before the window: process-wide handlers.</summary>
    public static void Install(AppServices services)
    {
        _services = services;
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Save("another thread (the app closed)", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Save("a background task (the app kept running)", e.Exception);
            e.SetObserved();
        };
    }

    /// <summary>Call once the window exists: errors from event handlers and rendering on the UI thread.</summary>
    public static void HookUi()
    {
        if (_uiHooked || Application.Current is not { } app) return;
        _uiHooked = true;
        app.UnhandledException += (_, e) =>
        {
            var now = DateTimeOffset.UtcNow;
            bool keep;
            lock (UiErrors)
            {
                keep = CrashPolicy.KeepRunning(UiErrors, now);
                UiErrors.Add(now);
                if (UiErrors.Count > 20) UiErrors.RemoveRange(0, UiErrors.Count - 20);
            }

            var path = Save(keep ? "the window (the app kept running)" : "the window, repeatedly (the app closed)", e.Exception);
            if (!keep) return; // errors that keep coming are a loop: let the app stop instead of spinning
            e.Handled = true;
            try
            {
                Reported?.Invoke(path);
            }
            catch (Exception)
            {
                // Telling the user is a nicety.
            }
        };
    }

    private static string? Save(string source, Exception? exception)
    {
        try
        {
            var services = _services;
            var version = typeof(CrashReporting).Assembly.GetName().Version?.ToString() ?? "unknown";
            var info = "App " + version + ", " + System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription
                + ", " + System.Runtime.InteropServices.RuntimeInformation.OSDescription
                + (services is { ForcedDemo: true } ? "\nDemo: yes" : "");
            // Demo runs (screenshots, CI) do not write into the user's data folder.
            if (services is { ForcedDemo: true }) return null;
            return CrashLog.Write(Directory, source, exception, DateTimeOffset.UtcNow, info,
                services is null ? null : AppDiagnostics.KnownSecrets(services));
        }
        catch (Exception)
        {
            return null;
        }
    }
}
