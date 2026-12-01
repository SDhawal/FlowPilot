using FlowPilot.Application.Auth;
using FlowPilot.Infrastructure.Identity;
using FlowPilot.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace FlowPilot.Infrastructure.Auth;

/// <summary>
/// Postgres persistence for refresh tokens (docs/features/auth.md §3.3, §4.5). Every statement is keyed by a
/// token hash, a family id or a user id taken from a verified credential, never by client input.
/// Writes that change state are single statements (<c>ExecuteUpdateAsync</c>), so they're atomic on their own
/// and need no tracked entities.
/// </summary>
public sealed class RefreshTokenStore(AppDbContext db) : IRefreshTokenStore, IExpiredRefreshTokenDeleter
{
    /// <summary>
    /// Expired rows are useless: a token past its own <c>ExpiresAt</c> can't refresh, and reuse detection only matters
    /// while a token could still be presented. Rows are deleted in batches so one sweep never holds a long lock.
    /// Revoked-but-unexpired rows are kept on purpose: reuse detection needs them until they expire.
    /// </summary>
    public Task<int> DeleteExpiredBatchAsync(DateTimeOffset now, int batchSize, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);

        return db.RefreshTokens
            .Where(t => t.ExpiresAt < now)
            .OrderBy(t => t.Id)
            .Take(batchSize)
            .ExecuteDeleteAsync(cancellationToken);
    }

    public Task<T> InTransactionAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(work);

        // Through the execution strategy, so that if retries are ever enabled the *whole* unit is retried,
        // not a single statement in the middle of it. The work must therefore be safe to run again.
        var strategy = db.Database.CreateExecutionStrategy();
        return strategy.ExecuteAsync(
            (db, work),
            async (_, state, ct) =>
            {
                // A retried attempt must start clean: an entity added by a failed attempt would otherwise still be
                // tracked, and the retry's SaveChanges would insert it a second time.
                state.db.ChangeTracker.Clear();
                await using var transaction = await state.db.Database.BeginTransactionAsync(ct);
                var result = await state.work(ct);
                await transaction.CommitAsync(ct);
                return result; // an exception before Commit rolls everything back on dispose
            },
            verifySucceeded: null,
            cancellationToken);
    }

    public async Task<StoredRefreshToken?> FindByHashAsync(byte[] tokenHash, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tokenHash);

        // One query: the row (by the unique hash index) plus its owner's current stamp.
        var row = await db.RefreshTokens
            .AsNoTracking()
            .Where(t => t.TokenHash == tokenHash)
            .Select(t => new
            {
                Token = t,
                Owner = db.Users
                    .Where(u => u.Id == t.UserId)
                    .Select(u => new { u.Id, u.Email, u.CreatedAt, u.SecurityStamp })
                    .FirstOrDefault(),
            })
            .SingleOrDefaultAsync(cancellationToken);

        if (row is null)
        {
            return null;
        }

        var owner = row.Owner is { Email: { } email, SecurityStamp: { } stamp }
            ? new AuthUser(new UserSummary(row.Owner.Id, email, row.Owner.CreatedAt), stamp)
            : null;

        var t = row.Token;
        return new StoredRefreshToken(
            t.Id, t.UserId, t.FamilyId, t.StampHash, t.ExpiresAt, t.FamilyExpiresAt, t.RevokedAt, t.RevokedReason, owner);
    }

    public async Task<bool> TryRotateAsync(Guid tokenId, Guid successorId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // Compare-and-set: "revoke it, but only if it's still active". When two requests race, Postgres makes the
        // second UPDATE wait for the first one's row lock, re-checks the WHERE, and updates 0 rows.
        var updated = await db.RefreshTokens
            .Where(t => t.Id == tokenId && t.RevokedAt == null)
            .ExecuteUpdateAsync(
                set => set
                    .SetProperty(t => t.RevokedAt, now)
                    .SetProperty(t => t.RevokedReason, RefreshTokenRevocationReason.Rotated)
                    .SetProperty(t => t.ReplacedById, successorId),
                cancellationToken);

        return updated == 1;
    }

    public async Task AddAsync(NewRefreshToken token, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(token);

        var entity = new RefreshToken
        {
            Id = token.Id,
            UserId = token.UserId,
            FamilyId = token.FamilyId,
            TokenHash = token.TokenHash,
            StampHash = token.StampHash,
            CreatedAt = token.CreatedAt,
            ExpiresAt = token.ExpiresAt,
            FamilyExpiresAt = token.FamilyExpiresAt,
        };

        db.RefreshTokens.Add(entity);
        await db.SaveChangesAsync(cancellationToken);
        db.Entry(entity).State = EntityState.Detached; // nothing stays tracked between steps
    }

    public Task<bool> FamilyHasActiveTokenAsync(Guid familyId, DateTimeOffset now, CancellationToken cancellationToken) =>
        db.RefreshTokens
            .AsNoTracking()
            .AnyAsync(t => t.FamilyId == familyId && t.RevokedAt == null && t.ExpiresAt > now, cancellationToken);

    public Task<int> RevokeFamilyAsync(
        Guid familyId, RefreshTokenRevocationReason reason, DateTimeOffset now, CancellationToken cancellationToken) =>
        RevokeActiveAsync(t => t.FamilyId == familyId, reason, now, cancellationToken);

    public Task<int> RevokeAllForUserAsync(
        Guid userId, RefreshTokenRevocationReason reason, DateTimeOffset now, CancellationToken cancellationToken) =>
        RevokeActiveAsync(t => t.UserId == userId, reason, now, cancellationToken);

    /// <summary>The most passes one revocation makes; each extra one only runs if the previous pass still found rows.</summary>
    internal const int MaxRevocationPasses = 5;

    /// <summary>
    /// Revokes every active row in scope, including a successor that a concurrent refresh is inserting right now.
    /// </summary>
    /// <remarks>
    /// Under READ COMMITTED, an UPDATE picks its rows from a snapshot taken when the statement starts. If it waits on a
    /// row that a refresh has locked, it re-checks that row once the refresh commits, but it never sees the successor
    /// the refresh inserted. So one statement could revoke nothing and leave the new token alive.
    /// The first pass has already waited for any in-flight rotation to commit, so a second statement (a fresh snapshot)
    /// sees the successor. Keep going while a pass still finds rows (a chain of rotations), up to a small cap.
    /// Normally pass two finds nothing: one extra indexed UPDATE that touches no rows.
    /// </remarks>
    private async Task<int> RevokeActiveAsync(
        System.Linq.Expressions.Expression<Func<RefreshToken, bool>> scope,
        RefreshTokenRevocationReason reason,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var total = 0;
        var pass = 0;
        int revoked;
        do
        {
            revoked = await db.RefreshTokens
                .Where(scope)
                .Where(t => t.RevokedAt == null)
                .ExecuteUpdateAsync(
                    set => set.SetProperty(t => t.RevokedAt, now).SetProperty(t => t.RevokedReason, reason),
                    cancellationToken);
            total += revoked;
            pass++;
        }
        while (pass < 2 || (revoked > 0 && pass < MaxRevocationPasses));

        return total;
    }
}
