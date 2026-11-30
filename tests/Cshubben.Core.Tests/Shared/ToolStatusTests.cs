using Cshubben.Core.Shared;
using Xunit;

namespace Cshubben.Core.Tests.Shared;

public class ToolStatusTests
{
    [Fact]
    public void No_tools_tried_says_nothing() => Assert.Null(ToolStatus.Describe(false, null, 0, null));

    [Fact]
    public void A_server_that_could_not_start_says_why_and_that_claude_saw_only_what_it_was_given()
    {
        var text = ToolStatus.Describe(true, "the app could not listen on 127.0.0.1 (Access is denied).", 0, null);

        Assert.StartsWith("Lookup tools were not available: the app could not listen", text);
        Assert.Contains("only saw what the app gave it", text);
    }

    [Fact]
    public void Tools_that_claude_never_connected_to_are_told_from_tools_it_chose_not_to_use()
    {
        var never = ToolStatus.Describe(true, null, 0, null);
        var chose = ToolStatus.Describe(true, null, 3, null);

        Assert.Contains("never connected", never);
        Assert.Contains("--mcp-config", never);
        Assert.Equal("Claude could look things up and chose not to.", chose);
    }

    [Fact]
    public void Lookups_that_were_made_are_described_as_they_are()
    {
        Assert.Equal("Claude also looked things up: 2 files.", ToolStatus.Describe(true, null, 5, "Claude also looked things up: 2 files."));
    }
}
