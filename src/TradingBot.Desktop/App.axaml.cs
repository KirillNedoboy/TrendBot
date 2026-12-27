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
            LocalAttachmentMarket? localOnly = options.AttachReadOnly ? new() : null;
            TerminalViewModel model = new(new ChartlessSavedStateReader(),
                new LauncherClient(options.RepositoryRoot, options.AttachReadOnly),
                async action => await Dispatcher.UIThread.InvokeAsync(action), TimeProvider.System,
                localOnly is not null ? localOnly : new LiveMarketFeed(), new DesktopJournalReader(options.RepositoryRoot, TimeProvider.System),
                localOnly is not null ? localOnly : new ChartlessHistoryService(options.RepositoryRoot),
                attachReadOnly: options.AttachReadOnly, exitPreferences: new(options.RepositoryRoot, options.AttachSettingsRoot),
                candidateReader: new ProposalCandidateReader(options.RepositoryRoot),
                candleStore: new LocalCandleStore(options.RepositoryRoot));
            model.ShowCandidates = false;
            model.SelectedScope = options.Local ? 1 : 0;
            desktop.MainWindow = new MainWindow(model);
        }
        base.OnFrameworkInitializationCompleted();
    }
}
