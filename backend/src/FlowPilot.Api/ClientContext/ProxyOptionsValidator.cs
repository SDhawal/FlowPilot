using Microsoft.Extensions.Options;

namespace FlowPilot.Api.ClientContext;

/// <summary>
/// Startup check for <see cref="ProxyOptions"/>: a valid secret everywhere, and outside Development never the
/// committed Development value (anyone can read it in the repo). Messages name the setting, never the value.
/// </summary>
public sealed class ProxyOptionsValidator(IHostEnvironment environment) : IValidateOptions<ProxyOptions>
{
    public ValidateOptionsResult Validate(string? name, ProxyOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (!options.HasValidSecret())
        {
            return ValidateOptionsResult.Fail(
                $"{ProxyOptions.SectionName}:SharedSecret must be base64 of at least {ProxyOptions.MinSecretBytes} random bytes. " +
                "Set it with the Proxy__SharedSecret environment variable.");
        }

        if (!environment.IsDevelopment()
            && string.Equals(options.SharedSecret, ProxyOptions.DevelopmentSharedSecret, StringComparison.Ordinal))
        {
            return ValidateOptionsResult.Fail(
                $"{ProxyOptions.SectionName}:SharedSecret is the public Development value; outside Development it must be a real secret.");
        }

        return ValidateOptionsResult.Success;
    }
}
