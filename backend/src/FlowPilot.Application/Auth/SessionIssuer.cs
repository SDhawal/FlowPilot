namespace FlowPilot.Application.Auth;

/// <summary>
/// Starts a new session (refresh-token family) for a user who just proved who they are: registration or sign-in.
/// One family per sign-in, so each device can be signed out on its own.
/// </summary>
public sealed class SessionIssuer(
    IRefreshTokenStore store,
    IAccessTokenIssuer accessTokens,
    RefreshTokenOptions options,
    TimeProvider timeProvider)
{
    public async Task<IssuedSession> StartFamilyAsync(AuthUser user, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);

        var now = timeProvider.GetUtcNow();
        var familyId = Guid.CreateVersion7();
        var (expiresAt, familyExpiresAt) = RefreshTokenLifetime.ForNewFamily(now, options);
        var refresh = RefreshTokenFactory.Create();

        // Only the hash is stored; the raw token goes back to the client once and is never kept.
        await store.AddAsync(
            new NewRefreshToken(
                Guid.CreateVersion7(),
                user.User.Id,
                familyId,
                refresh.Hash,
                StampHasher.Hash(user.SecurityStamp),
                now,
                expiresAt,
                familyExpiresAt),
            cancellationToken);

        var access = accessTokens.Issue(user.User.Id, familyId, user.SecurityStamp);
        return new IssuedSession(access, refresh.Token, expiresAt, user.User);
    }
}
