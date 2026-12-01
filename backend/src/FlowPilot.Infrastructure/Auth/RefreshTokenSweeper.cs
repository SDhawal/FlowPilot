using Microsoft.Extensions.Logging;

namespace FlowPilot.Infrastructure.Auth;

/// <summary>What one sweep did.</summary>
public sealed record SweepResult(int DeletedCount, int Batches, TimeSpan Elapsed);

/// <summary>
/// One cleanup pass: delete expired refresh-token rows in batches until a batch comes back short, then log what
/// happened (docs/features/auth.md §4.15). The log is the evidence for the "no ExpiresAt index" decision (§3.3):
/// a sweep slower than <see cref="SlowThreshold"/> logs a Warning, which is the trigger to revisit it.
/// </summary>
public sealed partial class RefreshTokenSweeper(
    IExpiredRefreshTokenDeleter deleter,
    TimeProvider timeProvider,
    ILogger<RefreshTokenSweeper> logger,
    int batchSize = RefreshTokenSweeper.DefaultBatchSize)
{
    public const int DefaultBatchSize = 1_000;

    /// <summary>The §3.3 revisit trigger. A constant, not config: changing it is a decision, not a tweak.</summary>
    public static readonly TimeSpan SlowThreshold = TimeSpan.FromSeconds(1);

    public async Task<SweepResult> SweepAsync(CancellationToken cancellationToken)
    {
        var started = timeProvider.GetTimestamp();
        var now = timeProvider.GetUtcNow(); // one cut-off for the whole sweep
        var total = 0;
        var batches = 0;
        int deleted;

        do
        {
            deleted = await deleter.DeleteExpiredBatchAsync(now, batchSize, cancellationToken);
            total += deleted;
            batches++;
        }
        while (deleted == batchSize);

        var elapsed = timeProvider.GetElapsedTime(started);
        var elapsedMs = (long)elapsed.TotalMilliseconds;

        // Counts and timing only: never ids or hashes.
        LogSweepCompleted(logger, total, batches, elapsedMs);
        if (elapsed > SlowThreshold)
        {
            LogSweepSlow(logger, total, batches, elapsedMs);
        }

        return new SweepResult(total, batches, elapsed);
    }

    [LoggerMessage(EventName = "RefreshTokenSweepCompleted", Level = LogLevel.Information,
        Message = "Refresh token sweep deleted {DeletedCount} expired rows in {Batches} batches in {ElapsedMs} ms")]
    private static partial void LogSweepCompleted(ILogger logger, int deletedCount, int batches, long elapsedMs);

    [LoggerMessage(EventName = "RefreshTokenSweepSlow", Level = LogLevel.Warning,
        Message = "Refresh token sweep took {ElapsedMs} ms ({DeletedCount} rows, {Batches} batches): over 1 s, revisit the ExpiresAt index decision (docs/features/auth.md §3.3)")]
    private static partial void LogSweepSlow(ILogger logger, int deletedCount, int batches, long elapsedMs);
}
