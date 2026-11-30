using FlowPilot.Application.Auth;

namespace FlowPilot.Api.Endpoints.Auth;

/// <summary>The public view of an account (docs/features/auth.md §4.2). Exactly three properties.</summary>
public sealed record UserResponse(Guid Id, string Email, DateTimeOffset CreatedAt)
{
    public static UserResponse From(UserSummary user)
    {
        ArgumentNullException.ThrowIfNull(user);
        return new UserResponse(user.Id, user.Email, user.CreatedAt);
    }
}
