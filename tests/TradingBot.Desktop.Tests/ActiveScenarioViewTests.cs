using TradingBot.Desktop.Models;
using TradingBot.Desktop.ViewModels;
using Xunit;

namespace TradingBot.Desktop.Tests;

public sealed class ActiveScenarioViewTests
{
    [Fact]
    public async Task CompletedAlternativeDoesNotHideTheActiveSibling()
    {
        var closed = DesktopFixtures.Scenario("fixed-target", closed: true);
        var active = DesktopFixtures.Scenario("trailing21", closed: false);
        var stream = UnifiedJournalTests.HourlyStream(closed);
        stream = stream with { View = stream.View with { ExitScenarios = [new("Closed", closed), new("Active", active)] } };
        var journal = new TestJournalReader();
        journal.Set(new(DesktopScope.Local, [stream], [], DesktopFixtures.Origin.AddDays(2), null));
        await using var model = new TerminalViewModel(new TestReader(), new TestRuntime(),
            action => { action(); return Task.CompletedTask; }, new TestClock(DesktopFixtures.Origin.AddDays(2)),
            new TestLiveFeed(), journal, new TestHistoryService(), attachReadOnly: true);
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        model.TradeView = "Альтернативные сценарии";
        model.TradeState = "Открытые";
        var row = Assert.Single(model.VisibleModelTrades);
        Assert.Contains("Трейлинг 21", row.Policy, StringComparison.Ordinal);
        Assert.Equal("90", row.InitialStop);
        Assert.Equal("100", row.Entry);
        Assert.Equal("Unknown", row.Exit);
        model.TradeState = "Все";
        Assert.Equal(2, model.VisibleModelTrades.Count);
        Assert.Contains(model.VisibleModelTrades, r => r.State == "Завершённые");
        Assert.Contains(model.VisibleModelTrades, r => r.State == "Открытые");
        Assert.Single(model.Signals);
    }
}
