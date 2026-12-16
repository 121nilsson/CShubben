using Cshubben.Core.Features.AutoReview;
using Xunit;

namespace Cshubben.Core.Tests.AutoReviewTests;

public class ReviewAskTests
{
    [Theory]
    [InlineData("@alex review, please")]
    [InlineData("@Alex could you take a look?")]
    [InlineData("Hej @alex, kan du granska den här?")]
    [InlineData("@alex PTAL")]
    [InlineData("@alex kan du titta på detta när du hinner")]
    [InlineData("cc @alex, thoughts?")]
    [InlineData("@alex would love your feedback on the retry logic")]
    [InlineData("Fixed the tests.\n@alex re-review please")]
    [InlineData("@alex. Could you review this one?")]
    [InlineData("@alex I'm not sure about the locking, can you review?")]
    [InlineData("@alex kolla gärna på den här")]
    [InlineData("Ready now. @alex can you look over the migration")]
    [InlineData("@alex review")]
    [InlineData("cc @alex PTAL")]
    [InlineData("@alex re-review")]
    [InlineData("Thanks for your review @alex, could you take another look?")]
    [InlineData("@alex behöver din granskning här, kan du kika?")]
    public void A_mention_with_a_word_for_reviewing_is_a_request(string body) => Assert.True(ReviewAsk.Matches(body, "alex"));

    [Theory]
    [InlineData("@alex thanks!")]
    [InlineData("review please")]
    [InlineData("@alexander review please")]
    [InlineData("@alex-b review please")]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("@alex merged, it looks fine")]
    [InlineData("@alex thanks for the review!")]
    [InlineData("Thanks for the quick review @alex")]
    [InlineData("Addressed the review comments from @alex")]
    [InlineData("As @alex said in his review, this is racy")]
    [InlineData("@alex reviewed this last week")]
    [InlineData("@alex tack för din review")]
    [InlineData("@alex could you address the review comments?")]
    [InlineData("The review of the schema is tracked elsewhere, @alex knows")]
    public void No_mention_of_the_viewer_or_no_such_word_is_not_a_request(string? body) => Assert.False(ReviewAsk.Matches(body, "alex"));

    [Theory]
    [InlineData("> @alex review please\n\nDone, thanks")]
    [InlineData("```\n@alex review\n```\nSee the log above")]
    [InlineData("Run `@alex review` to try it")]
    [InlineData("<!-- @alex review please -->\nTemplate text")]
    [InlineData("Output:\n```\n@alex please review")]
    public void Quotes_code_and_html_comments_do_not_count(string body) => Assert.False(ReviewAsk.Matches(body, "alex"));

    [Theory]
    [InlineData("@alex no need to review this yet")]
    [InlineData("@alex don't review, still a draft in spirit")]
    [InlineData("@alex du behöver inte granska den här")]
    [InlineData("@alex not ready for review")]
    [InlineData("@alex vänta med att granska")]
    public void A_sentence_that_says_no_is_not_a_request(string body) => Assert.False(ReviewAsk.Matches(body, "alex"));

    [Fact]
    public void A_no_in_one_sentence_does_not_cancel_a_request_in_another()
    {
        Assert.True(ReviewAsk.Matches("@alex no need to review the generated files. Please review the handler though", "alex"));
    }

    [Fact]
    public void Without_a_viewer_nothing_is_a_request()
    {
        Assert.False(ReviewAsk.Matches("@alex review please", ""));
        Assert.False(ReviewAsk.Matches("@alex review please", null));
    }
}
