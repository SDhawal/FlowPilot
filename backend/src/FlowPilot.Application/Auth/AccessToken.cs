namespace FlowPilot.Application.Auth;

/// <summary>A signed access token and when it stops working.</summary>
/// <param name="Value">The compact JWT. A credential: never log it.</param>
/// <param name="ExpiresAt">Server-clock expiry (<c>expiresAt</c>, informational).</param>
/// <param name="ExpiresInSeconds">Lifetime in seconds (<c>expiresIn</c>), so the client can use its own clock.</param>
public sealed record AccessToken(string Value, DateTimeOffset ExpiresAt, int ExpiresInSeconds)
{
    public override string ToString() => $"AccessToken {{ ExpiresAt = {ExpiresAt:O} }}";
}
