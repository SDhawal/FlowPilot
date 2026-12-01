using FlowPilot.Application.Common;

namespace FlowPilot.Application.Auth.Logout;

/// <summary>
/// <c>POST /api/auth/logout-all</c> (docs/features/auth.md §4.7): "I lost my phone". Ends every session of the
/// signed-in user, on every device, effective on the next request each of them makes.
/// </summary>
public sealed class LogoutAllHandler(
    ICurrentUser currentUser,
    IIdentityService identityService,
    IRefreshTokenStore store,
    IAuthEventLog events,
    TimeProvider timeProvider)
{
    public async Task<Result<int>> HandleAsync(CancellationToken cancellationToken)
    {
        var userId = currentUser.RequiredUserId;

        // 1. New security stamp: every access token (sst) and every refresh family (StampHash) now carries an
        //    outdated hash, so all of them fail at once, even if step 2 never ran. This is the real switch.
        if (!await identityService.RotateSecurityStampAsync(userId, cancellationToken))
        {
            return AuthErrors.SessionExpired; // deleted between the session check and here
        }

        // 2. Mark the rows too: the session check then fails on "no active family" as well, and the
        //    database says plainly what happened (LogoutAll), not just "stamp mismatch".
        var revoked = await store.RevokeAllForUserAsync(
            userId, RefreshTokenRevocationReason.LogoutAll, timeProvider.GetUtcNow(), cancellationToken);

        events.SessionRevoked(userId, familyId: null, RefreshTokenRevocationReason.LogoutAll);
        return revoked;
    }
}
