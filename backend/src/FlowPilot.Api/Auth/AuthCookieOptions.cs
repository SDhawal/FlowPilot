using Microsoft.Extensions.Options;

namespace FlowPilot.Api.Auth;

/// <summary>The web refresh cookie (<c>AuthCookie</c> config section, docs/features/auth.md §4.1, §4.14).</summary>
public sealed class AuthCookieOptions
{
    public const string SectionName = "AuthCookie";
    public const string HostPrefix = "__Host-";

    public string Name { get; set; } = "__Host-fp_rt";

    /// <summary>Always true outside Development. Development may turn it off only for the plain-HTTP localhost fallback (§6.2).</summary>
    public bool Secure { get; set; } = true;
}

/// <summary>
/// Outside Development the cookie must be <c>__Host-</c> prefixed and <c>Secure</c>: the prefix is what stops a
/// preview subdomain from planting or overwriting our cookie. Development may relax both, together, for localhost.
/// </summary>
public sealed class AuthCookieOptionsValidator(IHostEnvironment environment) : IValidateOptions<AuthCookieOptions>
{
    public ValidateOptionsResult Validate(string? name, AuthCookieOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (string.IsNullOrWhiteSpace(options.Name))
        {
            return ValidateOptionsResult.Fail($"{AuthCookieOptions.SectionName}:Name must not be empty.");
        }

        var hasHostPrefix = options.Name.StartsWith(AuthCookieOptions.HostPrefix, StringComparison.Ordinal);

        if (!environment.IsDevelopment() && (!hasHostPrefix || !options.Secure))
        {
            return ValidateOptionsResult.Fail(
                $"{AuthCookieOptions.SectionName}: outside Development the name must start with {AuthCookieOptions.HostPrefix} and Secure must be true.");
        }

        if (hasHostPrefix && !options.Secure)
        {
            // Browsers silently drop a __Host- cookie without Secure: sign-in would "work" and then never stick.
            return ValidateOptionsResult.Fail(
                $"{AuthCookieOptions.SectionName}: a {AuthCookieOptions.HostPrefix} cookie requires Secure = true.");
        }

        return ValidateOptionsResult.Success;
    }
}
