using Cshubben.Core.Features.Notes;
using Xunit;

namespace Cshubben.Core.Tests.Notes;

public class NoteDraftTests
{
    private static readonly DateTimeOffset Then = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 10, 0, 0, TimeSpan.Zero);

    private static Note Saved(string title = "Plan", string body = "text") =>
        Note.Create(title, body, new[] { "idea", "work" }, pinned: true, now: Then, id: "n1");

    [Fact]
    public void An_untouched_editor_is_not_dirty()
    {
        Assert.False(NoteDraft.IsDirty(Saved(), "Plan", "text", "idea, work"));
    }

    [Theory]
    [InlineData("Plan B", "text", "idea, work")]
    [InlineData("Plan", "text!", "idea, work")]
    [InlineData("Plan", "text ", "idea, work")]
    [InlineData("Plan", "text", "idea")]
    [InlineData("Plan", "text", "idea, work, later")]
    public void A_changed_title_body_or_tag_list_is_dirty(string title, string body, string tags)
    {
        Assert.True(NoteDraft.IsDirty(Saved(), title, body, tags));
    }

    [Fact]
    public void Spaces_around_the_title_or_an_empty_box_on_an_untitled_note_never_cause_a_save()
    {
        Assert.False(NoteDraft.IsDirty(Saved(), "  Plan ", "text", "idea, work"));
        Assert.False(NoteDraft.IsDirty(Saved("Untitled"), "", "text", "idea, work"));
        Assert.False(NoteDraft.IsDirty(Saved(""), "", "text", "idea, work"));
        Assert.False(NoteDraft.IsDirty(Saved(), "Plan", "text", " idea ,work, "));
    }

    [Fact]
    public void Apply_writes_the_draft_and_keeps_what_the_editor_does_not_own()
    {
        var saved = Saved() with { Attachments = new[] { "a.txt" } };

        var updated = NoteDraft.Apply(saved, "  New title ", "new body", "later", Now);

        Assert.Equal("n1", updated.Id);
        Assert.Equal("New title", updated.Title);
        Assert.Equal("new body", updated.Body);
        Assert.Equal(new[] { "later" }, updated.Tags.ToArray());
        Assert.Equal(Now, updated.UpdatedAt);
        Assert.Equal(Then, updated.CreatedAt);
        Assert.True(updated.Pinned);
        Assert.Equal(new[] { "a.txt" }, updated.Attachments.ToArray());
        Assert.False(NoteDraft.IsDirty(updated, "  New title ", "new body", "later"));
    }

    [Fact]
    public void An_empty_title_is_stored_as_untitled()
    {
        Assert.Equal("Untitled", NoteDraft.Apply(Saved(), "   ", "b", "", Now).Title);
    }
}
