using FlowPilot.Application.Auth;
using FlowPilot.Application.Common;
using FlowPilot.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace FlowPilot.Infrastructure.Identity;

/// <summary><see cref="IIdentityService"/> on top of ASP.NET Core Identity's <see cref="UserManager{TUser}"/>.</summary>
/// <remarks>
/// <see cref="UserManager{TUser}"/> methods take no <see cref="CancellationToken"/>, so cancellation is
/// checked before each call. A started database write is allowed to finish.
/// </remarks>
public sealed partial class IdentityService(
    UserManager<ApplicationUser> userManager,
    AppDbContext db,
    DummyPasswordHash dummyHash,
    TimeProvider timeProvider,
    ILogger<IdentityService> logger) : IIdentityService
{
    private const string EmailIndex = "EmailIndex";
    private const string UserNameIndex = "UserNameIndex";

    public async Task<Result<AuthUser>> CreateUserAsync(string email, string password, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(email);
        ArgumentNullException.ThrowIfNull(password);
        cancellationToken.ThrowIfCancellationRequested();

        email = email.Trim();
        var user = new ApplicationUser
        {
            Id = Guid.CreateVersion7(),
            UserName = email,
            Email = email,
            CreatedAt = timeProvider.GetUtcNow(),
        };

        IdentityResult result;
        try
        {
            result = await userManager.CreateAsync(user, password);
        }
        catch (DbUpdateException ex) when (IsDuplicateAccount(ex))
        {
            // Two registrations for the same email raced: both passed Identity's "is it taken?" check,
            // and the unique index stopped the second one. Same answer as the normal duplicate case.
            return AuthErrors.EmailAlreadyRegistered;
        }

        return result.Succeeded
            ? ToAuthUser(user)
            : IdentityErrorMapper.ToError(result.Errors);
    }

    public async Task<IReadOnlyList<string>> ValidatePasswordAsync(string email, string password, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(password);
        cancellationToken.ThrowIfCancellationRequested();

        // The same validators CreateAsync runs, against a throwaway user that only carries the email.
        var candidate = new ApplicationUser { UserName = email.Trim(), Email = email.Trim() };
        var messages = new List<string>();
        foreach (var validator in userManager.PasswordValidators)
        {
            var result = await validator.ValidateAsync(userManager, candidate, password);
            messages.AddRange(result.Errors.Select(e => e.Description));
        }

        return messages.Distinct(StringComparer.Ordinal).ToList();
    }

    public async Task<AuthUser?> VerifyCredentialsAsync(string email, string password, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(email);
        ArgumentNullException.ThrowIfNull(password);
        cancellationToken.ThrowIfCancellationRequested();

        var user = await userManager.FindByEmailAsync(email.Trim());
        if (user is null || await userManager.IsLockedOutAsync(user))
        {
            // Spend a hash anyway, so an unknown email or a locked account looks like a wrong password.
            dummyHash.Verify(password);
            return null;
        }

        // CheckPasswordAsync also upgrades the stored hash when Identity reports SuccessRehashNeeded.
        if (!await userManager.CheckPasswordAsync(user, password))
        {
            await userManager.AccessFailedAsync(user); // locks the account after MaxFailedAccessAttempts
            if (await userManager.IsLockedOutAsync(user))
            {
                // Logged once, when the lock starts: locked accounts are turned away above without reaching here.
                // Visible to us, never to the caller (they get the same 401 as any wrong password).
                LogUserLockedOut(logger, user.Id);
            }

            return null;
        }

        if (user.AccessFailedCount > 0)
        {
            await userManager.ResetAccessFailedCountAsync(user);
        }

        return ToAuthUser(user);
    }

    public Task<UserSummary?> FindByIdAsync(Guid userId, CancellationToken cancellationToken) =>
        db.Users
            .AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new UserSummary(u.Id, u.Email!, u.CreatedAt))
            .SingleOrDefaultAsync(cancellationToken);

    public async Task<bool> RotateSecurityStampAsync(Guid userId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var user = await userManager.FindByIdAsync(userId.ToString());
        if (user is null)
        {
            return false;
        }

        var result = await userManager.UpdateSecurityStampAsync(user);
        if (!result.Succeeded)
        {
            // Only a concurrency failure gets here: a bug or an outage, never the user's fault.
            throw new InvalidOperationException(
                "Couldn't rotate the security stamp: " + string.Join(", ", result.Errors.Select(e => e.Code)));
        }

        return true;
    }

    private static AuthUser ToAuthUser(ApplicationUser user) =>
        new(
            new UserSummary(user.Id, user.Email!, user.CreatedAt),
            user.SecurityStamp ?? throw new InvalidOperationException("Identity didn't set a security stamp."));

    [LoggerMessage(EventName = "UserLockedOut", Level = LogLevel.Warning,
        Message = "User {UserId} locked out after too many failed sign-ins")]
    private static partial void LogUserLockedOut(ILogger logger, Guid userId);

    private static bool IsDuplicateAccount(DbUpdateException ex) =>
        ex.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation,
            ConstraintName: EmailIndex or UserNameIndex,
        };
}
