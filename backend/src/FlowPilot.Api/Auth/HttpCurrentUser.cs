using FlowPilot.Application.Common;

namespace FlowPilot.Api.Auth;

/// <summary><see cref="ICurrentUser"/> from the request's validated access token.</summary>
public sealed class HttpCurrentUser(IHttpContextAccessor accessor) : ICurrentUser
{
    public Guid? UserId => Authenticated()?.UserId();

    public Guid RequiredUserId => UserId
        ?? throw new InvalidOperationException(
            "No authenticated user. The endpoint is missing its authorization requirement.");

    public Guid? SessionId => Authenticated()?.SessionIdOf();

    private System.Security.Claims.ClaimsPrincipal? Authenticated()
    {
        var user = accessor.HttpContext?.User;
        return user?.Identity?.IsAuthenticated == true ? user : null;
    }
}
