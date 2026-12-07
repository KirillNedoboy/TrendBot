namespace TradingBot.Infrastructure.History;

public sealed record HistoryArchiveRowFault(int RowNumber, long RawOpen, long RawInclusiveClose, string Reason);
public sealed record HistoryArchiveRejection(string Version, HistoryArchiveKey Key, string Sha256,
    string Checksum, DateTimeOffset RetrievedAt, HistoryArchiveRowFault Fault,
    string ApprovalId, string TermsVersion, string AccessPolicyId);

public static class HistoryArchiveRejectionData
{
    public const string RowFault = "trendbot-history-archive-row-fault-v1";
    public const string Rejection = "trendbot-history-archive-rejection-v1";
}
