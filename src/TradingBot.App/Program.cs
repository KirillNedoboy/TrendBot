namespace TradingBot.App;

/// <summary>Inert startup status used to verify application composition.</summary>
public static class Bootstrap
{
    public static string StatusMessage => "TradingBot.App scaffold ready.";

    public static int ComposedModuleCount =>
        new[]
        {
            typeof(TradingBot.Core.AssemblyMarker),
            typeof(TradingBot.Exchange.Binance.AssemblyMarker),
            typeof(TradingBot.Infrastructure.AssemblyMarker),
            typeof(TradingBot.Backtesting.AssemblyMarker),
        }.Length;

    public static int Run()
    {
        Console.WriteLine(StatusMessage);
        return 0;
    }
}

internal static class Program
{
    public static int Main(string[]? args = null)
    {
        if (args is { Length: > 0 } && args[0] == ProposalHistoricalCommand.Name)
            return ProposalHistoricalCommand.Run(args, Console.OpenStandardInput(), Console.Out, Console.Error);

        if (args is { Length: > 0 } && args[0] == ProposalCompareCommand.Name)
            return ProposalCompareCommand.Run(args, Console.OpenStandardInput(), Console.Out, Console.Error);

        if (args is { Length: > 0 } && args[0] == StrategyProposalSignalScanner.CommandName)
        {
            return StrategyProposalSignalScanner.RunAsync(args, Console.Out, Console.Error).GetAwaiter().GetResult();
        }

        if (args is { Length: > 0 } && args[0] == ProposalRankCommand.Name)
        {
            return ProposalRankCommand.Run(args, Console.OpenStandardInput(), Console.Out, Console.Error);
        }

        if (args is { Length: > 0 } && StringComparer.Ordinal.Equals(args[0], History.HistoryCommands.CommandName))
        {
            return History.HistoryCommands.RunAsync(args).GetAwaiter().GetResult();
        }

        if (args is { Length: > 0 }
            && StringComparer.OrdinalIgnoreCase.Equals(args[0], BybitDemoCommand.CommandName))
        {
            return BybitDemoCommand.RunAsync(args).GetAwaiter().GetResult();
        }

        if (args is { Length: > 0 }
            && StringComparer.OrdinalIgnoreCase.Equals(args[0], "shadow"))
        {
            return OperationalShadowCommand.RunAsync().GetAwaiter().GetResult();
        }

        if (args is { Length: > 0 }
            && StringComparer.OrdinalIgnoreCase.Equals(args[0],
                OperationalShadowAuditCommand.CommandName))
        {
            return OperationalShadowAuditCommand.RunAsync(args).GetAwaiter().GetResult();
        }
        if (args is { Length: > 0 }
            && StringComparer.OrdinalIgnoreCase.Equals(args[0],
                SignalOnlyCommand.CommandName))
        {
            return SignalOnlyCommand.RunAsync(args).GetAwaiter().GetResult();
        }

        return Bootstrap.Run();
    }
}
