using Cshubben.Core.Features.Review;
using Xunit;

namespace Cshubben.Core.Tests.Features.Review;

public class HunkHighlighterTests
{
    private static DiffHunk Hunk(params DiffLine[] lines) => new("@@ -1,1 +1,1 @@", 1, 1, 1, 1, lines);

    private static DiffLine Ctx(string text) => new(DiffLineKind.Context, 1, 1, text);
    private static DiffLine Add(string text) => new(DiffLineKind.Add, null, 2, text);
    private static DiffLine Del(string text) => new(DiffLineKind.Remove, 2, null, text);

    [Fact]
    public void Block_comment_colours_the_lines_inside_it()
    {
        var hunk = Hunk(Ctx("/* start"), Add("   still a comment"), Ctx("   end */"), Ctx("var x = 1;"));
        var middle = HunkHighlighter.TokensFor(hunk, 1, "a.cs");
        Assert.All(middle.Where(t => t.Text.Trim().Length > 0), t => Assert.Equal(TokenKind.Comment, t.Kind));
        Assert.Contains(HunkHighlighter.TokensFor(hunk, 3, "a.cs"), t => t is { Kind: TokenKind.Keyword, Text: "var" });
    }

    [Fact]
    public void Removed_lines_follow_the_old_side_and_added_lines_the_new_side()
    {
        // The old file has the comment opener on a removed line; the new file does not, so the added line is code.
        var hunk = Hunk(Del("/* old"), Add("var y = 2;"), Del("   old end */"));
        Assert.Contains(HunkHighlighter.TokensFor(hunk, 1, "a.cs"), t => t is { Kind: TokenKind.Keyword, Text: "var" });
        Assert.All(HunkHighlighter.TokensFor(hunk, 2, "a.cs").Where(t => t.Text.Trim().Length > 0), t => Assert.Equal(TokenKind.Comment, t.Kind));
    }

    [Fact]
    public void Tokens_reassemble_and_unknown_files_stay_plain()
    {
        var hunk = Hunk(Ctx("const a = `x"), Add("y ${b}`;"));
        for (var i = 0; i < 2; i++)
            Assert.Equal(hunk.Lines[i].Text, string.Concat(HunkHighlighter.TokensFor(hunk, i, "a.ts").Select(t => t.Text)));
        Assert.Single(HunkHighlighter.TokensFor(hunk, 0, "README"));
    }

    // ---- a caller that must not wait (the UI thread)

    private static DiffHunk Large(int lines = HunkHighlighter.BackgroundFromLines) =>
        Hunk(Enumerable.Range(0, lines).Select(i => i == 0 ? Ctx("/* start") : i == 1 ? Ctx("   end */") : Add("var x" + i + " = " + i + ";")).ToArray());

    [Fact]
    public void A_small_hunk_is_ready_at_once()
    {
        var hunk = Hunk(Ctx("var x = 1;"), Add("var y = 2;"));
        var called = 0;

        var tokens = HunkHighlighter.TokensIfReady(hunk, 1, "a.cs", () => called++);

        Assert.NotNull(tokens);
        Assert.Contains(tokens, t => t is { Kind: TokenKind.Keyword, Text: "var" });
        Assert.Equal(0, called);
    }

    [Fact]
    public async Task A_large_hunk_does_not_block_and_says_once_when_its_colours_are_ready()
    {
        var hunk = Large();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var called = 0;
        void WhenReady()
        {
            Interlocked.Increment(ref called);
            ready.TrySetResult();
        }

        // Every visible row asks with the same callback; it is called once for the hunk.
        var answers = Enumerable.Range(0, 30).Select(i => HunkHighlighter.TokensIfReady(hunk, i, "a.cs", WhenReady)).ToList();
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(1, called);
        var comment = HunkHighlighter.TokensIfReady(hunk, 1, "a.cs", WhenReady);
        Assert.NotNull(comment);
        Assert.All(comment.Where(t => t.Text.Trim().Length > 0), t => Assert.Equal(TokenKind.Comment, t.Kind));
        Assert.Contains(HunkHighlighter.TokensIfReady(hunk, 5, "a.cs", WhenReady)!, t => t is { Kind: TokenKind.Keyword, Text: "var" });
        Assert.Equal(1, called);

        // Anything that was answered before the colours were ready was a "not yet", never a wrong answer.
        Assert.All(answers.Where(a => a is not null), a => Assert.NotEmpty(a!));
    }

    [Fact]
    public void The_waiting_call_still_works_on_a_large_hunk()
    {
        var hunk = Large();

        Assert.Contains(HunkHighlighter.TokensFor(hunk, 3, "a.cs"), t => t is { Kind: TokenKind.Keyword, Text: "var" });
        Assert.NotNull(HunkHighlighter.TokensIfReady(hunk, 3, "a.cs", () => { }));
    }
}
