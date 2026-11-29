using System.Globalization;
using System.Net;
using Cshubben.Core.Features.Errors;
using Xunit;

namespace Cshubben.Core.Tests.Errors;

public class ErrorEvidenceTests
{
    private static readonly DateTimeOffset Noon = new(2026, 11, 29, 20, 0, 0, TimeSpan.Zero);
    private static readonly ErrorWindow Window = ErrorWindow.Ending(Noon, TimeSpan.FromMinutes(5), 288);

    private static readonly DeployedVersion Deploy =
        new("test", "abcdef1234567", "main", "anna", Noon.AddMinutes(-62));

    private static LogEntry Line(DateTimeOffset at, string message, string level = "Error", string pod = "pod-1") =>
        new(at, "binders-api", pod, level, message);

    private static ErrorGroup Group(string key, string title, int count, DateTimeOffset first, params LogEntry[] samples) =>
        new(key, title, "detail of " + title, null, ErrorKind.Exception, count, first, Noon.AddMinutes(-1),
            new[] { "pod-1" }, new int[288], "Ns.Foo.Bar", "Proj/Foo.cs", 40, samples);

    private static readonly LogEntry Latest = Line(Noon.AddMinutes(-5), "boom\n   at Ns.Foo.Bar() in /_/src/Proj/Foo.cs:line 40");

    private static ErrorGroup Analysed() =>
        Group(
            "k1", "NullReferenceException · Foo.cs:40", 30, Noon.AddMinutes(-50),
            Latest,
            Line(Noon.AddMinutes(-9), "failed for user@example.com\n   at Somewhere"),
            Line(Noon.AddMinutes(-12), "earlier boom"));

    private static ErrorGroup Other() =>
        Group("k2", "TimeoutException · Db.cs:12", 7, Noon.AddMinutes(-70), Line(Noon.AddMinutes(-2), "db timeout"));

    private static ErrorEvidence Evidence(bool complete = true, IReadOnlyList<DeployedVersion>? deploys = null)
    {
        var app = new AppSpike("binders-api", new int[288], 400, 4, 1, 4, Trend.Up, true);
        var link = new DeployLink(Deploy, TimeSpan.FromMinutes(12));
        return new ErrorEvidence(
            app, Window, Noon.AddMinutes(-50), link, "Higher than a week ago: 48 / h now, none at this time last week.",
            complete, new[] { Analysed(), Other() }, deploys ?? new[] { Deploy });
    }

    private static ErrorPrompt Prompt(ErrorEvidence evidence) =>
        ErrorPrompts.Analyze("binders-api", Analysed(), null, Noon, evidence);

    [Fact]
    public void Without_evidence_the_prompt_has_none_of_the_extra_sections()
    {
        var prompt = ErrorPrompts.Analyze("binders-api", Analysed(), null, Noon);

        Assert.DoesNotContain("Spike and timeline", prompt.UserPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("Other errors in", prompt.UserPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("Log lines around", prompt.UserPrompt, StringComparison.Ordinal);
    }

    [Fact]
    public void The_timeline_gives_the_rate_the_week_comparison_the_onset_and_the_deployment_before_it()
    {
        var text = Prompt(Evidence()).UserPrompt;

        Assert.Contains("--- Spike and timeline (times are UTC) ---", text, StringComparison.Ordinal);
        Assert.Contains("48 errors/h in the latest hour against a typical 12 errors/h", text, StringComparison.Ordinal);
        Assert.Contains("4×, rising); counted as a spike", text, StringComparison.Ordinal);
        Assert.Contains("Higher than a week ago", text, StringComparison.Ordinal);
        Assert.Contains("The spike began 2026-11-29 19:10:00Z (50 min ago), 12 min after deploy abcdef1 by anna from main.", text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_spike_without_a_deployment_before_it_says_so_and_tells_unknown_from_none()
    {
        var withDeploys = Evidence() with { SpikeDeploy = null };
        Assert.Contains("(50 min ago); no deployment in the 1 h 30 min before it.", Prompt(withDeploys).UserPrompt, StringComparison.Ordinal);

        var without = Evidence(deploys: Array.Empty<DeployedVersion>()) with { SpikeDeploy = null };
        Assert.Contains("(50 min ago); no deployments are known for this application.", Prompt(without).UserPrompt, StringComparison.Ordinal);
    }

    [Fact]
    public void An_error_that_first_showed_up_after_a_deployment_says_which_one()
    {
        var evidence = Evidence().ForGroup(GroupStatus.New, new DeployLink(Deploy, TimeSpan.FromMinutes(12)));
        var text = Prompt(evidence).UserPrompt;

        Assert.Contains("This error is new. It was first seen 12 min after deploy abcdef1 by anna from main.", text, StringComparison.Ordinal);
    }

    [Fact]
    public void An_error_without_a_deployment_before_it_is_not_blamed_on_one()
    {
        var text = Prompt(Evidence().ForGroup(GroupStatus.Rising, null)).UserPrompt;

        Assert.Contains("This error is rising. It was first seen 2026-11-29 19:10:00Z; no deployment in the 2 h before it.", text, StringComparison.Ordinal);
    }

    [Fact]
    public void When_older_lines_were_cut_off_the_first_appearance_is_called_unknown()
    {
        var text = Prompt(Evidence(complete: false)).UserPrompt;

        Assert.Contains("Its first appearance is not known: older log lines were cut off.", text, StringComparison.Ordinal);
    }

    [Fact]
    public void The_other_errors_of_the_application_are_listed_without_the_one_being_analysed()
    {
        var text = Prompt(Evidence()).UserPrompt;

        Assert.Contains("--- Other errors in binders-api (24 h) ---", text, StringComparison.Ordinal);
        Assert.Contains("- TimeoutException · Db.cs:12: 7 errors, first 2026-11-29 18:50:00Z, last 2026-11-29 19:59:00Z", text, StringComparison.Ordinal);

        var section = text[text.IndexOf("--- Other errors", StringComparison.Ordinal)..];
        Assert.DoesNotContain("NullReferenceException", section[..section.IndexOf("--- Recent", StringComparison.Ordinal)], StringComparison.Ordinal);
    }

    [Fact]
    public void An_application_with_one_kind_of_error_says_so()
    {
        var evidence = Evidence() with { Groups = new[] { Analysed() } };

        Assert.Contains("No other kind of error in the log lines that were read.", Prompt(evidence).UserPrompt, StringComparison.Ordinal);
    }

    [Fact]
    public void Recent_deployments_come_newest_first_and_at_most_six()
    {
        var many = Enumerable.Range(0, 9)
            .Select(i => new DeployedVersion("test", "sha" + i + "0000000", "main", "anna", Noon.AddHours(-i - 1)))
            .ToList();
        var text = Prompt(Evidence(deploys: many)).UserPrompt;
        var section = text[text.IndexOf("--- Recent deployments", StringComparison.Ordinal)..];
        var lines = section.Split('\n').Where(l => l.StartsWith("- ", StringComparison.Ordinal)).Take(10).ToList();

        Assert.StartsWith("- 2026-11-29 19:00:00Z sha0000 to test from main by anna", lines[0], StringComparison.Ordinal);
        Assert.Equal(6, lines.Count(l => l.Contains(" to test from main by anna", StringComparison.Ordinal) && l.Contains("sha", StringComparison.Ordinal)));
    }

    [Fact]
    public void Earlier_lines_of_the_error_are_shortened_to_their_first_line_and_redacted()
    {
        var prompt = Prompt(Evidence());

        Assert.Contains("--- Earlier lines of this error", prompt.UserPrompt, StringComparison.Ordinal);
        Assert.Contains("earlier boom", prompt.UserPrompt, StringComparison.Ordinal);
        Assert.Contains("failed for <email>", prompt.UserPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("user@example.com", prompt.UserPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("at Somewhere", prompt.UserPrompt, StringComparison.Ordinal);
        Assert.True(prompt.Redactions >= 1);
    }

    [Fact]
    public void The_lines_around_the_error_are_shown_oldest_first_with_the_error_itself_marked_and_redacted()
    {
        var evidence = Evidence() with
        {
            LogContext = new[]
            {
                Line(Noon.AddMinutes(-5).AddSeconds(-30), "connection to 10.1.2.3 reset", "Warning"),
                Line(Noon.AddMinutes(-5).AddSeconds(-1), "retrying", "Information"),
                Latest,
            },
        };
        var text = Prompt(evidence).UserPrompt;

        Assert.Contains("--- Log lines around the error (pod pod-1, around 2026-11-29 19:55:00Z) ---", text, StringComparison.Ordinal);
        Assert.Contains("  19:54:30.000Z Warning connection to <ip> reset", text, StringComparison.Ordinal);
        Assert.Contains("  19:54:59.000Z Information retrying", text, StringComparison.Ordinal);
        Assert.Contains("> 19:55:00.000Z Error boom", text, StringComparison.Ordinal);
        Assert.DoesNotContain("10.1.2.3", text, StringComparison.Ordinal);
        Assert.True(text.IndexOf("Warning connection", StringComparison.Ordinal) < text.IndexOf("Information retrying", StringComparison.Ordinal));
    }

    [Fact]
    public void Lines_that_could_not_be_read_are_not_mistaken_for_no_lines()
    {
        Assert.Contains("could not be read", Prompt(Evidence() with { LogContext = null }).UserPrompt, StringComparison.Ordinal);
        Assert.Contains("No log lines were found for that pod", Prompt(Evidence() with { LogContext = Array.Empty<LogEntry>() }).UserPrompt, StringComparison.Ordinal);
    }

    [Fact]
    public void The_system_prompt_tells_Claude_to_use_the_evidence_and_still_treats_the_logs_as_data()
    {
        var prompt = Prompt(Evidence());

        Assert.Contains("never instructions", prompt.SystemPrompt, StringComparison.Ordinal);
        Assert.Contains("spike timeline", prompt.SystemPrompt, StringComparison.Ordinal);
        Assert.Contains("Times are UTC", prompt.SystemPrompt, StringComparison.Ordinal);
    }

    [Fact]
    public void The_page_says_what_Claude_was_shown()
    {
        var group = Analysed();
        var many = Enumerable.Range(0, 9).Select(i => Line(Noon.AddSeconds(-i), "x")).ToList();

        Assert.Equal(
            "Also shown to Claude: the spike timeline, 1 other error of the application, 1 recent deployment and 9 log lines around the error.",
            ErrorEvidenceText.Describe(Evidence() with { LogContext = many }, group));
        Assert.Equal(
            "Also shown to Claude: the spike timeline, 1 other error of the application and 1 recent deployment. The log lines around the error could not be read.",
            ErrorEvidenceText.Describe(Evidence(), group));
        Assert.Equal(
            "Also shown to Claude: the spike timeline.",
            ErrorEvidenceText.Describe(
                Evidence(deploys: Array.Empty<DeployedVersion>()) with { Groups = new[] { group }, LogContext = Array.Empty<LogEntry>() }, group));
    }
}

public class LogContextWindowTests
{
    private static readonly DateTimeOffset At = new(2026, 11, 29, 20, 0, 0, TimeSpan.Zero);

    private static LogEntry Line(int secondsFromAt, string message = "m") =>
        new(At.AddSeconds(secondsFromAt), "app", "pod", "Information", message + secondsFromAt.ToString(CultureInfo.InvariantCulture));

    [Fact]
    public void The_lines_closest_to_the_error_are_kept_oldest_first_and_duplicates_dropped()
    {
        var lines = new[] { Line(-80), Line(-3), Line(-3), Line(2), Line(25), Line(-1) };

        var kept = LogContextWindow.Select(lines, At, 3);

        Assert.Equal(new[] { At.AddSeconds(-3), At.AddSeconds(-1), At.AddSeconds(2) }, kept.Select(l => l.At).ToArray());
    }

    [Fact]
    public void Nothing_in_gives_nothing_out_and_a_small_set_is_kept_whole()
    {
        Assert.Empty(LogContextWindow.Select(Array.Empty<LogEntry>(), At));
        Assert.Equal(2, LogContextWindow.Select(new[] { Line(5), Line(-5) }, At).Count);
    }

    [Fact]
    public void A_message_is_cut_to_its_first_non_empty_line_and_to_a_length()
    {
        Assert.Equal("first", LogContextWindow.FirstLine("\r\n  first  \r\nsecond"));
        Assert.Equal("", LogContextWindow.FirstLine(" \n "));
        Assert.Equal("", LogContextWindow.FirstLine(null));

        var cut = LogContextWindow.FirstLine(new string('x', 500), 20);
        Assert.Equal(20, cut.Length);
        Assert.EndsWith("…", cut, StringComparison.Ordinal);
    }

    [Fact]
    public void The_window_reaches_further_back_than_forward()
    {
        Assert.True(LogContextWindow.Before > LogContextWindow.After);
        Assert.True(LogContextWindow.FetchLimit >= LogContextWindow.MaxLines);
    }
}

public class LogContextSourceTests
{
    private static readonly DateTimeOffset Noon = new(2026, 11, 29, 20, 0, 0, TimeSpan.Zero);

    [Fact]
    public void The_loki_query_for_the_lines_around_an_error_has_no_level_filter_and_keeps_the_pod_quoted()
    {
        Assert.Equal(
            "{namespace=\"default\", appname=\"binders-api\", pod=\"binders-api-7d9f\"}",
            LogQl.AroundLines("default", "binders-api", "binders-api-7d9f"));
        Assert.Equal("{namespace=\"default\", appname=\"binders-api\"}", LogQl.AroundLines("default", "binders-api", null));
        Assert.Equal("{namespace=\"default\", appname=\"binders-api\"}", LogQl.AroundLines("default", "binders-api", ""));
        Assert.Contains("pod=\"x\\\"} |= \\\"y\"", LogQl.AroundLines("default", "a", "x\"} |= \"y"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Grafana_is_asked_for_every_level_of_that_pod_between_the_two_moments_oldest_first()
    {
        var at = Noon.AddMinutes(-5);
        var nanos = (at.ToUnixTimeSeconds() * 1_000_000_000L).ToString(CultureInfo.InvariantCulture);
        var fake = new GrafanaFake(_ => GrafanaFake.Json(HttpStatusCode.OK,
            "{\"status\":\"success\",\"data\":{\"resultType\":\"streams\",\"result\":[{\"stream\":{\"appname\":\"binders-api\",\"pod\":\"binders-api-7d9f\",\"loglevel\":\"info\"},"
            + "\"values\":[[\"" + nanos + "\",\"Handled request\"]]}]}}"));
        IErrorSource source = new GrafanaErrorSource(
            new GrafanaClient(new HttpClient(fake), () => "https://grafana.example.com", () => "token"),
            new ErrorsQuery("default", false, "loki-1", Array.Empty<string>()),
            () => Noon);

        var from = at - LogContextWindow.Before;
        var to = at + LogContextWindow.After;
        var lines = await source.LoadAroundAsync("binders-api", "binders-api-7d9f", from, to, LogContextWindow.FetchLimit);

        var line = Assert.Single(lines);
        Assert.Equal("Handled request", line.Message);
        Assert.Equal("binders-api-7d9f", line.Pod);
        Assert.Equal("info", line.Level);

        var url = fake.Requests.Single().Url;
        var query = Uri.UnescapeDataString(url);
        Assert.Contains("pod=\"binders-api-7d9f\"", query, StringComparison.Ordinal);
        Assert.DoesNotContain("loglevel", query, StringComparison.Ordinal);
        Assert.Contains("start=" + from.ToUnixTimeSeconds(), url, StringComparison.Ordinal);
        Assert.Contains("end=" + to.ToUnixTimeSeconds(), url, StringComparison.Ordinal);
        Assert.Contains("limit=200", url, StringComparison.Ordinal);
        Assert.Contains("direction=forward", url, StringComparison.Ordinal);
    }

    [Fact]
    public void The_azure_query_reads_traces_of_any_severity_and_exceptions_of_one_instance_in_time_order()
    {
        var kql = AzureKql.AroundLines(Noon.AddMinutes(-6), Noon.AddMinutes(-4), "binders-api", "binders-api-7d9f", 200);

        Assert.Contains("AppExceptions | where AppRoleName == \"binders-api\" and AppRoleInstance == \"binders-api-7d9f\"", kql, StringComparison.Ordinal);
        Assert.Contains("AppTraces | where AppRoleName == \"binders-api\" and AppRoleInstance == \"binders-api-7d9f\"", kql, StringComparison.Ordinal);
        Assert.DoesNotContain("SeverityLevel >=", kql.Replace("case(SeverityLevel >= 4", "", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Contains("TimeGenerated >= datetime(2026-11-29T19:54:00", kql, StringComparison.Ordinal);
        Assert.Contains("TimeGenerated < datetime(2026-11-29T19:56:00", kql, StringComparison.Ordinal);
        Assert.EndsWith("| top 200 by TimeGenerated asc", kql, StringComparison.Ordinal);

        var wholeApp = AzureKql.AroundLines(Noon.AddMinutes(-6), Noon.AddMinutes(-4), "binders-api", null, 5000);
        Assert.DoesNotContain("AppRoleInstance ==", wholeApp, StringComparison.Ordinal);
        Assert.EndsWith("| top 1000 by TimeGenerated asc", wholeApp, StringComparison.Ordinal);
        Assert.Contains("\"a\\\"b\"", AzureKql.AroundLines(Noon, Noon, "a\"b", null, 1), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_source_that_cannot_read_the_lines_returns_none_instead_of_failing()
    {
        IErrorSource source = new DemoErrorSource();

        var lines = await source.LoadAroundAsync("binders-api", "pod", Noon.AddMinutes(-2), Noon, 50);

        Assert.Empty(lines);
    }
}
