using Cshubben.Core.Features.Settings;
using Xunit;

namespace Cshubben.Core.Tests.Settings;

public sealed class SettingsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cshubben-settings-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private string File1 => Path.Combine(_dir, "settings.json");

    [Fact]
    public void Missing_file_gives_defaults()
    {
        var s = new FileSettingsStore(File1).Load();
        Assert.True(s.Notifications);
        Assert.Equal(ThemeChoice.FollowSystem, s.Theme);
        Assert.Equal(60, s.RefreshSeconds);
        Assert.Empty(s.MutedRepos);
    }

    [Fact]
    public void Save_then_load_round_trips()
    {
        var store = new FileSettingsStore(File1);
        store.Save(new AppSettings
        {
            FollowedRepos = new[] { "acme/web" },
            MutedRepos = new[] { "acme/old" },
            MutedOrgs = new[] { "noisy" },
            Notifications = false,
            ClaudeModel = "opus",
            ClaudeEffort = "high",
            Theme = "dark",
            CompactLists = true,
            SidebarCollapsed = true,
            RefreshSeconds = 120,
            NotesDirectory = "D:/notes",
        });

        var s = new FileSettingsStore(File1).Load();
        Assert.Equal(new[] { "acme/web" }, s.FollowedRepos.ToArray());
        Assert.Equal(new[] { "acme/old" }, s.MutedRepos.ToArray());
        Assert.Equal(new[] { "noisy" }, s.MutedOrgs.ToArray());
        Assert.False(s.Notifications);
        Assert.Equal("opus", s.ClaudeModel);
        Assert.Equal("high", s.ClaudeEffort);
        Assert.Equal("dark", s.Theme);
        Assert.True(s.CompactLists);
        Assert.True(s.SidebarCollapsed);
        Assert.Null(new AppSettings().SidebarCollapsed);
        Assert.Equal(120, s.RefreshSeconds);
        Assert.Equal("D:/notes", s.NotesDirectory);
        Assert.False(File.Exists(File1 + ".tmp"));
    }

    [Fact]
    public void Corrupt_file_falls_back_to_defaults()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(File1, "{ not json ]]");
        var s = new FileSettingsStore(File1).Load();
        Assert.Equal(new AppSettings().Theme, s.Theme);
        Assert.True(s.Notifications);
    }

    [Fact]
    public void Empty_file_and_null_json_fall_back_to_defaults()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(File1, "");
        Assert.Equal(60, new FileSettingsStore(File1).Load().RefreshSeconds);
        File.WriteAllText(File1, "null");
        Assert.Equal(60, new FileSettingsStore(File1).Load().RefreshSeconds);
    }

    [Fact]
    public void Partial_file_keeps_defaults_for_missing_fields()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(File1, "{ \"theme\": \"light\" }");
        var s = new FileSettingsStore(File1).Load();
        Assert.Equal("light", s.Theme);
        Assert.True(s.Notifications);
        Assert.Equal(60, s.RefreshSeconds);
    }

    [Fact]
    public void Unknown_theme_and_bad_interval_are_repaired()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(File1, "{ \"theme\": \"neon\", \"refreshSeconds\": 1, \"mutedRepos\": [\"bad name\", \"a/b\", \"A/B\"] }");
        var s = new FileSettingsStore(File1).Load();
        Assert.Equal(ThemeChoice.FollowSystem, s.Theme);
        Assert.Equal(60, s.RefreshSeconds);
        Assert.Equal(new[] { "a/b" }, s.MutedRepos.ToArray());
    }

    [Fact]
    public void Save_creates_the_directory()
    {
        var store = new FileSettingsStore(Path.Combine(_dir, "deep", "settings.json"));
        store.Save(new AppSettings { Theme = "dark" });
        Assert.Equal("dark", store.Load().Theme);
    }

    [Fact]
    public void In_memory_store_round_trips()
    {
        var store = new InMemorySettingsStore();
        store.Save(new AppSettings { Theme = "light" });
        Assert.Equal("light", store.Load().Theme);
    }

    // ---- a file that cannot be used is never lost

    private static readonly DateTimeOffset Now = new(2026, 12, 14, 9, 30, 5, TimeSpan.Zero);

    private string[] Copies(string kind) =>
        Directory.GetFiles(_dir, "settings." + kind + "-*.json").Select(f => Path.GetFileName(f)!).OrderBy(n => n, StringComparer.Ordinal).ToArray();

    [Fact]
    public void A_missing_file_or_a_good_one_is_not_a_problem()
    {
        var store = new FileSettingsStore(File1);
        store.Load();
        Assert.Null(store.LoadIssue);

        store.Save(new AppSettings { FollowedRepos = new[] { "acme/web" } });
        store.Load();
        Assert.Null(store.LoadIssue);
        Assert.Equal(new[] { "settings.json" }, Directory.GetFiles(_dir).Select(f => Path.GetFileName(f)!).ToArray());
    }

    [Fact]
    public void A_damaged_file_is_kept_aside_and_survives_the_next_save()
    {
        Directory.CreateDirectory(_dir);
        const string damaged = "{ \"followedRepos\": [\"acme/web\", \"acme/api\" ";
        File.WriteAllText(File1, damaged);
        var store = new FileSettingsStore(File1, () => Now);

        var loaded = store.Load();

        Assert.Empty(loaded.FollowedRepos);
        var issue = store.LoadIssue;
        Assert.NotNull(issue);
        Assert.Equal(SettingsLoadProblem.Damaged, issue.Problem);
        Assert.Equal(Path.Combine(_dir, "settings.damaged-20261214-093005.json"), issue.KeptCopy);
        Assert.Contains("settings.damaged-20261214-093005.json", issue.Message);

        store.Save(loaded with { CompactLists = true });

        Assert.Equal(damaged, File.ReadAllText(issue.KeptCopy!));
        Assert.True(new FileSettingsStore(File1).Load().CompactLists);
    }

    [Fact]
    public void The_same_damaged_content_is_copied_once_however_often_the_app_starts()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(File1, "{ broken");
        var at = Now;

        for (var start = 0; start < 3; start++)
        {
            at += TimeSpan.FromMinutes(1);
            new FileSettingsStore(File1, () => at).Load();
        }

        Assert.Single(Copies("damaged"));
    }

    [Fact]
    public void Only_the_newest_copies_are_kept()
    {
        Directory.CreateDirectory(_dir);
        var at = Now;
        for (var n = 0; n < FileSettingsStore.KeepCopies + 3; n++)
        {
            at += TimeSpan.FromMinutes(1);
            File.WriteAllText(File1, "{ broken " + n);
            new FileSettingsStore(File1, () => at).Load();
        }

        var copies = Copies("damaged");
        Assert.Equal(FileSettingsStore.KeepCopies, copies.Length);
        Assert.Equal("{ broken " + (FileSettingsStore.KeepCopies + 2), File.ReadAllText(Path.Combine(_dir, copies[^1])));
    }

    [Fact]
    public void An_empty_file_is_reported_but_has_nothing_worth_keeping()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(File1, "  ");
        var store = new FileSettingsStore(File1);

        store.Load();

        Assert.Equal(SettingsLoadProblem.Damaged, store.LoadIssue?.Problem);
        Assert.Null(store.LoadIssue?.KeptCopy);
        Assert.Empty(Copies("damaged"));
    }

    [Fact]
    public void A_file_that_could_not_be_opened_is_copied_before_it_is_saved_over()
    {
        var saved = new FileSettingsStore(File1);
        saved.Save(new AppSettings { FollowedRepos = new[] { "acme/web" } });
        var good = File.ReadAllText(File1);
        var store = new FileSettingsStore(File1, () => Now);

        AppSettings loaded;
        using (new FileStream(File1, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            try
            {
                File.ReadAllText(File1);
                return; // this platform does not enforce the lock, so there is nothing to observe
            }
            catch (IOException)
            {
            }

            loaded = store.Load();
        }

        Assert.Empty(loaded.FollowedRepos);
        Assert.Equal(SettingsLoadProblem.Unreadable, store.LoadIssue?.Problem);
        Assert.Null(store.LoadIssue?.KeptCopy);

        store.Save(loaded with { CompactLists = true });

        var copy = Assert.Single(Copies("unread"));
        Assert.Equal(good, File.ReadAllText(Path.Combine(_dir, copy)));
        Assert.Equal(Path.Combine(_dir, copy), store.LoadIssue?.KeptCopy);

        store.Save(loaded with { CompactLists = false });
        Assert.Single(Copies("unread"));
    }

}

public class RepoListTests
{
    [Theory]
    [InlineData("acme/web", "acme/web")]
    [InlineData("  acme/web  ", "acme/web")]
    [InlineData("https://github.com/acme/web", "acme/web")]
    [InlineData("https://github.com/acme/web.git", "acme/web")]
    [InlineData("https://github.com/acme/web/pull/3", "acme/web")]
    [InlineData("acme", "acme")]
    public void Normalize_accepts_valid_names(string input, string expected) =>
        Assert.Equal(expected, RepoList.Normalize(input));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a b/c")]
    [InlineData("-bad/name")]
    public void Normalize_rejects_invalid_names(string input) => Assert.Null(RepoList.Normalize(input));

    [Fact]
    public void Add_dedupes_case_insensitively_and_sorts()
    {
        IReadOnlyList<string> list = new[] { "b/two" };
        list = RepoList.Add(list, "A/one");
        list = RepoList.Add(list, "B/TWO");
        list = RepoList.Add(list, "not valid");
        Assert.Equal(new[] { "A/one", "b/two" }, list.ToArray());
    }

    [Fact]
    public void Remove_ignores_case()
    {
        var list = RepoList.Remove(new[] { "a/one", "b/two" }, "A/ONE");
        Assert.Equal(new[] { "b/two" }, list.ToArray());
    }

    [Fact]
    public void IsMuted_checks_repo_and_owner()
    {
        var s = new AppSettings { MutedRepos = new[] { "acme/old" }, MutedOrgs = new[] { "noisy" } };
        Assert.True(RepoList.IsMuted(s, "ACME/old"));
        Assert.True(RepoList.IsMuted(s, "noisy/anything"));
        Assert.False(RepoList.IsMuted(s, "acme/new"));
    }
}
