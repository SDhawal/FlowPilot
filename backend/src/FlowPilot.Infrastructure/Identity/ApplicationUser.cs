using Microsoft.AspNetCore.Identity;

namespace FlowPilot.Infrastructure.Identity;

/// <summary>
/// The account, as stored by ASP.NET Core Identity (<c>AspNetUsers</c>). Lives in Infrastructure because it
/// depends on Identity; domain entities refer to the owner by <c>Guid UserId</c> only.
/// <c>UserName</c> always equals the (trimmed) email.
/// </summary>
public sealed class ApplicationUser : IdentityUser<Guid>
{
    /// <summary>When the account was created (UTC).</summary>
    public DateTimeOffset CreatedAt { get; set; }
}
