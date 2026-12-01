using System.Globalization;
using System.Net;
using System.Text.Json;
using Cshubben.Core.Composition;
using Cshubben.Core.Features.Errors;
using Cshubben.Core.Features.Linear;
using Cshubben.Core.Features.Notifications;
using Cshubben.Core.Shared;
using Xunit;

namespace Cshubben.Core.Tests.Errors;

public class CloseTheLoopTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);
    private static readonly ErrorWindow Window = ErrorWindow.Default(Now);

    private const string Stack = "Listing failed.\nSystem.InvalidOperationException: Sequence contains no elements\n"
        + "   at System.Linq.Enumerable.First[TSource](IEnumerable`1 source)\n"
        + "   at Acme.Docs.DocumentListMapper.Map(BinderDocuments documents) in /_/src/Acme.Binders.Application/Documents/DocumentListMapper.cs:line 42\n"
        + "   at Acme.Api.DocumentsController.List(String id) in /_/src/Acme.Binders.Api/Controllers/DocumentsController.cs:line 77\n"
        + "   at Acme.Api.DocumentsController.List(String id) in /_/src/Acme.Binders.Api/Controllers/DocumentsController.cs:line 77";

    private static DeployedVersion Deploy(string sha, double hoursAgo) => new("prod", sha.PadRight(40, '0'), "main", "anna", Now.AddHours(-hoursAgo));

    private static RangeCommit Commit(string sha, string message, params CompareFile[] files) => new(sha.PadRight(40, '0'), message, "anna", Now.AddHours(-3), files, SuspectCommits.PullRequestOf(message));

    private static ErrorGroup Group(GroupHistory? history = null, int count = 5, DateTimeOffset? first = null, IReadOnlyList<int>? counts = null) =>
        new("k", "InvalidOperationException · DocumentListMapper.cs:42", "", null, ErrorKind.Exception, count, first ?? Now.AddMinutes(-30), Now.AddMinutes(-1),
            new[] { "p" }, counts ?? new int[Window.Buckets], "Acme.Docs.DocumentListMapper.Map", "Acme.Binders.Application/Documents/DocumentListMapper.cs", 42,
            new[] { new LogEntry(Now.AddMinutes(-1), "binders-api", "p", "Error", Stack, "4bf92f3577b34da6a3ce929d0e0e4736") }, history);

    // ---- frames and suspects ----

    [Fact]
    public void Frames_are_the_application_frames_top_first_without_repeats()
    {
        var frames = ErrorFingerprints.Frames(Stack);
        Assert.Equal(2, frames.Count);
        Assert.Equal("Acme.Binders.Application/Documents/DocumentListMapper.cs", frames[0].File);
        Assert.Equal(42, frames[0].Line);
        Assert.Equal("Acme.Docs.DocumentListMapper.Map", frames[0].Method);
    }

    [Fact]
    public void The_range_is_the_deployment_running_then_and_the_one_before_with_another_commit()
    {
        var deploys = new[] { Deploy("aaa", 30), Deploy("bbb", 10), Deploy("bbb", 5), Deploy("ccc", 0.5) };
        var range = SuspectCommits.Range(deploys, Now.AddHours(-1))!.Value;
        Assert.StartsWith("bbb", range.To.Sha, StringComparison.Ordinal);
        Assert.StartsWith("aaa", range.From!.Sha, StringComparison.Ordinal);
        Assert.Null(SuspectCommits.Range(deploys, Now.AddHours(-40)));
        Assert.Null(SuspectCommits.Range(new[] { Deploy("aaa", 30) }, Now)!.Value.From);
    }

    [Fact]
    public void A_patch_touches_a_line_when_a_change_is_within_three_lines()
    {
        const string patch = "@@ -39,7 +39,7 @@ class\n     public X Map()\n     {\n-        var a = b.FirstOrDefault();\n+        var a = b.First();\n         return a;\n     }";
        Assert.True(SuspectCommits.Touches(patch, 42));
        Assert.True(SuspectCommits.Touches(patch, 44));
        Assert.False(SuspectCommits.Touches(patch, 60));
        Assert.False(SuspectCommits.Touches(null, 42));
    }

    [Fact]
    public void The_commit_that_changed_the_failing_line_ranks_first_and_unrelated_commits_are_left_out()
    {
        var frames = ErrorFingerprints.Frames(Stack);
        var commits = new[]
        {
            Commit("c1", "Bump Serilog (#409)", new CompareFile("Directory.Packages.props", "modified", 1, 1, "@@ -1,1 +1,1 @@")),
            Commit("c2", "Sort documents (#410)", new CompareFile("src/Acme.Binders.Application/Documents/DocumentSorter.cs", "modified", 1, 1, null)),
            Commit("c3", "Controller tweak", new CompareFile("src/Acme.Binders.Api/Controllers/DocumentsController.cs", "modified", 1, 1, "@@ -10,2 +10,2 @@\n-a\n+b")),
            Commit("c4", "Show empty binders (#412)", new CompareFile("src/Acme.Binders.Application/Documents/DocumentListMapper.cs", "modified", 1, 1,
                "@@ -40,3 +40,3 @@\n x\n-        var a = b.FirstOrDefault();\n+        var a = b.First();")),
        };

        var ranked = SuspectCommits.Rank(commits, frames);

        Assert.Equal(3, ranked.Count);
        Assert.Equal(412, ranked[0].Commit.PullRequest);
        Assert.Contains("near line 42, the failing line", ranked[0].Reasons[0], StringComparison.Ordinal);
        Assert.Contains("in the stack trace", ranked[1].Reasons[0], StringComparison.Ordinal);
        Assert.Contains("next to DocumentListMapper.cs", ranked[2].Reasons[0], StringComparison.Ordinal);
        Assert.DoesNotContain(ranked, s => s.Commit.PullRequest == 409);
        Assert.Empty(SuspectCommits.Rank(commits, Array.Empty<CodeFrame>()));
    }

    [Fact]
    public void Pull_requests_are_read_from_squash_and_merge_messages()
    {
        Assert.Equal(412, SuspectCommits.PullRequestOf("Show empty binders (#412)\n\nbody"));
        Assert.Equal(7, SuspectCommits.PullRequestOf("Merge pull request #7 from acme/x"));
        Assert.Null(SuspectCommits.PullRequestOf("Fix #12 in the middle"));
    }

    [Fact]
    public void Compare_and_commit_answers_are_read()
    {
        using var compare = JsonDocument.Parse("""{"commits":[{"sha":"abc1234def","commit":{"message":"Fix (#5)\n\nmore","author":{"name":"Anna","date":"2026-11-24T09:00:00Z"}},"author":{"login":"anna"}}]}""");
        var listed = Assert.Single(SuspectCommits.ParseCompare(compare.RootElement));
        Assert.Equal("Fix (#5)", listed.Message);
        Assert.Equal("anna", listed.Author);
        Assert.Equal(5, listed.PullRequest);
        Assert.Empty(listed.Files);

        using var commit = JsonDocument.Parse("""{"sha":"abc","commit":{"message":"m","author":{"name":"Bo"}},"files":[{"filename":"src/a.cs","status":"modified","additions":2,"deletions":1,"patch":"@@ -1 +1 @@"}]}""");
        var read = SuspectCommits.ParseCommit(commit.RootElement)!;
        Assert.Equal("Bo", read.Author);
        Assert.Equal("src/a.cs", Assert.Single(read.Files).Path);
        Assert.Null(SuspectCommits.ParseCommit(null));
    }

    [Fact]
    public void Suspects_are_looked_for_only_when_the_error_came_with_a_change()
    {
        var g = Group();
        Assert.Equal(g.FirstSeen, SuspectCommits.When(g, GroupStatus.New, null, null));
        Assert.Equal(g.FirstSeen, SuspectCommits.When(g, GroupStatus.Returned, null, null));
        Assert.Equal(Now.AddHours(-1), SuspectCommits.When(g, GroupStatus.Rising, Now.AddHours(-1), null));
        Assert.Null(SuspectCommits.When(g, GroupStatus.Ongoing, Now.AddHours(-1), null));
        Assert.Null(SuspectCommits.When(g, GroupStatus.Rising, null, null));
    }

    [Fact]
    public void The_report_reads_as_text_for_claude()
    {
        var frames = ErrorFingerprints.Frames(Stack);
        var suspects = SuspectCommits.Rank(new[] { Commit("c4", "Show empty binders (#412)", new CompareFile("src/Acme.Binders.Application/Documents/DocumentListMapper.cs", "modified", 1, 1, null)) }, frames);
        var report = new SuspectReport(Deploy("aaa", 20), Deploy("bbb", 1), suspects, 3, frames);
        var text = SuspectCommits.Describe(report);
        Assert.Contains("3 commits since aaa0000", text, StringComparison.Ordinal);
        Assert.Contains("(#412) by anna: Show empty binders (#412)", text, StringComparison.Ordinal);
        Assert.Contains("No commit in", SuspectCommits.Describe(report with { Suspects = Array.Empty<SuspectCommit>() }), StringComparison.Ordinal);
    }

    // ---- known issues ----

    [Fact]
    public void Markers_are_stable_hashes_that_issues_carry_and_the_page_finds_again()
    {
        var marker = ErrorIssueMarker.For("Binders-API", "k");
        Assert.Equal(marker, ErrorIssueMarker.For("binders-api", "k"));
        Assert.Matches("^cshubben-error-[0-9a-f]{12}$", marker);
        Assert.Equal(new[] { marker }, ErrorIssueMarker.Find("text\n" + ErrorIssueMarker.Line(marker)));

        var draft = ErrorIssue.Draft("binders-api", Group(), GroupStatus.New, "acme/api", null, null, Now);
        Assert.Contains(marker, draft.Description, StringComparison.Ordinal);
    }

    [Fact]
    public void An_open_issue_wins_over_a_closed_one_for_the_same_error()
    {
        var marker = ErrorIssueMarker.For("binders-api", "k");
        var closed = new KnownIssue("API-1", "old", "Done", true, "u1", ErrorIssueMarker.Line(marker), Now.AddDays(-1));
        var open = new KnownIssue("API-2", "new", "In Progress", false, "u2", "see " + marker, Now.AddDays(-5));
        var other = new KnownIssue("API-3", "x", "Todo", false, "u3", "no marker", Now);

        var matched = ErrorIssueMarker.Match("binders-api", new[] { Group() }, new[] { closed, open, other });

        Assert.Equal("API-2", matched["k"].Identifier);
        Assert.Equal("API-1", ErrorIssueMarker.Match("binders-api", new[] { Group() }, new[] { closed })["k"].Identifier);
        Assert.Empty(ErrorIssueMarker.Match("other-api", new[] { Group() }, new[] { open }));
        Assert.Equal("API-2 · In Progress", ErrorIssueMarker.Label(open));
    }

    [Fact]
    public void The_linear_query_looks_for_any_marker_in_descriptions()
    {
        var request = LinearQueries.IssuesContaining(new[] { "cshubben-error-a", "cshubben-error-b" }, 50);
        var json = JsonSerializer.Serialize(request.Variables);
        Assert.Contains("issues(filter: $filter", request.Query, StringComparison.Ordinal);
        Assert.Contains("\"or\":[{\"description\":{\"contains\":\"cshubben-error-a\"}},{\"description\":{\"contains\":\"cshubben-error-b\"}}]", json, StringComparison.Ordinal);
    }

    // ---- release health ----

    private static int[] Counts(Func<int, int> perBucket)
    {
        var counts = new int[Window.Buckets];
        for (var i = 0; i < counts.Length; i++) counts[i] = perBucket(i);
        return counts;
    }

    [Fact]
    public void A_deployment_after_which_errors_jump_is_worse_and_counts_its_new_errors()
    {
        var deploy = Deploy("bbb", 1);
        var at = Window.IndexOf(deploy.DeployedAt);
        var counts = Counts(i => i >= at ? 6 : 1);
        var fresh = Group(new GroupHistory(14, null, null), first: deploy.DeployedAt.AddMinutes(5));

        var row = Assert.Single(ReleaseHealth.Build(counts, Window, new[] { deploy }, new[] { fresh }, Now));

        Assert.Equal(ReleaseVerdict.Worse, row.Verdict);
        Assert.Equal(12, row.BeforePerHour, 3);
        Assert.Equal(72, row.AfterPerHour, 3);
        Assert.Equal(1, row.NewErrors);
        Assert.Equal("12 → 72 errors / h", ReleaseHealth.Rates(row));
        Assert.Contains("(worse), 1 new kind of error", ReleaseHealth.Describe(row), StringComparison.Ordinal);
    }

    [Fact]
    public void Steady_errors_are_no_change_a_drop_is_better_and_a_fresh_deployment_is_too_early()
    {
        var steady = Assert.Single(ReleaseHealth.Build(Counts(_ => 2), Window, new[] { Deploy("a", 3) }, null, Now));
        Assert.Equal(ReleaseVerdict.Same, steady.Verdict);

        var deploy = Deploy("b", 2);
        var at = Window.IndexOf(deploy.DeployedAt);
        var better = Assert.Single(ReleaseHealth.Build(Counts(i => i >= at ? 0 : 3), Window, new[] { deploy }, null, Now));
        Assert.Equal(ReleaseVerdict.Better, better.Verdict);

        var early = Assert.Single(ReleaseHealth.Build(Counts(_ => 2), Window, new[] { Deploy("c", 0.1) }, null, Now));
        Assert.Equal(ReleaseVerdict.TooEarly, early.Verdict);
        Assert.Empty(ReleaseHealth.Build(Counts(_ => 2), Window, new[] { Deploy("d", 30) }, null, Now));
    }

    [Fact]
    public void The_compared_time_stops_at_the_deployments_next_to_it()
    {
        var rows = ReleaseHealth.Build(Counts(_ => 1), Window, new[] { Deploy("a", 3), Deploy("b", 2.5), Deploy("c", 1) }, null, Now);
        var middle = rows.Single(r => r.Deploy.Sha.StartsWith('b'));
        Assert.Equal(TimeSpan.FromMinutes(30), middle.Before);
        Assert.Equal(TimeSpan.FromMinutes(90), middle.After);
        Assert.Equal(new[] { 'c', 'b', 'a' }, rows.Select(r => r.Deploy.Sha[0]).ToArray());
    }

    // ---- the whole request ----

    [Fact]
    public void The_operation_query_reads_every_table_near_the_error_for_one_id_only()
    {
        var kql = AzureKql.Operation("4bf92f3577b34da6a3ce929d0e0e4736", Now);
        foreach (var table in new[] { "AppRequests", "AppDependencies", "AppExceptions", "AppTraces" }) Assert.Contains("(" + table + " | where", kql, StringComparison.Ordinal);
        Assert.Contains("OperationId == \"4bf92f3577b34da6a3ce929d0e0e4736\"", kql, StringComparison.Ordinal);
        Assert.Contains("datetime(2026-11-24T11:00:00.0000000Z)", kql, StringComparison.Ordinal);
        Assert.EndsWith("| top 300 by TimeGenerated asc", kql, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => AzureKql.Operation("x\" or 1==1", Now));
        Assert.False(OperationIds.IsValid("short"));
    }

    [Fact]
    public void Operation_rows_become_steps_and_text_with_offsets()
    {
        var text = """
          {"results":[
          {"TimeGenerated":"2026-11-24T11:59:58.500Z","Kind":"dependency","App":"binders-api","Name":"SQL","DurationMs":38,"Success":true,"Result":"0","Target":"db","Detail":"SELECT 1"},
          {"TimeGenerated":"2026-11-24T11:59:58Z","Kind":"request","App":"binders-api","Name":"GET /x","DurationMs":"1780","Success":"False","Result":"500","Target":"","Detail":"https://h/x"},
          {"TimeGenerated":"2026-11-24T11:59:59.7Z","Kind":"exception","App":"binders-api","Name":"System.InvalidOperationException","DurationMs":null,"Success":false,"Result":"","Target":"","Detail":"mail anna@example.com"}]}
          """;
        var trace = AzureKql.ParseOperation(text, "op");

        Assert.Equal(new[] { "request", "dependency", "exception" }, trace.Steps.Select(s => s.Kind).ToArray());
        Assert.False(trace.Steps[0].Success);
        Assert.Equal(1780, trace.Steps[0].DurationMs);
        Assert.Null(trace.Steps[2].DurationMs);

        var described = OperationText.Describe(trace);
        Assert.Contains("+0 ms request GET /x · binders-api · 1.8 s · 500 · failed", described, StringComparison.Ordinal);
        Assert.Contains("+500 ms dependency SQL · binders-api · db · 38 ms", described, StringComparison.Ordinal);
        Assert.DoesNotContain("anna@example.com", described, StringComparison.Ordinal);
    }

    [Fact]
    public void Log_lines_keep_a_usable_operation_id()
    {
        var lines = AzureKql.ParseLines("""{"results":[{"TimeGenerated":"2026-11-24T11:00:00Z","Pod":"p","Level":"Error","Message":"a","OperationId":"4bf92f3577b34da6a3ce929d0e0e4736"},{"TimeGenerated":"2026-11-24T11:01:00Z","Pod":"p","Level":"Error","Message":"b","OperationId":"bad id!"}]}""", "binders-api");
        Assert.Equal("4bf92f3577b34da6a3ce929d0e0e4736", lines[0].OperationId);
        Assert.Null(lines[1].OperationId);
        Assert.Contains("OperationId", AzureKql.ErrorLines(Window, "binders-api", false, 10), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_operation_lookup_defaults_to_the_error_and_shows_only_bound_applications()
    {
        var backend = new OperationBackend();
        var tools = new ErrorToolSet(backend);
        using var empty = JsonDocument.Parse("{}");

        var result = await tools.CallAsync("get_operation", empty.RootElement, CancellationToken.None);

        Assert.False(result.IsError);
        Assert.Contains("binders-api", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-api", result.Text, StringComparison.Ordinal);
        Assert.Contains("1 steps in applications that are not bound were left out", result.Text, StringComparison.Ordinal);
        Assert.Equal("4bf92f3577b34da6a3ce929d0e0e4736", backend.Asked);
        Assert.Contains(ErrorToolSet.QualifiedNames, n => n == "mcp__cshubben__get_operation");

        using var bad = JsonDocument.Parse("""{"operation_id":"no way"}""");
        Assert.True((await tools.CallAsync("get_operation", bad.RootElement, CancellationToken.None)).IsError);
    }

    // ---- slower than a week ago ----

    [Fact]
    public void Regression_queries_compare_the_same_hours_a_week_ago_and_rank_by_time_added()
    {
        var calls = AzureKql.CallRegressions(Window, "binders-api", 15);
        Assert.Contains("datetime(2026-11-16T12:00:00.0000000Z)", calls, StringComparison.Ordinal);
        Assert.Contains("join kind=inner before on Type, Target, Name", calls, StringComparison.Ordinal);
        Assert.Contains("P95Now >= 1.25 * P95Before", calls, StringComparison.Ordinal);
        Assert.Contains("| top 15 by AddedMs desc", calls, StringComparison.Ordinal);
        Assert.Contains("AppRequests", AzureKql.RequestRegressions(Window, "binders-api", 15), StringComparison.Ordinal);

        var rows = AzureKql.ParseRegressions("""{"results":[{"Kind":"call","Type":"SQL","Target":"db","Name":"SELECT ?","CountNow":2310,"CountBefore":2050,"AvgNow":"40","AvgBefore":10,"P95Now":480,"P95Before":120,"AddedMs":69300}]}""");
        var r = Assert.Single(rows);
        Assert.Equal(2310, r.CountNow);

        var report = new PerformanceReport(true, Array.Empty<SlowCall>(), Array.Empty<SlowRequest>(), Array.Empty<RepeatedCall>(), Array.Empty<string>(), rows);
        Assert.False(report.IsEmpty);
        var text = PerformanceText.Report(report, "binders-api", PerformanceSection.Slower);
        Assert.Contains("Slower than the same 24 hours a week ago", text, StringComparison.Ordinal);
        Assert.Contains("SQL · db: p95 120 ms → 480 ms, 2,310 calls (2,050 a week ago), +1.2 min in total", text, StringComparison.Ordinal);
    }

    // ---- toasts ----

    [Fact]
    public void A_spike_that_began_just_before_the_app_started_is_reported_by_the_first_check()
    {
        var fresh = new WatchedErrorSpike("binders-api", "binders-api:1", "x", Now.AddMinutes(-10));
        var old = new WatchedErrorSpike("other-api", "other-api:1", "x", Now.AddHours(-3));

        var e = Assert.Single(WatchDiff.Errors(null, new[] { fresh, old }, Now));
        Assert.Equal("binders-api", e.Detail);
        Assert.Empty(WatchDiff.Errors(null, new[] { fresh }));
        Assert.Empty(WatchDiff.Errors(null, new[] { new WatchedErrorSpike("x", "x:1", "x") }, Now));
    }

    // ---- what Claude is shown ----

    [Fact]
    public void The_evidence_names_the_issue_the_suspects_and_how_each_deployment_did()
    {
        var deploy = Deploy("bbb", 1);
        var at = Window.IndexOf(deploy.DeployedAt);
        var counts = Counts(i => i >= at ? 6 : 1);
        var app = new AppSpike("binders-api", counts, counts.Sum(), 6, 1, 6, Trend.Up, true);
        var group = Group();
        var frames = ErrorFingerprints.Frames(Stack);
        var suspects = SuspectCommits.Rank(new[] { Commit("c4", "Show empty binders (#412)", new CompareFile("src/Acme.Binders.Application/Documents/DocumentListMapper.cs", "modified", 1, 1, null)) }, frames);
        var issue = new KnownIssue("API-257", "Null in mapper", "Done", true, "u", "", Now);
        var evidence = new ErrorEvidence(app, Window, null, null, null, true, new[] { group }, new[] { deploy })
            .ForGroup(GroupStatus.New, null, issue) with { Suspects = new SuspectReport(null, deploy, suspects, 1, frames) };

        var text = ErrorEvidenceText.Render(evidence, group, Now, s => s ?? "");

        Assert.Contains("tracked in Linear as API-257 (Done)", text, StringComparison.Ordinal);
        Assert.Contains("the error is still happening", text, StringComparison.Ordinal);
        Assert.Contains("Show empty binders (#412)", text, StringComparison.Ordinal);
        Assert.Contains("errors 12 / h in the 2 h before, 72 / h in the 1 h after (worse)", text, StringComparison.Ordinal);
        Assert.Contains("Linear issue API-257", ErrorEvidenceText.Describe(evidence, group), StringComparison.Ordinal);
    }

    // ---- demo ----

    [Fact]
    public async Task The_demo_closes_the_loop_too()
    {
        var source = new DemoErrorSource(() => Now);
        var groups = await source.LoadGroupsAsync("binders-api");
        var fresh = groups.Single(g => (g.Method ?? "").Contains("DocumentListMapper", StringComparison.Ordinal));

        var report = DemoErrorSource.SuspectsFor("binders-api", fresh, Now)!;
        Assert.Equal(412, report.Suspects[0].Commit.PullRequest);
        Assert.DoesNotContain(report.Suspects, s => s.Commit.PullRequest == 409);

        var permissions = groups.Single(g => g.Title.Contains("PolicyServerRuntimeRepository", StringComparison.Ordinal));
        Assert.Equal(DemoErrorSource.KnownIssueMarker(), ErrorIssueMarker.For("binders-api", permissions.Key));

        Assert.NotNull(fresh.Samples![0].OperationId);
        Assert.False((await ((IErrorSource)source).LoadOperationAsync(fresh.Samples[0].OperationId!, Now))!.IsEmpty);
        Assert.NotEmpty((await source.LoadPerformanceAsync("binders-api")).Slower);
    }

    private sealed class OperationBackend : IErrorToolBackend
    {
        public string? Asked { get; private set; }

        public string App => "binders-api";

        public IReadOnlyList<string> Apps { get; } = new[] { "binders-api", "properties-api" };

        public DateTimeOffset At => Now;

        public string? Repo => null;

        public IReadOnlyList<string> Repos { get; } = Array.Empty<string>();

        public string? DeployedSha => null;

        public string DefaultBranch => "main";

        public string? OperationId => "4bf92f3577b34da6a3ce929d0e0e4736";

        public Task<OperationTrace?> OperationAsync(string operationId, DateTimeOffset around, CancellationToken cancellationToken)
        {
            Asked = operationId;
            return Task.FromResult<OperationTrace?>(new OperationTrace(operationId, new[]
            {
                new OperationStep(Now, "request", "binders-api", "GET /x", 10, true, "200", "", ""),
                new OperationStep(Now.AddMilliseconds(5), "dependency", "secret-api", "GET /y", 3, true, "200", "secret-api", ""),
            }));
        }

        public Task<IReadOnlyList<LogEntry>> LogLinesAsync(string app, string? pod, DateTimeOffset from, DateTimeOffset to, int limit, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<LogEntry>>(Array.Empty<LogEntry>());

        public Task<RepoFile?> ReadFileAsync(string repo, string path, string reference, CancellationToken cancellationToken) => Task.FromResult<RepoFile?>(null);

        public Task<IReadOnlyList<RepoTreeEntry>?> ListFilesAsync(string repo, string path, string reference, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<RepoTreeEntry>?>(null);

        public Task<RepoCompare?> CompareAsync(string repo, string baseRef, string headRef, CancellationToken cancellationToken) => Task.FromResult<RepoCompare?>(null);

        public Task<IReadOnlyList<string>> SearchCodeAsync(string repo, string query, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
    }
}

public class LatestCodeTests
{
    [Fact]
    public void Without_a_deployment_the_history_is_asked_for_each_stack_file_with_and_without_src()
    {
        var frames = new[] { new CodeFrame("A.Run", "Proj/A.cs", 3), new CodeFrame("B.Run", "src/Proj/B.cs", 9), new CodeFrame("A.Again", "Proj/A.cs", 7), new CodeFrame("C.Run", "Proj/C.cs", 1), new CodeFrame("D.Run", "Proj/D.cs", 1) };
        Assert.Equal(new[] { "src/Proj/A.cs", "Proj/A.cs", "src/Proj/B.cs", "src/Proj/C.cs", "Proj/C.cs" }, SuspectCommits.HistoryPaths(frames));
    }

    [Fact]
    public void A_commit_list_is_read_and_a_report_without_deployment_says_so()
    {
        using var list = System.Text.Json.JsonDocument.Parse("""[{"sha":"abc1234","commit":{"message":"Map empty lists (#88)","author":{"name":"Bo","date":"2026-11-24T08:00:00Z"}}}]""");
        var commit = Assert.Single(SuspectCommits.ParseCommitList(list.RootElement));
        Assert.Equal(88, commit.PullRequest);

        var report = new SuspectReport(null, null, Array.Empty<SuspectCommit>(), 4, Array.Empty<CodeFrame>());
        Assert.Contains("the default branch in the 14 days before the error (no deployment was known)", SuspectCommits.Describe(report), StringComparison.Ordinal);
    }

    [Fact]
    public void Milliseconds_from_the_query_win_over_a_time_printed_without_them()
    {
        var trace = AzureKql.ParseOperation("""{"results":[{"TimeGenerated":"2026-11-24T11:59:58Z","UnixMs":1764158398250,"Kind":"request","App":"a","Name":"GET /x"},{"TimeGenerated":"2026-11-24T11:59:58Z","UnixMs":1764158398020,"Kind":"dependency","App":"a","Name":"SQL"}]}""", "op");
        Assert.Equal(new[] { "dependency", "request" }, trace.Steps.Select(s => s.Kind).ToArray());
        Assert.Equal("+230 ms", OperationText.Offset(trace.Steps[1], trace.Steps[0].At));

        var lines = AzureKql.ParseLines("""{"results":[{"TimeGenerated":"2026-11-24T11:59:58Z","UnixMs":1764158398250,"Pod":"p","Level":"Error","Message":"m"}]}""", "a");
        Assert.Equal(250, lines[0].At.Millisecond);
        Assert.Contains("datetime_diff('millisecond'", AzureKql.Operation("4bf92f3577b34da6a3ce929d0e0e4736", DateTimeOffset.UnixEpoch.AddYears(56)), StringComparison.Ordinal);
    }

    [Fact]
    public void Claude_is_told_when_the_code_is_the_latest_and_to_read_what_its_answer_depends_on()
    {
        Assert.Contains("the latest commit on the default branch. No deployment was found", CodeWorktree.PromptRules("acme/api", new string('a', 40), 25, deployed: false), StringComparison.Ordinal);
        Assert.Contains("the commit that was deployed", CodeWorktree.PromptRules("acme/api", new string('a', 40), 25), StringComparison.Ordinal);
        var prompt = ErrorPrompts.WithTools(new ErrorPrompt("s", "u", 0));
        Assert.Contains("read it with get_file or find it with search_code before you conclude", prompt.SystemPrompt, StringComparison.Ordinal);
    }
}

public class ExpectedErrorTests
{
    private const string Refused = "Can not delete property with id: [1], as it is connected to resources\n"
        + "iBinder.BuildingBlocks.Core.Exceptions.DomainRuleException: Can not delete property with id: [1], as it is connected to resources\n"
        + "   at Properties.Core.Services.PropertyService.Delete in /src/Properties.Core/Services/PropertyService.cs:line 238";

    [Fact]
    public void Rule_and_validation_exceptions_are_expected_rejections_with_a_hint()
    {
        var fp = ErrorFingerprints.Of(Refused);
        Assert.Equal(ErrorKind.Expected, fp.Kind);
        Assert.Contains("Expected rejection: DomainRuleException", fp.Hint, StringComparison.Ordinal);
        Assert.Contains("DomainRuleException · PropertyService.cs:238", fp.Title, StringComparison.Ordinal);

        Assert.True(ExpectedErrors.IsExpected("FluentValidation.ValidationException"));
        Assert.True(ExpectedErrors.IsExpected("Outer+NotFoundException"));
        Assert.False(ExpectedErrors.IsExpected("System.NullReferenceException"));
        Assert.Equal(ErrorKind.Exception, ErrorFingerprints.Of("System.NullReferenceException: x\n   at A.B in /src/A/B.cs:line 1").Kind);
    }

    [Fact]
    public void Expected_rejections_sort_below_real_errors_are_low_priority_and_raise_no_toast()
    {
        var now = new DateTimeOffset(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);
        var window = ErrorWindow.Default(now);
        var expected = ErrorGrouping.Group(Enumerable.Range(0, 50).Select(i => new LogEntry(now.AddMinutes(-i - 1), "a", "p", "Error", Refused)).ToList(), window).Single();
        var real = ErrorGrouping.Group(new[] { new LogEntry(now.AddMinutes(-2), "a", "p", "Error", "System.NullReferenceException: x\n   at A.B in /src/A/B.cs:line 1") }, window).Single();

        var ordered = GroupOrdering.Order(new[] { expected, real }, GroupSort.Frequent, window, now);
        Assert.Same(real, ordered[0]);
        Assert.Same(expected, GroupOrdering.Order(new[] { expected, real }, GroupSort.Latest, window, now)[0]);
        Assert.Equal(4, ErrorIssue.PriorityOf(expected, GroupStatus.New));
        Assert.Same(real, ErrorTriageSelection.Pick(new[] { expected, real }, window, now, true));

        var row = new SignatureRow("a", "x|1", 3, now.AddMinutes(-5), now.AddMinutes(-1), new[] { "p" }, new LogEntry(now, "a", "p", "Error", Refused), Array.Empty<int>(), null, null);
        Assert.Empty(SignatureGrouping.New(new[] { row }, 14));
        Assert.Contains("Expected rejection", ErrorReport.Group("a", expected, GroupStatus.Ongoing, null, null, null, now), StringComparison.Ordinal);
    }
}
