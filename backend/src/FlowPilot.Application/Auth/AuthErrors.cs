using FlowPilot.Application.Common;

namespace FlowPilot.Application.Auth;

/// <summary>The auth failures the API can return, with the exact wording of the spec (docs/features/auth.md §4).</summary>
public static class AuthErrors
{
    public const string EmailField = "email";
    public const string PasswordField = "password";

    /// <summary>409 on register, including a racing insert.</summary>
    public static Error EmailAlreadyRegistered { get; } = Error.Conflict(
        "Email already registered",
        "An account with this email already exists. Sign in instead.",
        new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            [EmailField] = ["An account with this email already exists."],
        });

    /// <summary>401 on login. Identical for an unknown email, a wrong password and a locked account.</summary>
    public static Error InvalidCredentials { get; } =
        Error.Unauthorized("Email or password is incorrect", "Email or password is incorrect.");

    /// <summary>403 when a web-mode request fails the CSRF checks, or claims to be web without the proxy (§4.11).</summary>
    public static Error RequestRejected { get; } =
        Error.Forbidden("Request rejected", "This request failed a browser security check.");

    /// <summary>401 on refresh. Identical for every cause (unknown, expired, revoked, reused, stamp changed).</summary>
    public static Error SessionExpired { get; } =
        Error.Unauthorized("Session expired", "Your session has expired. Sign in again.");
}
