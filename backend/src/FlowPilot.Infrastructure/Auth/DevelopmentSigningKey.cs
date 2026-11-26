using System.Security.Cryptography;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace FlowPilot.Infrastructure.Auth;

/// <summary>
/// <b>Development only:</b> an empty <c>Jwt:SigningKey</c> is replaced by a random key for this process,
/// so the app runs locally without any setup. Tokens stop working on restart, which is harmless locally
/// (the client just refreshes or signs in again). Every other environment must configure a real key,
/// or <see cref="JwtOptionsValidator"/> stops startup.
/// </summary>
public sealed partial class DevelopmentSigningKey(IHostEnvironment environment, ILogger<DevelopmentSigningKey> logger)
    : IPostConfigureOptions<JwtOptions>
{
    // One key per process even if the options are built more than once (e.g. IOptionsSnapshot per request):
    // a new key each time would invalidate tokens mid-session.
    private readonly Lazy<string> _key = new(() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(JwtOptions.MinSigningKeyBytes)));

    public void PostConfigure(string? name, JwtOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (!environment.IsDevelopment() || !string.IsNullOrWhiteSpace(options.SigningKey))
        {
            return;
        }

        options.SigningKey = _key.Value;
        LogEphemeralKey(logger);
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Jwt:SigningKey is not set; using a random key for this process. Access tokens won't survive a restart.")]
    private static partial void LogEphemeralKey(ILogger logger);
}
