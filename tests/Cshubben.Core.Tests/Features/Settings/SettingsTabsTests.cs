using Cshubben.Core.Features.Settings;
using Xunit;

namespace Cshubben.Core.Tests.Features.Settings;

public class SettingsTabsTests
{
    [Fact]
    public void Connections_come_first_and_general_last()
    {
        Assert.Equal(SettingsTab.Connections, SettingsTabs.All[0]);
        Assert.Equal(SettingsTab.General, SettingsTabs.All[^1]);
        Assert.Equal(Enum.GetValues<SettingsTab>().Length, SettingsTabs.All.Count);
    }

    [Fact]
    public void Every_tab_has_a_short_label()
    {
        foreach (var tab in SettingsTabs.All)
            Assert.InRange(SettingsTabs.Label(tab).Length, 1, 14);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(99)]
    public void An_index_out_of_range_opens_the_first_tab(int index) => Assert.Equal(SettingsTab.Connections, SettingsTabs.At(index));

    [Fact]
    public void Index_and_tab_round_trip()
    {
        foreach (var tab in SettingsTabs.All)
            Assert.Equal(tab, SettingsTabs.At(SettingsTabs.IndexOf(tab)));
    }

    [Theory]
    [InlineData("acme/api", false, false, 0, SettingsTab.Reviews)]
    [InlineData(null, true, false, 0, SettingsTab.Reviews)]
    [InlineData(null, false, true, 0, SettingsTab.Repositories)]
    [InlineData(null, false, false, 3, SettingsTab.Errors)]
    [InlineData(null, false, false, 0, SettingsTab.Connections)]
    public void The_start_options_pick_the_tab(string? guide, bool people, bool repos, int tab, SettingsTab expected) =>
        Assert.Equal(expected, SettingsTabs.Start(guide, people, repos, tab));
}
