namespace FlowPilot.Application.Auth.Register;

/// <summary>Create an account. <see cref="Email"/> arrives already trimmed; the password is never trimmed.</summary>
public sealed record RegisterCommand(string Email, string Password)
{
    public override string ToString() => "RegisterCommand { … }"; // never the password (or the email) in a log
}
