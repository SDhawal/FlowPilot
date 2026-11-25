using FlowPilot.Application.Auth;
using FlowPilot.Application.Common;
using Microsoft.AspNetCore.Identity;

namespace FlowPilot.Infrastructure.Identity;

/// <summary>Turns Identity's error codes into our <see cref="Error"/>, so no Identity type leaves Infrastructure.</summary>
public static class IdentityErrorMapper
{
    public static Error ToError(IEnumerable<IdentityError> errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        var list = errors.ToList();
        if (list.Count == 0)
        {
            throw new ArgumentException("A failed IdentityResult must contain at least one error.", nameof(errors));
        }

        // A taken email (or user name, which is the email) is a conflict, not a validation problem,
        // and the client gets the fixed wording, never Identity's (which echoes the address).
        if (list.Exists(e => e.Code is nameof(IdentityErrorDescriber.DuplicateEmail) or nameof(IdentityErrorDescriber.DuplicateUserName)))
        {
            return AuthErrors.EmailAlreadyRegistered;
        }

        var fieldErrors = list
            .GroupBy(e => FieldFor(e.Code), StringComparer.Ordinal)
            .ToDictionary(
                g => g.Key,
                g => g.Select(e => e.Description).Distinct(StringComparer.Ordinal).ToArray(),
                StringComparer.Ordinal);

        return Error.Validation(fieldErrors);
    }

    /// <summary>Every password rule's code starts with "Password"; the rest (InvalidEmail, InvalidUserName…) are about the email.</summary>
    private static string FieldFor(string code) =>
        code.StartsWith("Password", StringComparison.Ordinal) ? AuthErrors.PasswordField : AuthErrors.EmailField;
}
