using FlowPilot.Application.Auth.Refresh;
using FlowPilot.Application.Common;
using FluentValidation;

namespace FlowPilot.Application.Auth.Logout;

/// <summary>Sign out of this device. Same token sources and body rules as refresh.</summary>
public sealed record LogoutCommand(string? RefreshToken, bool FromBody)
{
    public override string ToString() => $"LogoutCommand {{ FromBody = {FromBody} }}";
}

/// <summary>
/// <c>POST /api/auth/logout</c> (docs/features/auth.md §4.6): revoke the session this token belongs to.
/// Idempotent and silent: an unknown or already-revoked token is still a success, so the endpoint reveals nothing.
/// Revoking the family also kills that session's access tokens on their next request (the session check).
/// </summary>
public sealed class LogoutHandler(
    IValidator<RefreshSessionCommand> validator,
    IRefreshTokenStore store,
    IAuthEventLog events,
    TimeProvider timeProvider)
{
    /// <returns>Whether an active session was ended (informational; the response is 204 either way).</returns>
    public async Task<Result<bool>> HandleAsync(LogoutCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (command.FromBody)
        {
            // Same rule as refresh: a native client that sends no token has a bug worth surfacing (400).
            var shape = await validator.ValidateAsync(new RefreshSessionCommand(command.RefreshToken, FromBody: true), cancellationToken);
            if (!shape.IsValid)
            {
                return shape.ToError();
            }
        }

        if (!RefreshTokenFactory.TryHash(command.RefreshToken, out var hash))
        {
            return false;
        }

        var row = await store.FindByHashAsync(hash, cancellationToken);
        if (row is null)
        {
            return false;
        }

        var revoked = await store.RevokeFamilyAsync(
            row.FamilyId, RefreshTokenRevocationReason.Logout, timeProvider.GetUtcNow(), cancellationToken);
        if (revoked == 0)
        {
            return false; // already signed out (or replaced, or revoked for reuse): nothing to do
        }

        events.SessionRevoked(row.UserId, row.FamilyId, RefreshTokenRevocationReason.Logout);
        return true;
    }
}
