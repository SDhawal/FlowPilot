using FlowPilot.Application.Common;

namespace FlowPilot.Application.Auth.GetCurrentUser;

/// <summary><c>GET /api/me</c>: the signed-in user's account.</summary>
public sealed class GetCurrentUserHandler(ICurrentUser currentUser, IIdentityService identityService)
{
    public async Task<Result<UserSummary>> HandleAsync(CancellationToken cancellationToken)
    {
        // Scoped by the verified token's subject, never by anything the client sends.
        var user = await identityService.FindByIdAsync(currentUser.RequiredUserId, cancellationToken);

        // The session check already rejects deleted users; this covers a delete between that check and here.
        return user is null ? AuthErrors.SessionExpired : user;
    }
}
