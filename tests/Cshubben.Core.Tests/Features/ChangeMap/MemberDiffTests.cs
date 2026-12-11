using Cshubben.Core.Features.ChangeMap;
using Xunit;

namespace Cshubben.Core.Tests.ChangeMaps;

public class MemberDiffTests
{
    private static string Text(params string[] lines) => string.Join("\n", lines);

    private static string[] Show(IEnumerable<MemberDiffLine> lines) => lines.Select(l => l.Kind switch
    {
        DiffLineKind.Added => "+" + l.Number + " " + l.Text,
        DiffLineKind.Removed => "-" + l.Number + " " + l.Text,
        DiffLineKind.Gap => "~" + l.Number,
        _ => " " + l.Number + " " + l.Text,
    }).ToArray();

    [Fact]
    public void A_changed_line_is_shown_as_removed_then_added_with_its_surroundings()
    {
        var before = Text("class C", "{", "    void M()", "    {", "        Old();", "        Keep();", "    }", "}");
        var after = Text("class C", "{", "    // moved down", "    void M()", "    {", "        New();", "        Keep();", "    }", "}");

        var diff = MemberDiff.Build(before, new LineSpan(3, 7), after, new LineSpan(4, 8));

        Assert.Equal(new[] { " 4 void M()", " 5 {", "-5     Old();", "+6     New();", " 7     Keep();", " 8 }" }, Show(diff));
    }

    [Fact]
    public void Unchanged_stretches_between_changes_are_folded_and_counted()
    {
        var before = Text(Enumerable.Range(1, 20).Select(i => "line" + i).ToArray());
        var after = Text(Enumerable.Range(1, 20).Select(i => i is 2 or 19 ? "changed" + i : "line" + i).ToArray());

        var diff = MemberDiff.Build(before, new LineSpan(1, 20), after, new LineSpan(1, 20), context: 1);

        Assert.Equal(
            new[] { " 1 line1", "-2 line2", "+2 changed2", " 3 line3", "~14", " 18 line18", "-19 line19", "+19 changed19", " 20 line20" },
            Show(diff));
    }

    [Fact]
    public void A_new_member_is_all_added_and_a_removed_one_all_removed()
    {
        var text = Text("", "    void M()", "    {", "    }");

        Assert.Equal(new[] { "+2 void M()", "+3 {", "+4 }" }, Show(MemberDiff.Build(null, null, text, new LineSpan(2, 4))));
        Assert.Equal(new[] { "-2 void M()", "-3 {", "-4 }" }, Show(MemberDiff.Build(text, new LineSpan(2, 4), null, null)));
    }

    [Fact]
    public void A_long_member_is_cut_with_a_count_of_the_rest()
    {
        var text = Text(Enumerable.Range(1, 30).Select(i => "line" + i).ToArray());

        var diff = MemberDiff.Build(null, null, text, new LineSpan(1, 30), maxLines: 10);

        Assert.Equal(11, diff.Count);
        Assert.Equal(new MemberDiffLine(DiffLineKind.Gap, 20, ""), diff[^1]);
    }

    [Fact]
    public void A_span_past_the_end_of_the_text_and_a_missing_text_are_tolerated()
    {
        Assert.Equal(new[] { " 2 b" }, Show(MemberDiff.Build("a\nb", new LineSpan(2, 9), "a\nb", new LineSpan(2, 9))));
        Assert.Empty(MemberDiff.Build(null, new LineSpan(1, 2), null, new LineSpan(1, 2)));
    }

    [Fact]
    public void The_demo_service_shows_its_redirected_calls()
    {
        var service = ChangeMapDemo.Map().Nodes.Single(n => n.Current.Name == "UpdateAsync" && n.Current.Container.EndsWith(".BinderService", StringComparison.Ordinal));

        var diff = MemberDiff.Build(
            ChangeMapDemo.SourceText(Side.Base, service.Base!.File), service.Base.Span,
            ChangeMapDemo.SourceText(Side.Head, service.Head!.File), service.Head.Span);

        Assert.Contains(diff, l => l.Kind == DiffLineKind.Removed && l.Text.Contains("_legacyAudit.Write", StringComparison.Ordinal));
        Assert.Contains(diff, l => l.Kind == DiffLineKind.Added && l.Text.Contains("_audit.PublishChangedAsync", StringComparison.Ordinal));
        Assert.Contains(diff, l => l.Kind == DiffLineKind.Context && l.Text.Contains("_repository.GetAsync", StringComparison.Ordinal));
    }
}
