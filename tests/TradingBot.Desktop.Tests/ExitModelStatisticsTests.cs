using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TradingBot.Desktop.ViewModels;
using Xunit;

namespace TradingBot.Desktop.Tests;

public class ExitModelStatisticsTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    private static readonly ExitModelFilters All = new("Все", "Все", "Все", "Все", "Все", null, At.AddDays(6));
    private static ExitModelObservation Row(string id = "A", string policy = "TP 1%", decimal? net = 1m) =>
        new(id, "SOLUSDT", "Donchian", "SHORT", "Live", policy, At, 100, 105, "Closed", At.AddHours(3),
            1, net, 2, -1, [1], [2, 3, 5], false);

    [Fact]
    public void ModelAndOriginAreSeparateKnownNetOnlyDeterminesWinRateAndPf()
    {
        var first = Row(net: 2);
        var losing = Row("B", net: -1);
        var unknownNet = Row("C", net: null);
        var stillOpen = Row("D", net: null) with { Status = "Active", Exited = null, Gross = null };
        var rows = ExitModelStatistics.Calculate([first, first, losing, unknownNet, stillOpen,
            Row(policy: "TP 2%"), Row() with { Origin = "History" }, Row("bad") with { Status = "Rejected" }], All);
        Assert.Equal(3, rows.Count);
        var r = Assert.Single(rows, x => x.Policy == "TP 1%" && x.Origin == "Live");
        Assert.Equal((4, 3, 2), (r.Entries, r.Closed, r.KnownNet));
        Assert.Equal("50% (1/2)", r.WinRate); Assert.Equal("2", r.ProfitFactor);
        Assert.Equal("0,1", r.MeanR); Assert.Equal("3", r.Hours);
    }

    [Fact]
    public void ReachEvidenceSharesOnlySameInitialRiskFillOriginAndKnownOrdering()
    {
        var capped = Row() with { Reached = [1], Indeterminate = [2, 3, 5] };
        var no = Row("B") with { AtInitialStop = true, Reached = [], Indeterminate = [3] };
        var observed = Row(policy: "Other") with { Reached = [1, 2], Indeterminate = [3, 5] };
        var differentFill = Row("C", "Other") with { Entry = 101, Reached = [3], Indeterminate = [5] };
        var rows = ExitModelStatistics.Calculate([capped, no, observed, Row("C") with { Reached = null, Indeterminate = null },
            differentFill, Row("C", "Other") with { Origin = "Recovery", Reached = [3], Indeterminate = [] }], All with { Policy = "TP 1%" });
        var r = Assert.Single(rows); Assert.Equal(3, r.Entries);
        Assert.Equal("50% (1/2)", r.Level2); Assert.Equal("—", r.Level3); Assert.Equal("0% (0/1)", r.Level5);
    }

    [Fact]
    public void AllSixFiltersAndLatestEntryBoundaryAreAppliedWithoutReclassifyingNoFill()
    {
        var one = Row();
        var data = new[] { one, Row("b") with { Family = "Other" }, Row("c") with { Instrument = "ETH" },
            Row("d") with { Side = "LONG" }, Row("e", "Other"), Row("f") with { Origin = "Recovery" },
            Row("g") with { Entered = At.AddTicks(-1) }, Row("future") with { Entered = At.AddDays(10) },
            Row("h") with { Entry = 0 }, Row("terminal") with { Status = "Ambiguous", Gross = null, Net = null } };
        var r = Assert.Single(ExitModelStatistics.Calculate(data, All with
        {
            Family = one.Family,
            Instrument = one.Instrument,
            Side = one.Side,
            Policy = one.Policy,
            Origin = one.Origin,
            From = At
        }));
        Assert.Equal((2, 1), (r.Entries, r.Closed)); Assert.Equal("∞", r.ProfitFactor);
    }

    [Fact]
    public void ClosedZeroIsNotMissingAndNoNetIsNeverZero()
    {
        var r = Assert.Single(ExitModelStatistics.Calculate([Row(net: null)], All));
        Assert.Equal("—", r.Net); Assert.Equal("—", r.ProfitFactor); Assert.Equal("—", r.WinRate);
        r = Assert.Single(ExitModelStatistics.Calculate([Row(net: 0)], All));
        Assert.Equal("0", r.Net); Assert.Equal("0% (0/1)", r.WinRate); Assert.Equal("—", r.ProfitFactor);
    }

    [Fact]
    public async Task JournalRefreshAndOriginFilterDoNotLeakFutureRecoveryIntoLive()
    {
        DateTimeOffset fill = At.AddHours(1), exit = fill.AddHours(2), asOf = exit.AddHours(1);
        TradingBot.Core.FourHourSignal sig = new(new string('a', 64), "BTCUSDT", TradingBot.Core.FourHourStrategies.Retest,
            "Long", At, fill, 100m, 90m, 90m, "Active", fill, null, null, null, null, null, [new(At, 90m)])
        { Origin = "Live", AvailableUtc = At, ObservedUtc = At };
        TradingBot.Core.FourHourExitAlternative alt = new(sig.SignalId, "fixed-tp-1pct", "Closed", "Recovery",
            100m, 90m, 101m, fill, exit, 101m, exit, 101m, null, 1m, 0.9m, 0.09m, 1m, 0m, 2m, "target", [1], [2, 3, 5])
        { AvailableAt = asOf };
        var series = new TradingBot.Core.FourHourSeries("BTCUSDT", "ready", null, asOf, "neutral", "neutral", [], [sig])
        { ExitAlternatives = [alt] };
        var journal = new TestJournalReader();
        journal.Set(new(TradingBot.Desktop.Models.DesktopScope.Local, [], [], asOf, null)
        { FourHour = new(1, asOf, "running", "okx", "none", [series]) });
        var clock = new TestClock(exit);
        await using TerminalViewModel vm = new(new TestReader(), new TestRuntime(), act => { act(); return Task.CompletedTask; },
            clock, new TestLiveFeed(), journal, new TestHistoryService())
        { SelectedScope = 1 };
        await vm.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.DoesNotContain(vm.ModelStatisticRows, x => x.Origin == "Recovery");
        clock.Advance(TimeSpan.FromHours(1));
        await vm.RefreshAsync(TestContext.Current.CancellationToken);
        vm.ModelOriginFilter = "Recovery";
        var r = Assert.Single(vm.ModelStatisticRows);
        Assert.Equal((1, 1, 1), (r.Entries, r.Closed, r.KnownNet));
        Assert.Equal("0,9", r.Net);
        vm.ModelOriginFilter = "Live";
        var current = Assert.Single(vm.ModelStatisticRows);
        Assert.Equal((1, 0, 0), (current.Entries, current.Closed, current.KnownNet));
        Assert.Equal("—", current.Net);
        if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("TRENDBOT_STATS_SCREENSHOT_DIR") is { Length: > 0 } folder)
        {
            vm.ModelOriginFilter = "Все";
            await RenderEvidenceAsync(vm, folder);
        }
    }


    [Theory]
    [InlineData("Live", true, "Recovery")]
    [InlineData("Live", null, "Live")]
    [InlineData(null, null, "Unknown")]
    public void HourlyProjectionRequiresOriginEvidenceAndNeverTreatsReferenceAsFill(
        string? origin, bool? recovered, string expected)
    {
        var frame = DesktopFixtures.Frame();
        string id = new('c', 64);
        string at = At.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        TradingBot.Infrastructure.SignalOnlyInputReferenceView input = new("Setup", "1h", "fixture", "v1", "source", id, at, at, 1);
        TradingBot.Infrastructure.SignalOnlySignalCard card = new(id, id, id, "BTCUSDT", "TEST", "Long", "DonchianFlowBreakout",
            "1h", "test", "test", "Confirmed", "Saved", "Test", "Unknown", new("1h", at, at), at, new(at, 1),
            null, new("anchor", input), new("Closed", "fixture", "v1", "source", at, 999m),
            new("Ready", "v1", "v1", 14, 1m, 90m, 110m, 120m, null), [input], [], null, null, null, null, null);
        TradingBot.Core.UtcTimestamp entered = new(At);
        var data = new TradingBot.Core.SignalExitScenarioData(
            TradingBot.Core.SignalExitScenarioData.ComputeScenarioId(id, "fixed-tp-1pct", "v1"), id, "fixed-tp-1pct", "v1",
            TradingBot.Core.Direction.Long, TradingBot.Core.SignalExitScenarioState.Active, entered, entered, entered, 1, "test",
            90m, 90m, 101m, 100m, entered, null, null, null, null, null, null, null, null, "Active", null,
            filledExitOrigin: origin, filledExitRecoveryObserved: recovered);
        var stream = new TradingBot.Desktop.Models.DesktopStreamJournal(frame.Selection, frame.Snapshot,
            frame.View with { Signals = [card], ExitScenarios = [new("Active", data)] }, null, null, null);
        var journal = new TradingBot.Desktop.Models.DesktopJournalState(frame.Selection.Scope, [stream], [], At, null);
        var obs = Assert.Single(ExitModelJournalProjection.Read(journal, At));
        Assert.Equal(expected, obs.Origin); Assert.Equal(100m, obs.Entry); Assert.False(obs.Closed);
        Assert.Empty(ExitModelJournalProjection.Read(journal, At.AddTicks(-1)));
    }


    private static Task RenderEvidenceAsync(TerminalViewModel vm, string folder)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                AppBuilder.Configure<App>().UsePlatformDetect().SetupWithoutStarting();
                var window = new MainWindow(); // XAML only: no runtime model, launcher, or socket.
                var tab = window.FindControl<TabItem>("ExitModelStatisticsTab") ?? throw new InvalidDataException("Missing statistics tab");
                var content = Assert.IsType<Grid>(tab.Content); tab.Content = null;
                var header = new TextBlock
                {
                    Text = "TrendBot Desktop  /  Статистика  /  Модели выхода  ·  синтетический пример, не Live",
                    Margin = new Thickness(12, 8),
                    FontSize = 19,
                    Foreground = Brushes.White
                };
                var surface = new Grid { RowDefinitions = new("Auto,*"), Background = Brush.Parse("#11161D") };
                surface.Children.Add(header); Grid.SetRow(content, 1); surface.Children.Add(content);
                var host = new Window
                {
                    Content = surface,
                    DataContext = vm,
                    Width = 1720,
                    Height = 340,
                    ShowInTaskbar = false,
                    ShowActivated = false,
                    Position = new PixelPoint(-30000, -30000)
                };
                try
                {
                    host.Show(); Dispatcher.UIThread.RunJobs();
                    surface.Measure(new Size(1720, 340)); surface.Arrange(new Rect(0, 0, 1720, 340));
                    Dispatcher.UIThread.RunJobs();
                    Assert.Contains(content.GetVisualDescendants().OfType<TextBlock>(), x => x.Text == "0,9");
                    using var image = new RenderTargetBitmap(new PixelSize(1720, 340), new Vector(96, 96));
                    image.Render(surface);
                    Directory.CreateDirectory(folder);
                    image.Save(Path.Combine(folder, "TrendBot_Desktop_Model_Statistics_Synthetic.png"), PngBitmapEncoderOptions.Default);
                }
                finally { host.Close(); }
                done.SetResult();
            }
            catch (Exception ex) { done.SetException(ex); }
        })
        { IsBackground = true, Name = "TrendBot statistics synthetic preview" };
        if (OperatingSystem.IsWindows()) thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task.WaitAsync(TimeSpan.FromSeconds(35), TestContext.Current.CancellationToken);
    }

}
