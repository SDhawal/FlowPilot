namespace FlowPilot.Application.Auth;

/// <summary>
/// The per-request check that makes revocation immediate: a valid signature isn't enough,
/// the account and the session must still be alive. Runs on every authenticated request, uncached.
/// </summary>
public interface ISessionValidator
{
    /// <summary>
    /// <c>true</c> only if the user exists, its security stamp still hashes to <paramref name="stampClaim"/>
    /// (the token's <c>sst</c>), and the family <paramref name="sessionId"/> has an active, unexpired refresh token.
    /// Database failures throw: the request then fails closed with a 500.
    /// </summary>
    Task<bool> IsCurrentAsync(Guid userId, Guid sessionId, string stampClaim, CancellationToken cancellationToken);
}
