namespace FlowPilot.Infrastructure.Auth;

/// <summary>Deletes expired refresh-token rows in bounded batches (docs/features/auth.md §4.15).</summary>
public interface IExpiredRefreshTokenDeleter
{
    /// <summary>Deletes up to <paramref name="batchSize"/> rows whose <c>ExpiresAt</c> is before <paramref name="now"/>; returns how many.</summary>
    Task<int> DeleteExpiredBatchAsync(DateTimeOffset now, int batchSize, CancellationToken cancellationToken);
}
