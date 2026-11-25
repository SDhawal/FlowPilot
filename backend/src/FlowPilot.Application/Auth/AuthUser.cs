namespace FlowPilot.Application.Auth;

/// <summary>
/// An account as the sign-in flows need it: the public summary plus the current security stamp,
/// whose hash goes into the access token (<c>sst</c>) and the refresh family (<c>StampHash</c>).
/// </summary>
/// <remarks>Internal to the server. Never serialize it into a response or a log.</remarks>
public sealed record AuthUser(UserSummary User, string SecurityStamp)
{
    // Keep the stamp out of ToString(), so it can't reach a log by accident.
    public override string ToString() => $"AuthUser {{ Id = {User.Id} }}";
}
