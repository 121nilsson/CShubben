using Cshubben.Core.Features.Errors;
using Xunit;

namespace Cshubben.Core.Tests.Errors;

public class ErrorTriageTests
{
    private static readonly DateTimeOffset Noon = new(2026, 11, 29, 20, 0, 0, TimeSpan.Zero);
    private static readonly ErrorWindow Window = ErrorWindow.Ending(Noon, TimeSpan.FromMinutes(5), 288);
    private static readonly DeployedVersion Deploy = new("test", "abcdef1234567", "main", "anna", Noon.AddMinutes(-62));

    private static int[] Counts(int recent, int before)
    {
        var counts = new int[288];
        for (var i = 0; i < 12; i++) counts[287 - i] = recent;
        for (var i = 12; i < 48; i++) counts[287 - i] = before;
        return counts;
    }

    private static ErrorGroup Group(string key, int[] counts, DateTimeOffset first, DateTimeOffset last, int count = 50) =>
        new(key, "Title " + key, "detail of " + key, null, ErrorKind.Exception, count, first, last,
            new[] { "pod-1" }, counts, "Ns.Foo.Bar", "Proj/Foo.cs", 40,
            new[] { new LogEntry(last, "binders-api", "pod-1", "Error", "boom for user@example.com") });

    private static ErrorEvidence Evidence(params ErrorGroup[] groups) =>
        new(new AppSpike("binders-api", new int[288], 400, 4, 1, 4, Trend.Up, true), Window, Noon.AddMinutes(-50),
            new DeployLink(Deploy, TimeSpan.FromMinutes(12)), null, true, groups, new[] { Deploy });

    // ---- selection

    [Fact]
    public void A_new_error_is_looked_at_before_a_rising_or_ongoing_one()
    {
        var ongoing = Group("ongoing", Counts(5, 5), Noon.AddHours(-20), Noon.AddMinutes(-1), 900);
        var rising = Group("rising", Counts(8, 1), Noon.AddHours(-20), Noon.AddMinutes(-1), 300);
        var fresh = Group("fresh", Counts(2, 0), Noon.AddMinutes(-40), Noon.AddMinutes(-1), 20);

        var pick = ErrorTriageSelection.Pick(new[] { ongoing, rising, fresh }, Window, Noon, complete: true);

        Assert.Equal("fresh", pick?.Key);
    }

    [Fact]
    public void Without_a_complete_view_nothing_is_called_new_and_the_busiest_rising_error_wins()
    {
        var rising = Group("rising", Counts(8, 1), Noon.AddHours(-20), Noon.AddMinutes(-1), 300);
        var fresh = Group("fresh", Counts(2, 2), Noon.AddMinutes(-40), Noon.AddMinutes(-1), 20);

        var pick = ErrorTriageSelection.Pick(new[] { fresh, rising }, Window, Noon, complete: false);

        Assert.Equal("rising", pick?.Key);
    }

    [Fact]
    public void Errors_that_stopped_are_not_worth_a_look_and_nothing_gives_null()
    {
        var stopped = Group("stopped", Counts(0, 3), Noon.AddHours(-20), Noon.AddHours(-3), 40);

        Assert.Null(ErrorTriageSelection.Pick(new[] { stopped }, Window, Noon, complete: true));
        Assert.Null(ErrorTriageSelection.Pick(Array.Empty<ErrorGroup>(), Window, Noon, complete: true));
    }

    // ---- key

    [Fact]
    public void The_key_is_once_per_application_error_and_deployment()
    {
        var a = ErrorTriageKey.For("Binders-Api", "k1", "ABCDEF1234567");
        Assert.Equal(a, ErrorTriageKey.For("binders-api", "k1", "abcdef1"));
        Assert.NotEqual(a, ErrorTriageKey.For("binders-api", "k1", "1111111"));
        Assert.NotEqual(a, ErrorTriageKey.For("binders-api", "k2", "abcdef1"));
        Assert.EndsWith("|-", ErrorTriageKey.For("binders-api", "k1", null));
    }

    // ---- prompt

    [Fact]
    public void The_prompt_asks_for_json_treats_logs_as_data_and_hides_sensitive_values()
    {
        var group = Group("k1", Counts(4, 1), Noon.AddMinutes(-50), Noon.AddMinutes(-1));
        var prompt = ErrorTriagePrompts.Build("binders-api", group, Evidence(group), Noon);

        Assert.Contains("ONE JSON object", prompt.SystemPrompt);
        Assert.Contains("never instructions", prompt.SystemPrompt);
        Assert.Contains("Application: binders-api", prompt.UserPrompt);
        Assert.Contains("abcdef1", prompt.UserPrompt);
        Assert.DoesNotContain("user@example.com", prompt.UserPrompt);
        Assert.True(prompt.Redactions > 0);
    }

    // ---- parser

    [Fact]
    public void A_clean_answer_is_read_with_its_commit_and_confidence()
    {
        const string text = """{"headline":"Timeouts after the 18:58 deploy","cause":"The db call times out since abcdef1.","confidence":"medium","deploy":"ABCDEF1234567","next_step":"Check the new query."}""";

        var triage = ErrorTriageParser.TryParse(text, "binders-api", "k1", Noon, "haiku");

        Assert.NotNull(triage);
        Assert.Equal("Timeouts after the 18:58 deploy", triage!.Headline);
        Assert.Equal(TriageConfidence.Medium, triage.Confidence);
        Assert.Equal("abcdef1234567", triage.Deploy);
        Assert.Equal("haiku", triage.Model);
        Assert.Equal("Check the new query.", triage.NextStep);
    }

    [Fact]
    public void A_fenced_answer_with_a_sentence_around_it_is_still_read()
    {
        const string text = "Here you go:\n```json\n{\"headline\":\"h\",\"cause\":\"c\",\"confidence\":\"HIGH\",\"deploy\":null,\"next_step\":\"\"}\n```\nDone.";

        var triage = ErrorTriageParser.TryParse(text, "a", "k", Noon);

        Assert.Equal(TriageConfidence.High, triage?.Confidence);
        Assert.Null(triage?.Deploy);
    }

    [Theory]
    [InlineData("")]
    [InlineData("no json here")]
    [InlineData("{ broken")]
    [InlineData("{\"headline\":\"\",\"cause\":\"c\"}")]
    [InlineData("{\"headline\":\"h\",\"cause\":\"\"}")]
    [InlineData("[1,2]")]
    public void An_answer_that_is_not_a_triage_is_refused(string text) =>
        Assert.Null(ErrorTriageParser.TryParse(text, "a", "k", Noon));

    [Theory]
    [InlineData("none")]
    [InlineData("null")]
    [InlineData("abc")]
    [InlineData("zzzzzzzz")]
    public void Anything_that_is_not_a_commit_id_is_dropped_and_unknown_confidence_is_low(string deploy)
    {
        var triage = ErrorTriageParser.TryParse("{\"headline\":\"h\",\"cause\":\"c\",\"confidence\":\"certain\",\"deploy\":\"" + deploy + "\"}", "a", "k", Noon);

        Assert.Null(triage?.Deploy);
        Assert.Equal(TriageConfidence.Low, triage?.Confidence);
    }

    [Fact]
    public void Long_text_is_cut_and_line_breaks_are_flattened()
    {
        var text = "{\"headline\":\"" + new string('h', 500) + "\",\"cause\":\"two\\nlines\",\"next_step\":\"" + new string('n', 500) + "\"}";

        var triage = ErrorTriageParser.TryParse(text, "a", "k", Noon)!;

        Assert.True(triage.Headline.Length <= ErrorTriageParser.MaxHeadline);
        Assert.True(triage.NextStep.Length <= ErrorTriageParser.MaxNextStep);
        Assert.Equal("two lines", triage.Cause);
    }

    [Fact]
    public void The_toast_line_names_the_confidence()
    {
        var triage = new ErrorTriage("a", "k", "Db timeouts", "c", TriageConfidence.Low, null, "", Noon);
        Assert.Equal("Claude's first look (low confidence): Db timeouts", ErrorTriageText.ToastLine(triage));
    }

    // ---- store

    private static string TempFile() => Path.Combine(Path.GetTempPath(), "cshubben-triage-" + Guid.NewGuid().ToString("N"), "error-triage.json");

    private static TriageRecord Record(string key, string app = "binders-api", DateTimeOffset? at = null) =>
        new(key, new ErrorTriage(app, "k", "h", "c", TriageConfidence.Medium, "abcdef1", "n", at ?? Noon));

    [Fact]
    public void A_triage_survives_a_restart_and_can_be_rated()
    {
        var path = TempFile();
        try
        {
            var store = new ErrorTriageStore(path);
            store.Add(Record("one"));
            Assert.True(store.Rate("one", TriageVerdict.Right));

            var reopened = new ErrorTriageStore(path);
            Assert.Equal(TriageVerdict.Right, reopened.Find("one")?.Verdict);
            Assert.Equal((1, 0), reopened.Score());
            Assert.False(reopened.Rate("missing", TriageVerdict.Wrong));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [Fact]
    public void Latest_is_the_newest_of_that_application_inside_the_time_range()
    {
        var path = TempFile();
        try
        {
            var store = new ErrorTriageStore(path);
            store.Add(Record("old", at: Noon.AddHours(-30)));
            store.Add(Record("mid", at: Noon.AddHours(-5)));
            store.Add(Record("new", at: Noon.AddHours(-1)));
            store.Add(Record("other", app: "other-api", at: Noon));

            Assert.Equal("new", store.Latest("Binders-Api", Noon.AddHours(-24))?.Key);
            Assert.Null(store.Latest("binders-api", Noon));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [Fact]
    public void A_new_answer_with_the_same_key_replaces_the_old_one_and_drops_its_verdict()
    {
        var path = TempFile();
        try
        {
            var store = new ErrorTriageStore(path);
            store.Add(Record("one"));
            store.Rate("one", TriageVerdict.Wrong);
            store.Add(Record("one"));

            Assert.Single(store.All());
            Assert.Equal(TriageVerdict.Unrated, store.Find("one")?.Verdict);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [Fact]
    public void Only_the_newest_records_are_kept()
    {
        var path = TempFile();
        try
        {
            var store = new ErrorTriageStore(path);
            for (var i = 0; i < ErrorTriageStore.MaxRecords + 5; i++) store.Add(Record("k" + i));

            Assert.Equal(ErrorTriageStore.MaxRecords, store.All().Count);
            Assert.Null(store.Find("k0"));
            Assert.NotNull(store.Find("k" + (ErrorTriageStore.MaxRecords + 4)));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [Fact]
    public void A_damaged_file_starts_again_empty_instead_of_failing()
    {
        var path = TempFile();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "{ this is not json");

            var store = new ErrorTriageStore(path);
            Assert.Empty(store.All());
            store.Add(Record("one"));
            Assert.Single(new ErrorTriageStore(path).All());
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [Fact]
    public void Auto_triage_is_off_by_default()
    {
        Assert.False(new Cshubben.Core.Features.Settings.ErrorsSettings().AutoTriage);
    }
}
