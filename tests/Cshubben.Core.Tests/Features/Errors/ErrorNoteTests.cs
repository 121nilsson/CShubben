using Cshubben.Core.Features.Errors;
using Xunit;

namespace Cshubben.Core.Tests.Errors;

public class ErrorNoteTests
{
    private static readonly DateTimeOffset At = new(2026, 11, 29, 21, 30, 0, TimeSpan.Zero);

    private static ErrorGroup Group() =>
        new("k", "NullReferenceException · Foo.cs:40", "detail", null, ErrorKind.Exception, 30,
            At.AddMinutes(-50), At.AddMinutes(-1), new[] { "pod-1" }, new int[4], "Ns.Foo", "Foo.cs", 40);

    [Fact]
    public void The_note_holds_the_answer_what_it_was_based_on_and_the_lookups()
    {
        var note = ErrorNote.Build("binders-api", Group(), "**Likely cause** a null.", "Deployed from main at abc1234.", "Claude also looked things up: 1 file.", "sonnet", At);

        Assert.Equal("Error: NullReferenceException · Foo.cs:40 (binders-api)", note.Title);
        Assert.StartsWith("**Likely cause** a null.", note.Body, StringComparison.Ordinal);
        Assert.Contains("Based on: Deployed from main at abc1234.", note.Body, StringComparison.Ordinal);
        Assert.Contains("Claude also looked things up: 1 file.", note.Body, StringComparison.Ordinal);
        Assert.Contains("first 2026-11-29 20:40, last 2026-11-29 21:29 (UTC)", note.Body, StringComparison.Ordinal);
        Assert.Contains("Analysed: 2026-11-29 21:30 (UTC) by sonnet", note.Body, StringComparison.Ordinal);
        Assert.Contains("claude", note.Tags);
        Assert.Contains("errors", note.Tags);
    }

    [Fact]
    public void Without_lookups_or_model_those_lines_are_left_out()
    {
        var note = ErrorNote.Build("binders-api", Group(), "answer", "basis", null, "", At);

        Assert.DoesNotContain("looked things up", note.Body, StringComparison.Ordinal);
        Assert.Contains("Analysed: 2026-11-29 21:30 (UTC)", note.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(" by ", note.Body.Split('\n').Single(l => l.StartsWith("Analysed", StringComparison.Ordinal)), StringComparison.Ordinal);
    }

    [Fact]
    public void A_long_title_is_cut()
    {
        var group = Group() with { Title = new string('x', 200) };

        Assert.True(ErrorNote.Build("a", group, "x", "y", null, "", At).Title.Length < 110);
    }
}
