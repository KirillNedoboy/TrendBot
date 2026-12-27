using TradingBot.Infrastructure;

namespace TradingBot.Desktop.Models;

public sealed record DesktopStreamJournal(DesktopSelection Selection, SignalJournalSnapshot Snapshot,
    SignalOnlyJournalView View, DateTimeOffset? NativeThrough, string? FaultStage, string? ReadError);

public sealed record DesktopJournalState(DesktopScope Scope, IReadOnlyList<DesktopStreamJournal> Streams,
    IReadOnlyList<SignalOutboxDeliverySnapshot> Deliveries, DateTimeOffset ReadAt, string? DeliveryError)
{
    public TradingBot.Core.FourHourBook? FourHour { get; init; }
    public string? FourHourError { get; init; }
    public TradingBot.Core.UnifiedVariantBook? VariantModels { get; init; }
    public static DesktopJournalState Empty(DesktopScope scope) => new(scope, [], [], DateTimeOffset.MinValue, null);
}

public sealed record DesktopHistoryWindow(DateTimeOffset ReadAt, DateTimeOffset SeedAt,
    int WarmupBars, int MissingBars, int Requests, bool Following, bool CanLoadOlder,
    long CacheRevision, string? Issue)
{
    public string? Venue { get; init; }
}
