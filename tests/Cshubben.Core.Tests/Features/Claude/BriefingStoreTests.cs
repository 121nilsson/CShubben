using Cshubben.Core.Features.Claude;
using Xunit;

namespace Cshubben.Core.Tests.Claude;

public class BriefingStoreTests
{
    private static readonly DateTimeOffset At = new(2026, 11, 30, 8, 0, 0, TimeSpan.Zero);

    private static string TempFile() => Path.Combine(Path.GetTempPath(), "cshubben-briefing-" + Guid.NewGuid().ToString("N"), "briefing.json");

    private static SavedBriefing Sample(string viewer = "alex") => new(
        viewer,
        new BriefingResult("Two things need you", "A short summary.", new[]
        {
            new BriefingItem(BriefingItemKind.Action, "Review acme/api#12", "https://github.com/acme/api/pull/12"),
            new BriefingItem(BriefingItemKind.Info, "Quiet otherwise", null),
        }),
        At, "claude-haiku-5-5", 0.004);

    private static void Cleanup(string path) => Directory.Delete(Path.GetDirectoryName(path)!, true);

    [Fact]
    public void A_saved_briefing_comes_back_complete_after_a_restart()
    {
        var path = TempFile();
        try
        {
            new BriefingStore(path).Save(Sample());

            var loaded = new BriefingStore(path).Load("alex");

            Assert.NotNull(loaded);
            Assert.Equal("Two things need you", loaded!.Result.Headline);
            Assert.Equal("A short summary.", loaded.Result.Summary);
            Assert.Equal(2, loaded.Result.Items.Count);
            Assert.Equal(BriefingItemKind.Action, loaded.Result.Items[0].Kind);
            Assert.Equal("https://github.com/acme/api/pull/12", loaded.Result.Items[0].PrUrl);
            Assert.Null(loaded.Result.Items[1].PrUrl);
            Assert.Equal(At, loaded.At);
            Assert.Equal("claude-haiku-5-5", loaded.Model);
            Assert.Equal(0.004, loaded.CostUsd);
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public void A_briefing_for_another_user_is_not_shown_and_the_name_is_compared_without_case()
    {
        var path = TempFile();
        try
        {
            var store = new BriefingStore(path);
            store.Save(Sample("Alex"));

            Assert.Null(store.Load("sam"));
            Assert.NotNull(store.Load("alex"));
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public void Saving_again_replaces_the_old_briefing()
    {
        var path = TempFile();
        try
        {
            var store = new BriefingStore(path);
            store.Save(Sample());
            store.Save(Sample() with { Result = new BriefingResult("New", "", Array.Empty<BriefingItem>()) });

            Assert.Equal("New", store.Load("alex")!.Result.Headline);
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("{ not json")]
    [InlineData("null")]
    [InlineData("{\"viewer\":\"alex\"}")]
    [InlineData("[1,2]")]
    public void A_missing_or_damaged_file_gives_nothing_instead_of_failing(string content)
    {
        var path = TempFile();
        try
        {
            Assert.Null(new BriefingStore(path).Load("alex"));

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
            Assert.Null(new BriefingStore(path).Load("alex"));
        }
        finally
        {
            if (Directory.Exists(Path.GetDirectoryName(path)!)) Cleanup(path);
        }
    }
}
