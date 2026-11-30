using System.Security.Claims;
using FlowPilot.Infrastructure.Auth;
using Microsoft.IdentityModel.JsonWebTokens;

namespace FlowPilot.Api.Auth;

/// <summary>Reads our access-token claims. <c>MapInboundClaims = false</c>, so the names are exactly as issued.</summary>
public static class AuthClaims
{
    public const string Subject = JwtRegisteredClaimNames.Sub;
    public const string SessionId = JwtAccessTokenIssuer.SessionIdClaim;
    public const string Stamp = JwtAccessTokenIssuer.StampClaim;

    public static Guid? UserId(this ClaimsPrincipal principal) => ParseGuid(principal, Subject);

    public static Guid? SessionIdOf(this ClaimsPrincipal principal) => ParseGuid(principal, SessionId);

    private static Guid? ParseGuid(ClaimsPrincipal principal, string type) =>
        Guid.TryParse(principal.FindFirst(type)?.Value, out var value) ? value : null;
}
