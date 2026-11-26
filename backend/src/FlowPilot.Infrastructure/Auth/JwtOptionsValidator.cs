using Microsoft.Extensions.Options;

namespace FlowPilot.Infrastructure.Auth;

/// <summary>
/// Startup check for <see cref="JwtOptions"/>. The app refuses to start with a bad value, so a missing
/// secret on Render fails the health check and Render keeps the previous version running.
/// Messages name the setting, never its value.
/// </summary>
public sealed class JwtOptionsValidator : IValidateOptions<JwtOptions>
{
    public const int MinAccessTokenMinutes = 5;
    public const int MaxAccessTokenMinutes = 60;

    public ValidateOptionsResult Validate(string? name, JwtOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = new List<string>();

        if (options.TryDecodeSigningKey() is null)
        {
            failures.Add(
                $"{JwtOptions.SectionName}:SigningKey must be base64 of at least {JwtOptions.MinSigningKeyBytes} random bytes. " +
                "Set it with user-secrets locally or the Jwt__SigningKey environment variable.");
        }

        if (string.IsNullOrWhiteSpace(options.Issuer))
        {
            failures.Add($"{JwtOptions.SectionName}:Issuer must not be empty.");
        }

        if (string.IsNullOrWhiteSpace(options.Audience))
        {
            failures.Add($"{JwtOptions.SectionName}:Audience must not be empty.");
        }

        if (options.AccessTokenMinutes is < MinAccessTokenMinutes or > MaxAccessTokenMinutes)
        {
            failures.Add(
                $"{JwtOptions.SectionName}:AccessTokenMinutes must be between {MinAccessTokenMinutes} and {MaxAccessTokenMinutes}.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
