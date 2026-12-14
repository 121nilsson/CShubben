using Cshubben.Core.Features.Diagnostics;
using Xunit;

namespace Cshubben.Core.Tests.Diagnostics;

public sealed class CrashLogTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 9, 30, 5, 120, TimeSpan.Zero);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cshubben-crash-" + Guid.NewGuid().ToString("N"), "logs");

    public void Dispose()
    {
        var parent = Path.GetDirectoryName(_dir)!;
        if (Directory.Exists(parent)) Directory.Delete(parent, true);
    }

    private static Exception Thrown(string message)
    {
        try
        {
            throw new InvalidOperationException(message);
        }
        catch (InvalidOperationException ex)
        {
            return ex;
        }
    }

    [Fact]
    public void A_report_says_when_where_and_what_with_the_stack()
    {
        var text = CrashLog.Format("the window", Thrown("boom"), Now, "App 1.2.3");

        Assert.Contains("Time: 2026-12-14 09:30:05 UTC", text);
        Assert.Contains("Where: the window", text);
        Assert.Contains("App 1.2.3", text);
        Assert.Contains("InvalidOperationException: boom", text);
        Assert.Contains(nameof(Thrown), text);
    }

    [Fact]
    public void Tokens_never_reach_the_file()
    {
        // Put together here so that no token-shaped text is in the source.
        var known = "my-own-" + "value-1234";
        var bearer = new string('a', 12) + "0123456789" + new string('z', 10);
        var github = "gh" + "p_" + new string('k', 16) + "1234";
        var ex = Thrown("401 for Bearer " + bearer + " and " + github + " and " + known);

        var path = CrashLog.Write(_dir, "a background task", ex, Now, "App", new[] { known });

        Assert.NotNull(path);
        var text = File.ReadAllText(path);
        Assert.DoesNotContain(bearer, text);
        Assert.DoesNotContain(github, text);
        Assert.DoesNotContain(known, text);
        Assert.Contains("InvalidOperationException", text);
    }

    [Fact]
    public void The_newest_report_is_found_and_only_the_last_few_are_kept()
    {
        Assert.Null(CrashLog.Latest(_dir));
        Assert.Equal(0, CrashLog.Count(_dir));

        for (var n = 0; n < CrashLog.Keep + 4; n++)
            Assert.NotNull(CrashLog.Write(_dir, "source " + n, Thrown("x"), Now + TimeSpan.FromMinutes(n), "App"));

        Assert.Equal(CrashLog.Keep, CrashLog.Count(_dir));
        var latest = CrashLog.Latest(_dir);
        Assert.NotNull(latest);
        Assert.Equal(Now + TimeSpan.FromMinutes(CrashLog.Keep + 3), latest.At);
        Assert.Contains("source " + (CrashLog.Keep + 3), latest.Summary);
    }

    [Fact]
    public void Two_reports_in_the_same_millisecond_are_both_kept()
    {
        var first = CrashLog.Write(_dir, "one", Thrown("x"), Now, "App");
        var second = CrashLog.Write(_dir, "two", Thrown("x"), Now, "App");

        Assert.NotEqual(first, second);
        Assert.Equal(2, CrashLog.Count(_dir));
    }

    [Fact]
    public void A_folder_that_cannot_be_written_gives_null_instead_of_another_error()
    {
        var blocked = Path.Combine(Path.GetDirectoryName(_dir)!, "a-file");
        Directory.CreateDirectory(Path.GetDirectoryName(_dir)!);
        File.WriteAllText(blocked, "not a folder");

        Assert.Null(CrashLog.Write(blocked, "x", Thrown("x"), Now, "App"));
        Assert.NotNull(CrashLog.Write(_dir, "no exception object", null, Now, "App"));
    }

    [Fact]
    public async Task The_check_warns_about_a_recent_report_and_is_quiet_about_an_old_one()
    {
        var none = await BuiltInChecks.CrashLog("Error reports", _dir, Now).Run(default);
        Assert.Equal(DiagnosticStatus.Ok, none.Status);

        CrashLog.Write(_dir, "the window", Thrown("x"), Now, "App");

        var recent = await BuiltInChecks.CrashLog("Error reports", _dir, Now + TimeSpan.FromDays(2)).Run(default);
        Assert.Equal(DiagnosticStatus.Warn, recent.Status);
        Assert.Contains("the window", recent.Detail);

        var old = await BuiltInChecks.CrashLog("Error reports", _dir, Now + TimeSpan.FromDays(30)).Run(default);
        Assert.Equal(DiagnosticStatus.Ok, old.Status);
    }

    // ---- surviving an error on the UI thread

    [Fact]
    public void A_single_error_is_survived()
    {
        Assert.True(CrashPolicy.KeepRunning(Array.Empty<DateTimeOffset>(), Now));
        Assert.True(CrashPolicy.KeepRunning(new[] { Now - TimeSpan.FromMinutes(5), Now - TimeSpan.FromSeconds(2) }, Now));
    }

    [Fact]
    public void Errors_that_keep_coming_are_a_loop_and_end_the_app()
    {
        var burst = Enumerable.Range(1, CrashPolicy.MaxInWindow).Select(i => Now - TimeSpan.FromSeconds(i)).ToArray();

        Assert.False(CrashPolicy.KeepRunning(burst, Now));
        Assert.True(CrashPolicy.KeepRunning(burst, Now + CrashPolicy.Window));
    }
}
