using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using TradingBot.Desktop.ViewModels;

namespace TradingBot.Desktop;

public sealed partial class MainWindow : Window
{
    private TerminalViewModel? viewModel;
    private bool closed;

    public MainWindow()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public MainWindow(TerminalViewModel model) : this()
    {
        ArgumentNullException.ThrowIfNull(model);
        viewModel = model;
        DataContext = model;
        Opened += (_, _) => model.StartMonitoring();
        Closed += async (_, _) =>
        {
            closed = true;
            await model.DisposeAsync();
        };
    }

    private void SelectMarketTimeframe(object? sender, RoutedEventArgs args)
    {
        if (closed || viewModel is null || sender is not Button { Content: string timeframe }) return;
        if (viewModel.Timeframes.Contains(timeframe, StringComparer.Ordinal))
            viewModel.SelectedTimeframe = timeframe;
    }
}
