namespace FlowPilot.Application.Auth;

/// <summary>Signs short-lived access tokens. Implemented in Infrastructure (HS256 JWT).</summary>
public interface IAccessTokenIssuer
{
    /// <summary>
    /// Issues a token for <paramref name="userId"/> in session <paramref name="sessionId"/>
    /// (the refresh family id). The token carries a hash of <paramref name="securityStamp"/>, never the stamp itself.
    /// </summary>
    AccessToken Issue(Guid userId, Guid sessionId, string securityStamp);
}
