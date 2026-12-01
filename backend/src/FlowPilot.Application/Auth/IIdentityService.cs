using FlowPilot.Application.Common;

namespace FlowPilot.Application.Auth;

/// <summary>
/// Account operations. Implemented in Infrastructure on top of ASP.NET Core Identity's
/// <c>UserManager</c>, so Application never references Identity.
/// </summary>
public interface IIdentityService
{
    /// <summary>
    /// Creates an account. Fails with <see cref="ErrorKind.Validation"/> when the password breaks the
    /// policy, or <see cref="ErrorKind.Conflict"/> when the email is taken (including a racing insert).
    /// </summary>
    Task<Result<AuthUser>> CreateUserAsync(string email, string password, CancellationToken cancellationToken);

    /// <summary>
    /// Runs the password policy (length, unique characters, not containing the email) without creating anything,
    /// so registration can report every failed rule for both fields at once. Returns the failed rules' messages.
    /// </summary>
    Task<IReadOnlyList<string>> ValidatePasswordAsync(string email, string password, CancellationToken cancellationToken);

    /// <summary>
    /// Checks a password and applies lockout. Returns <c>null</c> for an unknown email, a wrong password
    /// or a locked account alike, and takes about the same time in each case, so callers can't tell them apart.
    /// </summary>
    Task<AuthUser?> VerifyCredentialsAsync(string email, string password, CancellationToken cancellationToken);

    /// <summary>The account's public summary, or <c>null</c> if it no longer exists.</summary>
    Task<UserSummary?> FindByIdAsync(Guid userId, CancellationToken cancellationToken);

    /// <summary>
    /// Replaces the security stamp, which makes every access token and refresh family of the user invalid.
    /// Returns <c>false</c> if the account no longer exists.
    /// </summary>
    Task<bool> RotateSecurityStampAsync(Guid userId, CancellationToken cancellationToken);
}
