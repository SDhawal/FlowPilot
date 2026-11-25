using Microsoft.AspNetCore.Identity;

namespace FlowPilot.Infrastructure.Identity;

/// <summary>
/// Identity's error messages, reworded for people (one message per rule, docs/features/auth.md §3.4).
/// Only the rules we enable are overridden; the rest keep Identity's defaults.
/// </summary>
public class AppIdentityErrorDescriber : IdentityErrorDescriber
{
    public const string PasswordContainsEmailCode = "PasswordContainsEmail";

    public override IdentityError PasswordTooShort(int length) => new()
    {
        Code = nameof(PasswordTooShort),
        Description = $"Password must be at least {length} characters.",
    };

    public override IdentityError PasswordRequiresUniqueChars(int uniqueChars) => new()
    {
        Code = nameof(PasswordRequiresUniqueChars),
        Description = $"Password must use at least {uniqueChars} different characters.",
    };

    /// <summary>Used by <see cref="EmailNotInPasswordValidator"/>; Identity has no built-in rule for it.</summary>
    public virtual IdentityError PasswordContainsEmail() => new()
    {
        Code = PasswordContainsEmailCode,
        Description = "Password must not contain your email address.",
    };
}
