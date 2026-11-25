using Microsoft.AspNetCore.Identity;

namespace FlowPilot.Infrastructure.Identity;

/// <summary>
/// Rejects a password that contains the user's email or its local part (the bit before <c>@</c>, when it's
/// at least 3 characters), ignoring case. NIST SP 800-63B calls these "context-specific words":
/// the first thing an attacker who knows your email will try.
/// </summary>
public sealed class EmailNotInPasswordValidator(IdentityErrorDescriber describer) : IPasswordValidator<ApplicationUser>
{
    /// <summary>Shorter local parts ("al@…") would reject too many unrelated passwords.</summary>
    public const int MinLocalPartLength = 3;

    private readonly AppIdentityErrorDescriber _describer =
        describer as AppIdentityErrorDescriber ?? new AppIdentityErrorDescriber();

    public Task<IdentityResult> ValidateAsync(UserManager<ApplicationUser> manager, ApplicationUser user, string? password)
    {
        ArgumentNullException.ThrowIfNull(user);

        return Task.FromResult(ContainsEmail(user.Email, password)
            ? IdentityResult.Failed(_describer.PasswordContainsEmail())
            : IdentityResult.Success);
    }

    private static bool ContainsEmail(string? email, string? password)
    {
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrEmpty(password))
        {
            return false;
        }

        email = email.Trim();
        if (password.Contains(email, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var at = email.IndexOf('@', StringComparison.Ordinal);
        var localPart = at > 0 ? email[..at] : email;

        return localPart.Length >= MinLocalPartLength
            && password.Contains(localPart, StringComparison.OrdinalIgnoreCase);
    }
}
