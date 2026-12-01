namespace FlowPilot.Application.Auth.Login;

/// <summary>Sign in.</summary>
/// <param name="Email">Already trimmed.</param>
/// <param name="Password">Never trimmed.</param>
/// <param name="PreviousRefreshToken">
/// Web only: the refresh cookie this browser already holds, if any. Its session is replaced by the new one.
/// </param>
public sealed record LoginCommand(string Email, string Password, string? PreviousRefreshToken = null)
{
    public override string ToString() => "LoginCommand { … }"; // never credentials in a log
}
