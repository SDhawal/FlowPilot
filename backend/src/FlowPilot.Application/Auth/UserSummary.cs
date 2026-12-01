namespace FlowPilot.Application.Auth;

/// <summary>The public view of an account: exactly what <c>UserResponse</c> returns.</summary>
public sealed record UserSummary(Guid Id, string Email, DateTimeOffset CreatedAt);
