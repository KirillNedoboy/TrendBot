using TradingBot.Desktop.Models;
using TradingBot.Desktop.ViewModels;
using Xunit;

namespace TradingBot.Desktop.Tests;

public sealed class ActiveScenarioViewTests
{
    [Fact]
    public async Task CompletedAlternativeDoesNotHideTheActiveSibling()
    {
        TestReader reader = new((selection, _) =>
        {
            DesktopFrame frame = DesktopFixtures.Frame(selection);
            return Task.FromResult(frame with
            {
                View = frame.View with
                {
                    ExitScenarios = [new("Closed", DesktopFixtures.Scenario("fixed-target", closed: true)),
                    new("Active", DesktopFixtures.Scenario("trailing21", closed: false))]
                }
            });
        });
        await using TerminalViewModel model = new(reader, new TestRuntime(), action => { action(); return Task.CompletedTask; }, TimeProvider.System, new TestLiveFeed(), new TestJournalReader(), new TestHistoryService());
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        ExitRow active = Assert.Single(model.VisibleExits);
        Assert.Equal("trailing21", active.Policy);
        Assert.Equal("Active", active.State);
        Assert.Equal("90", active.InitialStop);
        model.ShowCompletedScenarios = true;
        Assert.Contains(model.VisibleExits, row => row.Policy == "fixed-target" && row.State == "Closed");
        Assert.Contains(model.VisibleExits, row => row.Policy == "trailing21" && row.State == "Active");
    }
}
