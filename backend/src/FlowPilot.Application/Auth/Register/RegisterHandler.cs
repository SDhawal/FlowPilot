using FlowPilot.Application.Common;
using FluentValidation;

namespace FlowPilot.Application.Auth.Register;

/// <summary><c>POST /api/auth/register</c>: create the account and sign it in on this device.</summary>
public sealed class RegisterHandler(
    IValidator<RegisterCommand> validator,
    IIdentityService identityService,
    SessionIssuer sessions)
{
    public async Task<Result<IssuedSession>> HandleAsync(RegisterCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        var invalid = await ValidateAsync(command, cancellationToken);
        if (invalid is not null)
        {
            return invalid;
        }

        var created = await identityService.CreateUserAsync(command.Email, command.Password, cancellationToken);
        if (created.IsFailure)
        {
            return created.Error; // 409 for a taken email, including a racing insert
        }

        return await sessions.StartFamilyAsync(created.Value, cancellationToken);
    }

    /// <summary>Every failed rule for both fields at once, so the form can show them all in one round trip.</summary>
    private async Task<Error?> ValidateAsync(RegisterCommand command, CancellationToken cancellationToken)
    {
        var shape = await validator.ValidateAsync(command, cancellationToken);
        var fieldErrors = shape.IsValid
            ? new Dictionary<string, string[]>(StringComparer.Ordinal)
            : shape.ToError().FieldErrors.ToDictionary(StringComparer.Ordinal);

        // Run the policy only on a password that passed the shape checks (present, ≤ 128): no hashing work on junk.
        if (!fieldErrors.ContainsKey(AuthErrors.PasswordField))
        {
            var policy = await identityService.ValidatePasswordAsync(command.Email, command.Password, cancellationToken);
            if (policy.Count > 0)
            {
                fieldErrors[AuthErrors.PasswordField] = [.. policy];
            }
        }

        return fieldErrors.Count == 0 ? null : Error.Validation(fieldErrors);
    }
}
