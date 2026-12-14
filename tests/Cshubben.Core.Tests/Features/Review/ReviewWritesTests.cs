using Cshubben.Core.Features.Review;
using Xunit;

namespace Cshubben.Core.Tests.Features.Review;

public class ReviewWritesTests
{
    [Fact]
    public void A_refused_write_says_nothing_was_sent_what_did_not_happen_and_where_to_turn_writes_on()
    {
        var ex = new ReviewWritesOffException("the reply was not posted");

        Assert.StartsWith("Nothing was sent", ex.Message, StringComparison.Ordinal);
        Assert.Contains("the reply was not posted", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Allow writes to GitHub", ex.Message, StringComparison.Ordinal);
        Assert.Equal(ReviewWrites.Refused("the reply was not posted"), ex.Message);
    }

    [Theory]
    [InlineData(0, "Your summary is kept.")]
    [InlineData(1, "the pending comment are kept as drafts")]
    [InlineData(8, "the 8 pending comments are kept as drafts")]
    public void The_submit_dialog_says_the_review_cannot_be_submitted_and_that_the_drafts_stay(int pending, string expected)
    {
        var text = ReviewWrites.SubmitBlocked(pending);

        Assert.Contains("cannot be submitted", text, StringComparison.Ordinal);
        Assert.Contains(expected, text, StringComparison.Ordinal);
        Assert.Contains("Allow writes to GitHub", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Adapters_simulate_unless_they_say_they_refuse()
    {
        // The default keeps the demo adapter interactive; only the live adapter with writes off overrides it.
        Assert.False(typeof(IReviewData).GetProperty(nameof(IReviewData.RefusesWrites))!.GetMethod!.IsAbstract);
    }
}
