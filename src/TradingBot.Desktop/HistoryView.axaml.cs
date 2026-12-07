using System.Globalization;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using TradingBot.Core.History;
using TradingBot.Desktop.Charts;
using TradingBot.Desktop.ViewModels;

namespace TradingBot.Desktop;

public sealed partial class HistoryView : UserControl, IDisposable
{
    private HistoryWorkspaceViewModel model => DataContext as HistoryWorkspaceViewModel
        ?? throw new InvalidOperationException("History view requires a selected local catalog.");
    private readonly HistoryChartControl chart;
    private readonly ComboBox instruments, products, intervals, modes, ranges, speeds;
    private readonly TextBox seek;
    private readonly CheckBox log;
    private bool initializing = true;
    private bool started;
    private bool active;
    private bool reloadOnActivate;
    private bool disposed;

    public HistoryView()
    {
        DataContext = null;
        AvaloniaXamlLoader.Load(this);
        chart = this.FindControl<HistoryChartControl>("HistoryChart")!;
        instruments = this.FindControl<ComboBox>("InstrumentPicker")!; products = this.FindControl<ComboBox>("ProductPicker")!;
        intervals = this.FindControl<ComboBox>("IntervalPicker")!; modes = this.FindControl<ComboBox>("ModePicker")!;
        ranges = this.FindControl<ComboBox>("RangePicker")!; speeds = this.FindControl<ComboBox>("SpeedPicker")!;
        seek = this.FindControl<TextBox>("SeekTime")!; log = this.FindControl<CheckBox>("LogScale")!;
        foreach (ComboBox selector in new[] { instruments, products, intervals, modes }) selector.SelectionChanged += SelectionChanged;
        chart.CursorChanged += text => this.FindControl<TextBlock>("CursorText")!.Text = text;
        chart.OlderRequested += () => { if (active) _ = RunAsync(() => model.OlderAsync()); };
        log.IsCheckedChanged += (_, _) => { if (!initializing) Redraw(true); };
    }

    public async Task ActivateAsync()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        active = true;
        if (!started)
        {
            instruments.ItemsSource = model.Instruments; products.ItemsSource = new[] { "Spot", "USD-M Perpetual" };
            intervals.ItemsSource = new[] { "1h", "4h", "1d", "1w", "1M" }; modes.ItemsSource = new[] { "Modeled close-time", "Observed receipt-time" };
            ranges.ItemsSource = new[] { "1M", "3M", "6M", "1Y", "3Y", "5Y", "All" }; speeds.ItemsSource = new[] { "1× · 1с", "2× · 0.5с", "5× · 0.2с" };
            foreach (ComboBox selector in new[] { instruments, products, intervals, modes, ranges, speeds }) selector.SelectedIndex = 0;
            seek.Text = model.CutUtc.AddDays(-7).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            model.ChartChanged += Redraw;
            initializing = false; started = true;
            await RunAsync(SelectAsync);
        }
        else if (reloadOnActivate)
        {
            reloadOnActivate = false;
            await RunAsync(() => model.ReloadAsync());
        }
    }

    public void Deactivate()
    {
        active = false;
        if (DataContext is not HistoryWorkspaceViewModel current) return;
        reloadOnActivate = current.Busy && current.Bars.Length == 0;
        current.Suspend();
    }

    private Task SelectAsync() => model.SelectAsync((string)instruments.SelectedItem!, products.SelectedIndex == 0
        ? HistoryMarketProduct.Spot : HistoryMarketProduct.UsdMPerpetual, (string)intervals.SelectedItem!,
        modes.SelectedIndex == 0 ? HistoryAvailabilityMode.Modeled : HistoryAvailabilityMode.Observed);
    private async void SelectionChanged(object? sender, SelectionChangedEventArgs args)
    { if (!initializing && active) await RunAsync(SelectAsync); }
    private void Redraw(bool reset) => chart.Show(model.Bars, model.Series, model.CutUtc, log.IsChecked == true, reset, model.Gaps, model.VisibleRange);
    private async Task RunAsync(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or ArgumentException or FormatException or TimeoutException
            or UnauthorizedAccessException or System.Text.Json.JsonException or Microsoft.Data.Sqlite.SqliteException or System.ComponentModel.Win32Exception)
        { model.ReportError(error); }
    }
    private async void ApplyRange(object? sender, RoutedEventArgs args) => await RunAsync(() => model.RangeAsync((string)ranges.SelectedItem!));
    private async void Latest(object? sender, RoutedEventArgs args) => await RunAsync(() => model.LatestAsync());
    private async void Older(object? sender, RoutedEventArgs args) => await RunAsync(() => model.OlderAsync());
    private async void Seek(object? sender, RoutedEventArgs args) => await RunAsync(() => model.SeekAsync(DateTimeOffset.ParseExact(
        seek.Text ?? "", "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal)));
    private async void Rewind(object? sender, RoutedEventArgs args) => await RunAsync(() => model.StepAsync(backwards: true));
    private async void Step(object? sender, RoutedEventArgs args) => await RunAsync(() => model.StepAsync());
    private async void Play(object? sender, RoutedEventArgs args) => await RunAsync(() => model.PlayAsync(
        TimeSpan.FromMilliseconds(speeds.SelectedIndex switch { 1 => 500, 2 => 200, _ => 1000 })));
    private void Pause(object? sender, RoutedEventArgs args) => model.Pause();

    public void Dispose()
    {
        if (disposed) return;
        Deactivate(); disposed = true;
        if (DataContext is HistoryWorkspaceViewModel current) { current.ChartChanged -= Redraw; current.Dispose(); }
        chart.Dispose();
        GC.SuppressFinalize(this);
    }
}
