using Cshubben.Core.Features.Claude;
using Cshubben.Core.Features.Review;
using Xunit;

namespace Cshubben.Core.Tests.Review;

public class FindingOutcomeTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

    private static FindingOutcome Out(string repo, string title, bool added, int minutesAgo, FindingSeverity severity = FindingSeverity.Risk) =>
        new(repo, severity, title, added, Now.AddMinutes(-minutesAgo));

    private static string TempFile() => Path.Combine(Path.GetTempPath(), "cshubben-outcomes-" + Guid.NewGuid().ToString("N"), "finding-outcomes.json");

    private static DiffFile File1() => new("src/A.cs", null, DiffFileStatus.Modified, false, false, 1, 0, new[]
    {
        new DiffHunk("@@ -1,0 +1,1 @@", 0, 0, 1, 1, new[] { new DiffLine(DiffLineKind.Add, null, 1, "var x = 1;") }),
    });

    [Fact]
    public void Examples_are_the_newest_used_and_dismissed_findings_of_that_repository_only()
    {
        var store = new FindingOutcomeStore(null);
        store.Record(Out("acme/api", "old used", true, 500));
        store.Record(Out("acme/api", "new used", true, 5));
        store.Record(Out("acme/api", "dismissed", false, 10));
        store.Record(Out("acme/web", "other repo", true, 1));
        for (var i = 0; i < 5; i++) store.Record(Out("acme/api", "extra " + i, true, 100 + i));

        var examples = store.Examples("ACME/api");

        Assert.Equal(3, examples.Added.Count);
        Assert.Equal("new used", examples.Added[0].Title);
        Assert.Equal("dismissed", Assert.Single(examples.Dismissed).Title);
        Assert.DoesNotContain(examples.Added, o => o.Repo == "acme/web");
    }

    [Fact]
    public void Outcomes_survive_a_restart_the_newest_300_are_kept_and_a_damaged_file_is_ignored()
    {
        var path = TempFile();
        try
        {
            var store = new FindingOutcomeStore(path);
            for (var i = 0; i < FindingOutcomeStore.MaxRecords + 4; i++) store.Record(Out("r", "t" + i, i % 2 == 0, i));

            var reopened = new FindingOutcomeStore(path);
            Assert.Equal(FindingOutcomeStore.MaxRecords, reopened.Counts().Added + reopened.Counts().Dismissed);

            System.IO.File.WriteAllText(path, "{ nope");
            Assert.Equal((0, 0), new FindingOutcomeStore(path).Counts());
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [Fact]
    public void The_prompt_shows_earlier_outcomes_as_calibration_and_not_when_there_are_none()
    {
        var examples = new FindingExamples(
            new[] { Out("acme/api", "Missing null check on the lookup", true, 5, FindingSeverity.Bug) },
            new[] { Out("acme/api", "Rename this variable", false, 9, FindingSeverity.Suggestion) });

        var with = FindingsPrompts.Build("t", null, new[] { File1() }, examples);
        var without = FindingsPrompts.Build("t", null, new[] { File1() });
        var empty = FindingsPrompts.Build("t", null, new[] { File1() }, new FindingExamples(Array.Empty<FindingOutcome>(), Array.Empty<FindingOutcome>()));

        Assert.Contains("USED (became a review comment): [Bug] Missing null check on the lookup", with.UserPrompt);
        Assert.Contains("DISMISSED (not useful): [Suggestion] Rename this variable", with.UserPrompt);
        Assert.DoesNotContain("Earlier findings", without.UserPrompt);
        Assert.DoesNotContain("Earlier findings", empty.UserPrompt);
    }

    [Fact]
    public void Pull_request_context_and_its_rules_are_added_to_a_prompt_built_elsewhere()
    {
        var sha = new string('a', 40);
        var context = new PrContextData(sha, new string('b', 40),
            new[] { new PrFileChange("src/Foo.cs", "modified", 5, 1) }, Array.Empty<PrCommitLine>(), Array.Empty<PrThreadInfo>(),
            Array.Empty<PrCheckFailure>(), Array.Empty<PrLinkedItem>(), Array.Empty<PrRuleDoc>(), new[] { "linked issues" });
        var original = new PromptPair("system rules", "the task and the diff");

        var result = Prompts.WithPrContext(original, context);

        Assert.StartsWith("system rules", result.SystemPrompt);
        Assert.Contains("review thread", result.SystemPrompt);
        Assert.Contains("\"" + Prompts.BeginMarker + "\"", result.SystemPrompt);
        Assert.StartsWith("the task and the diff", result.UserPrompt);
        Assert.Contains(Prompts.BeginMarker, result.UserPrompt);
        Assert.Contains("src/Foo.cs", result.UserPrompt);
        Assert.Contains(Prompts.EndMarker, result.UserPrompt);
    }
}
