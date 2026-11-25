using FlowPilot.Application.Auth;
using FlowPilot.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace FlowPilot.Infrastructure.Identity;

/// <summary>Registers ASP.NET Core Identity with the options in docs/features/auth.md §3.4.</summary>
public static class IdentitySetup
{
    public const int MinPasswordLength = 12;
    public const int MinUniquePasswordChars = 4;
    public const int MaxFailedAccessAttempts = 10;
    public static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(15);

    public static IServiceCollection AddIdentityStore(this IServiceCollection services)
    {
        // AddIdentityCore: UserManager, hasher, validators. No cookies, no sign-in manager, no roles,
        // and no token providers (nothing needs them: UpdateSecurityStampAsync works without one).
        services
            .AddIdentityCore<ApplicationUser>(ConfigureOptions)
            .AddEntityFrameworkStores<AppDbContext>()
            .AddErrorDescriber<AppIdentityErrorDescriber>()
            .AddPasswordValidator<EmailNotInPasswordValidator>();

        services.AddSingleton<DummyPasswordHash>();
        services.AddScoped<IIdentityService, IdentityService>();

        return services;
    }

    private static void ConfigureOptions(IdentityOptions options)
    {
        // Length over composition rules (NIST SP 800-63B): no "needs a digit and a symbol".
        options.Password.RequiredLength = MinPasswordLength;
        options.Password.RequiredUniqueChars = MinUniquePasswordChars;
        options.Password.RequireDigit = false;
        options.Password.RequireLowercase = false;
        options.Password.RequireUppercase = false;
        options.Password.RequireNonAlphanumeric = false;

        options.User.RequireUniqueEmail = true;
        // UserName is the email. Identity's default character set would reject valid addresses;
        // the request validator owns the email format.
        options.User.AllowedUserNameCharacters = string.Empty;

        // A brake on guessing one account's password. Short, so locking a victim out is a small DoS.
        options.Lockout.AllowedForNewUsers = true;
        options.Lockout.MaxFailedAccessAttempts = MaxFailedAccessAttempts;
        options.Lockout.DefaultLockoutTimeSpan = LockoutDuration;

        options.SignIn.RequireConfirmedEmail = false;
    }
}
