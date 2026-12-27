using System.Net;

namespace TradingBot.App;

internal sealed class OkxScheduledRestException(HttpStatusCode status, TimeSpan? retryAfter)
    : HttpRequestException($"Scheduled OKX REST returned HTTP {(int)status}.", null, status)
{
    internal HttpStatusCode Status { get; } = status;
    internal TimeSpan? RetryAfter { get; } = retryAfter;
}

/// <summary>Periodic closed-bar repair is independent of WebSocket delivery and never replays live sends.</summary>
internal static class OkxClosedBarRecovery
{
    internal static readonly TimeSpan CloseGrace = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan Cadence = TimeSpan.FromSeconds(30);
    internal const int MaximumPageRows = 32;

    internal static (bool Blocked, DateTimeOffset RetryAt) HandleHttpFailure(OkxScheduledRestException error, DateTimeOffset now)
    {
        // Authoritative client/access failures are terminal for this observer session;
        // do not try a different endpoint or interfere with a healthy existing WS.
        if ((int)error.Status is >= 400 and < 500 and not (408 or 429))
            return (true, DateTimeOffset.MaxValue);
        TimeSpan delay = error.RetryAfter is { } retry && retry > Cadence ? retry : Cadence;
        return (false, delay >= DateTimeOffset.MaxValue - now ? DateTimeOffset.MaxValue : now + delay);
    }

    internal static async Task RunAsync(TimeProvider clock, TimeSpan initialDelay, TimeSpan cadence,
        Func<CancellationToken, Task> repair, CancellationToken cancellationToken)
    {
        TimeSpan delay = initialDelay;
        while (true)
        {
            await Task.Delay(delay, clock, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            await repair(cancellationToken).ConfigureAwait(false);
            delay = cadence;
        }
    }
}
