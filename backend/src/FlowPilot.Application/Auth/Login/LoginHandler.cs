using FlowPilot.Application.Common;
using FluentValidation;

namespace FlowPilot.Application.Auth.Login;

/// <summary><c>POST /api/auth/login</c>: check the password and start a new session on this device.</summary>
public sealed class LoginHandler(
    IValidator<LoginCommand> validator,
    IIdentityService identityService,
    IRefreshTokenStore store,
    SessionIssuer sessions,
    TimeProvider timeProvider)
{
    public async Task<Result<IssuedSession>> HandleAsync(LoginCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        var shape = await validator.ValidateAsync(command, cancellationToken);
        if (!shape.IsValid)
        {
            return shape.ToError();
        }

        // Unknown email, wrong password and locked account all come back as null, in about the same time.
        var user = await identityService.VerifyCredentialsAsync(command.Email, command.Password, cancellationToken);
        if (user is null)
        {
            return AuthErrors.InvalidCredentials;
        }

        // Only now, with the password proven: a wrong guess must never sign this browser out.
        await ReplacePreviousSessionAsync(command.PreviousRefreshToken, cancellationToken);

        // A new family every time: each sign-in is its own session, revocable on its own.
        return await sessions.StartFamilyAsync(user, cancellationToken);
    }

    /// <summary>
    /// The browser is about to receive a new cookie, which overwrites the old one. Revoke the old session so it
    /// doesn't linger, unreachable but alive, until it expires. Whose session it was doesn't matter: this
    /// browser is done with it either way (that's also what makes switching accounts clean).
    /// </summary>
    private async Task ReplacePreviousSessionAsync(string? previousRefreshToken, CancellationToken cancellationToken)
    {
        if (!RefreshTokenFactory.TryHash(previousRefreshToken, out var hash))
        {
            return;
        }

        var previous = await store.FindByHashAsync(hash, cancellationToken);
        if (previous is not null)
        {
            await store.RevokeFamilyAsync(
                previous.FamilyId, RefreshTokenRevocationReason.Replaced, timeProvider.GetUtcNow(), cancellationToken);
        }
    }
}
