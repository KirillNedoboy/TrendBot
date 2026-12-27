using TradingBot.Desktop.Models;

namespace TradingBot.Desktop.Services;

public sealed record CandidateReadResult(IReadOnlyList<SignalRow> Rows, string Status)
{
    public bool IsAvailable { get; init; }
}

public interface IDesktopCandidateReader
{
    Task<CandidateReadResult> ReadAsync(DateTimeOffset now, CancellationToken cancellationToken);
}

internal sealed class ProposalCandidateReader(string repository) : IDesktopCandidateReader
{
    public Task<CandidateReadResult> ReadAsync(DateTimeOffset now, CancellationToken cancellationToken) =>
        Task.Run(() => ProposalStatusView.ReadHistory(repository, now), cancellationToken);
}
