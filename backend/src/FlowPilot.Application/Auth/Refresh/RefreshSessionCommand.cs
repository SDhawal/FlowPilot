namespace FlowPilot.Application.Auth.Refresh;

/// <summary>Exchange a refresh token for a new pair.</summary>
/// <param name="RefreshToken">From the cookie (web) or the body (native). May be missing.</param>
/// <param name="FromBody">
/// Native mode: the token came in the JSON body, so a missing or over-long one is a 400 (a client bug).
/// Web mode: a missing cookie just means "not signed in", a 401.
/// </param>
public sealed record RefreshSessionCommand(string? RefreshToken, bool FromBody)
{
    public override string ToString() => $"RefreshSessionCommand {{ FromBody = {FromBody} }}"; // never the token
}
