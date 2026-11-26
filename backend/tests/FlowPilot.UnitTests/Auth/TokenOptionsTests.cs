using FlowPilot.Application.Auth;
using FlowPilot.Infrastructure.Auth;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlowPilot.UnitTests.Auth;

public sealed class JwtOptionsValidatorTests
{
    private static readonly string Key32 = Convert.ToBase64String(new byte[32]);
    private readonly JwtOptionsValidator _validator = new();

    private static JwtOptions Valid() => new()
    {
        Issuer = "flowpilot-api",
        Audience = "flowpilot-app",
        AccessTokenMinutes = 15,
        SigningKey = Key32,
    };

    [Fact]
    public void Accepts_valid_options()
    {
        _validator.Validate(null, Valid()).Succeeded.ShouldBeTrue();
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-base64!!")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA==")] // 31 bytes
    public void Rejects_a_bad_signing_key_without_echoing_it(string key)
    {
        var options = Valid();
        options.SigningKey = key;

        var result = _validator.Validate(null, options);

        result.Failed.ShouldBeTrue();
        result.FailureMessage.ShouldContain("Jwt:SigningKey");
        if (key.Length > 0)
        {
            result.FailureMessage.ShouldNotContain(key);
        }
    }

    [Theory]
    [InlineData(4, false)]
    [InlineData(5, true)]
    [InlineData(60, true)]
    [InlineData(61, false)]
    public void Access_token_minutes_must_be_5_to_60(int minutes, bool valid)
    {
        var options = Valid();
        options.AccessTokenMinutes = minutes;

        _validator.Validate(null, options).Succeeded.ShouldBe(valid);
    }

    [Fact]
    public void Blank_issuer_and_audience_are_both_reported()
    {
        var options = Valid();
        options.Issuer = " ";
        options.Audience = "";

        var result = _validator.Validate(null, options);

        result.Failed.ShouldBeTrue();
        result.FailureMessage.ShouldContain("Jwt:Issuer");
        result.FailureMessage.ShouldContain("Jwt:Audience");
    }
}

public sealed class RefreshTokenOptionsValidatorTests
{
    private readonly RefreshTokenOptionsValidator _validator = new();

    [Fact]
    public void Defaults_are_valid()
    {
        _validator.Validate(null, new RefreshTokenOptions()).Succeeded.ShouldBeTrue();
    }

    [Theory]
    [InlineData(nameof(RefreshTokenOptions.AbsoluteDays), 13)] // below IdleDays (14)
    [InlineData(nameof(RefreshTokenOptions.AbsoluteDays), 366)]
    [InlineData(nameof(RefreshTokenOptions.IdleDays), 0)]
    [InlineData(nameof(RefreshTokenOptions.ReuseGraceSeconds), 121)]
    [InlineData(nameof(RefreshTokenOptions.ReuseGraceSeconds), -1)]
    [InlineData(nameof(RefreshTokenOptions.CleanupIntervalHours), -1)]
    [InlineData(nameof(RefreshTokenOptions.CleanupIntervalHours), 169)]
    public void Rejects_out_of_range_values_naming_the_setting(string setting, int value)
    {
        var options = new RefreshTokenOptions();
        typeof(RefreshTokenOptions).GetProperty(setting)!.SetValue(options, value);

        var result = _validator.Validate(null, options);

        result.Failed.ShouldBeTrue();
        result.FailureMessage.ShouldContain($"RefreshTokens:{setting}");
    }

    [Fact]
    public void Cleanup_interval_zero_turns_the_sweep_off_and_is_valid()
    {
        _validator.Validate(null, new RefreshTokenOptions { CleanupIntervalHours = 0 }).Succeeded.ShouldBeTrue();
    }
}

public sealed class DevelopmentSigningKeyTests
{
    [Fact]
    public void Development_with_no_key_gets_one_stable_random_key()
    {
        var postConfigure = Create(Environments.Development);
        var first = new JwtOptions();
        var second = new JwtOptions();

        postConfigure.PostConfigure(null, first);
        postConfigure.PostConfigure(null, second);

        first.TryDecodeSigningKey().ShouldNotBeNull().Length.ShouldBe(32);
        second.SigningKey.ShouldBe(first.SigningKey); // same key for the whole process
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Testing")]
    [InlineData("Staging")]
    public void Other_environments_are_never_given_a_key(string environment)
    {
        var options = new JwtOptions();

        Create(environment).PostConfigure(null, options);

        options.SigningKey.ShouldBeEmpty(); // so the validator stops startup
    }

    [Fact]
    public void A_configured_key_is_kept_in_development()
    {
        var options = new JwtOptions { SigningKey = "configured" };

        Create(Environments.Development).PostConfigure(null, options);

        options.SigningKey.ShouldBe("configured");
    }

    private static DevelopmentSigningKey Create(string environment) =>
        new(new FakeHostEnvironment(environment), NullLogger<DevelopmentSigningKey>.Instance);

    private sealed class FakeHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;

        public string ApplicationName { get; set; } = "FlowPilot.Tests";

        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
