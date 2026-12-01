using FlowPilot.Application.Auth;

namespace FlowPilot.Api.Endpoints.Auth;

/// <summary>Create an account (docs/features/auth.md §4.2–4.3).</summary>
public sealed record RegisterRequest(string Email, string Password)
{
    public override string ToString() => "RegisterRequest { … }"; // never the password in a log
}

/// <summary>Sign in (docs/features/auth.md §4.4).</summary>
public sealed record LoginRequest(string Email, string Password)
{
    public override string ToString() => "LoginRequest { … }"; // never the password in a log
}

/// <summary>
/// Refresh or sign out (docs/features/auth.md §4.5–4.6). Native clients send the token here; web clients send an
/// empty body (or <c>{}</c>) and the token travels in the cookie. A body token is ignored in web mode.
/// </summary>
public sealed record RefreshTokenRequest(string? RefreshToken)
{
    public override string ToString() => "RefreshTokenRequest { … }"; // never the token in a log
}

/// <summary>The public view of an account. Exactly three properties.</summary>
public sealed record UserResponse(Guid Id, string Email, DateTimeOffset CreatedAt)
{
    public static UserResponse From(UserSummary user)
    {
        ArgumentNullException.ThrowIfNull(user);
        return new UserResponse(user.Id, user.Email, user.CreatedAt);
    }
}

/// <summary>
/// A signed-in session. <see cref="RefreshToken"/> is set only for native clients; on the web it's <c>null</c> and
/// the token is in the httpOnly cookie instead. <see cref="ExpiresIn"/> lets the client use its own clock.
/// </summary>
public sealed record AuthResponse(
    string AccessToken,
    string TokenType,
    int ExpiresIn,
    DateTimeOffset ExpiresAt,
    string? RefreshToken,
    DateTimeOffset RefreshTokenExpiresAt,
    UserResponse User)
{
    public static AuthResponse From(IssuedSession session, string? refreshTokenForBody)
    {
        ArgumentNullException.ThrowIfNull(session);
        return new AuthResponse(
            session.AccessToken.Value,
            "Bearer",
            session.AccessToken.ExpiresInSeconds,
            session.AccessToken.ExpiresAt,
            refreshTokenForBody,
            session.RefreshTokenExpiresAt,
            UserResponse.From(session.User));
    }

    public override string ToString() => $"AuthResponse {{ UserId = {User.Id} }}"; // never the tokens
}
