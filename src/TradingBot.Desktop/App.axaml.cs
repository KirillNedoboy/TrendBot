using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using TradingBot.Desktop.Services;
using TradingBot.Desktop.ViewModels;

namespace TradingBot.Desktop;

public sealed partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            DesktopOptions options = Program.Options;
            TerminalViewModel model = new(new SavedStateReader(options.RepositoryRoot),
                new LauncherClient(options.RepositoryRoot),
                async action => await Dispatcher.UIThread.InvokeAsync(action), TimeProvider.System,
                new LiveMarketFeed(), new DesktopJournalReader(options.RepositoryRoot, TimeProvider.System),
                new DesktopHistoryService(options.RepositoryRoot, TimeProvider.System));
            model.SelectedScope = options.Local ? 1 : 0;
            desktop.MainWindow = new MainWindow(model);
        }
        base.OnFrameworkInitializationCompleted();
    }
}
