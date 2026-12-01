using FlowPilot.Application.Common;
using FluentValidation;

namespace FlowPilot.Application.Auth.Refresh;

/// <summary>
/// <c>POST /api/auth/refresh</c> (docs/features/auth.md §4.5): rotate the refresh token, detect reuse, and tolerate
/// the harmless kind of reuse (two tabs, a retried request) inside a short grace window.
/// </summary>
/// <remarks>
/// Every failure is the same 401 "Session expired": the client can't tell (and needn't know) whether the token was
/// unknown, expired, revoked, reused or outdated by a password change.
/// </remarks>
public sealed class RefreshSessionHandler(
    IValidator<RefreshSessionCommand> validator,
    IRefreshTokenStore store,
    IAccessTokenIssuer accessTokens,
    IAuthEventLog events,
    RefreshTokenOptions options,
    TimeProvider timeProvider)
{
    public async Task<Result<IssuedSession>> HandleAsync(RefreshSessionCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (command.FromBody)
        {
            var shape = await validator.ValidateAsync(command, cancellationToken);
            if (!shape.IsValid)
            {
                return shape.ToError();
            }
        }

        // Step 1: not 32 bytes of base64url → can't be ours. Decided without a database call.
        if (!RefreshTokenFactory.TryHash(command.RefreshToken, out var hash))
        {
            return AuthErrors.SessionExpired;
        }

        // One transaction: rotation + successor insert (or family revocation) commit together or not at all.
        return await store.InTransactionAsync(ct => RefreshAsync(hash, ct), cancellationToken);
    }

    private async Task<Result<IssuedSession>> RefreshAsync(byte[] hash, CancellationToken ct)
    {
        var now = timeProvider.GetUtcNow();

        // Steps 2–4: the row exists, hasn't expired, and its owner's security stamp hasn't changed since sign-in.
        var row = await store.FindByHashAsync(hash, ct);
        if (row is null || row.ExpiresAt <= now || row.Owner is null
            || !StampHasher.Matches(row.Owner.SecurityStamp, row.StampHash))
        {
            return AuthErrors.SessionExpired;
        }

        // Step 5: the normal case. Compare-and-set, so of two racing requests exactly one rotates.
        if (row.IsActive)
        {
            var successorId = Guid.CreateVersion7();
            if (await store.TryRotateAsync(row.Id, successorId, now, ct))
            {
                return await IssueInFamilyAsync(row, successorId, now, ct);
            }

            // Lost the race: another request rotated it a moment ago. Read what it left and carry on below.
            // This is a fresh read: the owner's stamp may have changed since the first one (sign out everywhere
            // in between), which is why IssueInFamilyAsync re-checks it.
            row = await store.FindByHashAsync(hash, ct);
            if (row is null)
            {
                return AuthErrors.SessionExpired;
            }
        }

        // Step 6: a token that was already exchanged comes back.
        if (row.RevokedReason == RefreshTokenRevocationReason.Rotated && row.RevokedAt is { } rotatedAt)
        {
            if (now - rotatedAt <= options.ReuseGrace && await store.FamilyHasActiveTokenAsync(row.FamilyId, now, ct))
            {
                // Two tabs or a retry: same client, a moment apart. Give it a sibling instead of signing everyone out.
                var sibling = await IssueInFamilyAsync(row, Guid.CreateVersion7(), now, ct);
                if (sibling.IsSuccess)
                {
                    events.RefreshTokenGraceReuse(row.UserId, row.FamilyId); // only when a sibling really was issued
                }

                return sibling;
            }

            // Outside the window (or the family is already dead): someone else is holding an old token.
            // We can't tell thief from owner, so end the session for both; the owner just signs in again.
            await store.RevokeFamilyAsync(row.FamilyId, RefreshTokenRevocationReason.ReuseDetected, now, ct);
            events.RefreshTokenReuseDetected(row.UserId, row.FamilyId);
            return AuthErrors.SessionExpired;
        }

        // Step 7: signed out, replaced, signed out everywhere, or already revoked for reuse.
        return AuthErrors.SessionExpired;
    }

    /// <summary>
    /// A new token in the same family: same session id, same stamp hash, same absolute cap.
    /// The stamp check lives here, not only at the first read, so no path can issue a token after the user's stamp
    /// changed: a token signed with the <em>new</em> stamp would pass the per-request session check for 15 minutes.
    /// </summary>
    private async Task<Result<IssuedSession>> IssueInFamilyAsync(
        StoredRefreshToken previous, Guid id, DateTimeOffset now, CancellationToken ct)
    {
        if (previous.Owner is not { } owner || !StampHasher.Matches(owner.SecurityStamp, previous.StampHash))
        {
            return AuthErrors.SessionExpired;
        }

        var refresh = RefreshTokenFactory.Create();
        var expiresAt = RefreshTokenLifetime.Next(now, previous.FamilyExpiresAt, options);

        await store.AddAsync(
            new NewRefreshToken(id, previous.UserId, previous.FamilyId, refresh.Hash, previous.StampHash, now, expiresAt, previous.FamilyExpiresAt),
            ct);

        // Step 8: sid = family id, sst = hash of the current stamp.
        var access = accessTokens.Issue(previous.UserId, previous.FamilyId, owner.SecurityStamp);
        return new IssuedSession(access, refresh.Token, expiresAt, owner.User);
    }
}
