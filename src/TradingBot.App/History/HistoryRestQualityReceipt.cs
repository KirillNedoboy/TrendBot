using TradingBot.Core.History;
using TradingBot.Exchange.Binance.History;

namespace TradingBot.App.History;

public sealed record HistoryRestQualityReceipt(string Version, MarketSeriesKey Series, HistoryTimeRange Range,
    string ArtifactId, DateTimeOffset RetrievedAt, string AccessPolicyId, HistoryRestIssue[] Issues);

public sealed record HistoryCampaignAmendment(string Version, string CampaignId, string ApprovalId,
    DateTimeOffset ApprovedAt, DateTimeOffset AbsoluteDeadlineUtc, bool AllowReceiptedSourceGaps, long? MaximumNetworkBytes = null,
    int? MaximumRequests = null, DateTimeOffset? AccessEndUtc = null, string? SourceResolutionPolicy = null);
