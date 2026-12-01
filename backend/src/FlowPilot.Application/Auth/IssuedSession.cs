namespace FlowPilot.Application.Auth;

/// <summary>What a successful register, login or refresh hands back: both tokens and the account.</summary>
/// <param name="RefreshToken">The raw refresh token. The Api puts it in the cookie (web) or the body (native). Never logged.</param>
public sealed record IssuedSession(
    AccessToken AccessToken,
    string RefreshToken,
    DateTimeOffset RefreshTokenExpiresAt,
    UserSummary User)
{
    public override string ToString() => $"IssuedSession {{ UserId = {User.Id} }}";
}
