using FlowPilot.Application.Auth;
using FlowPilot.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace FlowPilot.Infrastructure.Auth;

/// <summary>
/// The per-request session check (docs/features/auth.md §4.9): one indexed query that answers "does this user
/// still exist, is the token's stamp hash current, and is the session (refresh family) still active?".
/// No caching, so sign-out, sign-out-everywhere and account deletion take effect on the very next request.
/// </summary>
public sealed class SessionValidator(AppDbContext db, TimeProvider timeProvider) : ISessionValidator
{
    public async Task<bool> IsCurrentAsync(Guid userId, Guid sessionId, string stampClaim, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();

        // One round trip: the user's stamp plus an EXISTS over the partial "active family" index.
        var row = await db.Users
            .AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new
            {
                u.SecurityStamp,
                SessionActive = db.RefreshTokens.Any(t =>
                    t.FamilyId == sessionId && t.UserId == userId && t.RevokedAt == null && t.ExpiresAt > now),
            })
            .SingleOrDefaultAsync(cancellationToken);

        return row is { SessionActive: true, SecurityStamp: { } stamp }
            && StampHasher.MatchesClaim(stamp, stampClaim);
    }
}
