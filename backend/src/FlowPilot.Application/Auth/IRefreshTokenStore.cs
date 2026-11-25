namespace FlowPilot.Application.Auth;

/// <summary>
/// Persistence for refresh tokens. The refresh <em>decisions</em> (rotate, grace, reuse) live in the
/// Application handler; this interface only offers the small, atomic steps they're built from,
/// so the handler can be unit-tested with a fake.
/// </summary>
public interface IRefreshTokenStore
{
    /// <summary>
    /// Runs <paramref name="work"/> in one database transaction and commits if it returns normally.
    /// Taking a delegate (not returning a transaction object) lets the implementation retry the whole
    /// unit under the database's execution strategy.
    /// </summary>
    Task<T> InTransactionAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken);

    /// <summary>The row with this token hash, joined to its owner, or <c>null</c>.</summary>
    Task<StoredRefreshToken?> FindByHashAsync(byte[] tokenHash, CancellationToken cancellationToken);

    /// <summary>
    /// Compare-and-set: marks the token <see cref="RefreshTokenRevocationReason.Rotated"/> and links its successor,
    /// but only if it's still active. Returns <c>false</c> when a concurrent request rotated it first.
    /// </summary>
    Task<bool> TryRotateAsync(Guid tokenId, Guid successorId, DateTimeOffset now, CancellationToken cancellationToken);

    Task AddAsync(NewRefreshToken token, CancellationToken cancellationToken);

    /// <summary>Whether the family still has an active token that hasn't expired.</summary>
    Task<bool> FamilyHasActiveTokenAsync(Guid familyId, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Revokes every active token of the family. Returns how many were revoked.</summary>
    Task<int> RevokeFamilyAsync(Guid familyId, RefreshTokenRevocationReason reason, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Revokes every active token of the user. Returns how many were revoked.</summary>
    Task<int> RevokeAllForUserAsync(Guid userId, RefreshTokenRevocationReason reason, DateTimeOffset now, CancellationToken cancellationToken);
}
