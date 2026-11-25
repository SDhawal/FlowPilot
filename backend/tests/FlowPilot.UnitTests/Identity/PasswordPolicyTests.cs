using FlowPilot.Infrastructure.Identity;
using FlowPilot.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace FlowPilot.UnitTests.Identity;

/// <summary>
/// Runs Identity's real password validators as registered by <see cref="IdentitySetup"/>, so the tests check
/// the policy we ship, not a copy of it. Nothing here opens a database connection.
/// </summary>
public sealed class PasswordPolicyTests : IDisposable
{
    private const string Email = "ada.lovelace@example.com";

    private readonly ServiceProvider _provider;
    private readonly IServiceScope _scope;
    private readonly UserManager<ApplicationUser> _userManager;

    public PasswordPolicyTests()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        // A connection string is needed to build the context, but no test here runs a query.
        services.AddDbContext<AppDbContext>(o => o.UseNpgsql("Host=unused.invalid;Database=unused"));
        services.AddIdentityStore();

        _provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        _scope = _provider.CreateScope();
        _userManager = _scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
    }

    [Fact]
    public void Options_match_the_spec()
    {
        var options = _provider.GetRequiredService<IOptions<IdentityOptions>>().Value;

        options.Password.RequiredLength.ShouldBe(12);
        options.Password.RequiredUniqueChars.ShouldBe(4);
        options.Password.RequireDigit.ShouldBeFalse();
        options.Password.RequireLowercase.ShouldBeFalse();
        options.Password.RequireUppercase.ShouldBeFalse();
        options.Password.RequireNonAlphanumeric.ShouldBeFalse();
        options.User.RequireUniqueEmail.ShouldBeTrue();
        options.User.AllowedUserNameCharacters.ShouldBeEmpty();
        options.Lockout.AllowedForNewUsers.ShouldBeTrue();
        options.Lockout.MaxFailedAccessAttempts.ShouldBe(10);
        options.Lockout.DefaultLockoutTimeSpan.ShouldBe(TimeSpan.FromMinutes(15));
        options.SignIn.RequireConfirmedEmail.ShouldBeFalse();
    }

    [Fact]
    public void Our_error_describer_is_the_one_registered()
    {
        _userManager.ErrorDescriber.ShouldBeOfType<AppIdentityErrorDescriber>();
    }

    [Theory]
    [InlineData("correct horse")] // 13 chars, spaces allowed, no digit/symbol needed
    [InlineData("twelve chars")] // exactly 12
    [InlineData("ünïcödé-pässwörd")]
    public async Task Accepts_long_passwords_without_composition_rules(string password)
    {
        var errors = await ValidateAsync(password);

        errors.ShouldBeEmpty();
    }

    [Fact]
    public async Task Rejects_a_password_shorter_than_12()
    {
        var errors = await ValidateAsync("eleven char");

        errors.ShouldBe(["Password must be at least 12 characters."]);
    }

    [Theory]
    [InlineData("aaaaaaaaaaaa")]
    [InlineData("abababababab")]
    [InlineData("abcabcabcabc")]
    public async Task Rejects_fewer_than_4_unique_characters(string password)
    {
        var errors = await ValidateAsync(password);

        errors.ShouldBe(["Password must use at least 4 different characters."]);
    }

    [Fact]
    public async Task Reports_every_failed_rule_at_once()
    {
        // Short, only 3 different characters, and contains the local part "abc".
        var errors = await ValidateAsync("aabc", email: "abc@example.com");

        errors.ShouldBe(
            [
                "Password must be at least 12 characters.",
                "Password must use at least 4 different characters.",
                "Password must not contain your email address.",
            ],
            ignoreOrder: true);
    }

    private async Task<string[]> ValidateAsync(string password, string email = Email)
    {
        var user = new ApplicationUser { UserName = email, Email = email };
        var errors = new List<string>();
        foreach (var validator in _userManager.PasswordValidators)
        {
            var result = await validator.ValidateAsync(_userManager, user, password);
            errors.AddRange(result.Errors.Select(e => e.Description));
        }

        return [.. errors];
    }

    public void Dispose()
    {
        _scope.Dispose();
        _provider.Dispose();
    }
}
