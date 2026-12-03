using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using TradingBot.Desktop.Charts;
using TradingBot.Desktop.ViewModels;

namespace TradingBot.Desktop;

public sealed partial class MainWindow : Window
{
    public MainWindow() => AvaloniaXamlLoader.Load(this);

    public MainWindow(TerminalViewModel model) : this()
    {
        ArgumentNullException.ThrowIfNull(model);
        DataContext = model;
        this.FindControl<TerminalChartControl>("MarketChart")!.CursorChanged += text => model.CursorText = text;
        this.FindControl<TerminalChartControl>("MarketChart")!.OlderHistoryRequested += () => model.LoadOlderCommand.Execute(null);
        Opened += (_, _) => model.StartMonitoring();
        Closed += async (_, _) => await model.DisposeAsync();
    }
}
