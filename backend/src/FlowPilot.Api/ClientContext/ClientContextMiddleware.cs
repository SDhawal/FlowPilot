using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace FlowPilot.Api.ClientContext;

/// <summary>
/// Decides, once per request, whether it came through our web proxy (docs/features/auth.md §4.10), and records
/// the result in <see cref="IClientContextFeature"/>. Only a request carrying the correct shared secret may
/// choose its client IP; for anyone else the proxy headers are dropped, so calling Render directly with a
/// made-up IP header can't buy a fresh rate-limit bucket.
/// </summary>
public sealed partial class ClientContextMiddleware
{
    public const string SecretHeader = "X-FlowPilot-Proxy-Secret";
    public const string ClientIpHeader = "X-FlowPilot-Client-IP";
    public const string ProxyOriginHeader = "X-FlowPilot-Proxy-Origin";

    private readonly RequestDelegate _next;
    private readonly ILogger<ClientContextMiddleware> _logger;

    // SHA-256 of the configured secret. Read on the first request, not here: the build-time OpenAPI run builds
    // this middleware without any secret and would fail validation. Real runs validated it at startup already.
    private readonly Lazy<byte[]> _expectedSecretHash;

    public ClientContextMiddleware(RequestDelegate next, IOptions<ProxyOptions> options, ILogger<ClientContextMiddleware> logger)
    {
        ArgumentNullException.ThrowIfNull(options);

        _next = next;
        _logger = logger;
        _expectedSecretHash = new Lazy<byte[]>(() => Hash(options.Value.SharedSecret));
    }

    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var headers = context.Request.Headers;

        // Taken out of the request straight away, so no later logging or code can see it.
        var presentedSecret = headers[SecretHeader];
        headers.Remove(SecretHeader);

        var clientIpValue = headers[ClientIpHeader];
        var proxyOriginValue = headers[ProxyOriginHeader];
        // Removed in every case: downstream code must read the feature, never these raw headers.
        headers.Remove(ClientIpHeader);
        headers.Remove(ProxyOriginHeader);

        IClientContextFeature feature;
        if (IsTrustedProxy(presentedSecret))
        {
            var clientIp = ParseSingleAddress(clientIpValue);
            if (clientIp is null)
            {
                LogProxyClientIpMissing(_logger);
            }

            feature = new ClientContextFeature(clientIp, IsWebProxy: true, SingleValue(proxyOriginValue));
        }
        else
        {
            if (!StringValues.IsNullOrEmpty(presentedSecret))
            {
                // An attacker, or a rotation done on one side only. Either is worth seeing; no values logged.
                LogProxySecretMismatch(_logger);
            }

            // Render's right-most X-Forwarded-For, already applied by UseForwardedHeaders (ForwardLimit = 1).
            feature = new ClientContextFeature(context.Connection.RemoteIpAddress, IsWebProxy: false, ProxyOrigin: null);
        }

        context.Features.Set(feature);
        return _next(context);
    }

    private bool IsTrustedProxy(StringValues presented)
    {
        if (presented.Count != 1 || string.IsNullOrEmpty(presented[0]))
        {
            return false;
        }

        // Hash first so both sides are 32 bytes: FixedTimeEquals is then constant-time whatever was sent,
        // and timing can't reveal how much of the secret matched (or its length).
        return CryptographicOperations.FixedTimeEquals(Hash(presented[0]!), _expectedSecretHash.Value);
    }

    private static byte[] Hash(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));

    private static string? SingleValue(StringValues values) =>
        values.Count == 1 && !string.IsNullOrWhiteSpace(values[0]) ? values[0]!.Trim() : null;

    /// <summary>
    /// One plain IPv4 or IPv6 address. Lists ("a, b"), ports and loose forms that <see cref="IPAddress.TryParse(string?, out IPAddress?)"/>
    /// accepts (like "1" for 0.0.0.1) are rejected. IPv4-mapped IPv6 becomes plain IPv4, so one client is one key.
    /// </summary>
    private static IPAddress? ParseSingleAddress(StringValues values)
    {
        var value = SingleValue(values);
        if (value is null || !IPAddress.TryParse(value, out var address))
        {
            return null;
        }

        if (address.AddressFamily == AddressFamily.InterNetwork && value.Count(c => c == '.') != 3)
        {
            return null;
        }

        return address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
    }

    [LoggerMessage(EventName = "ProxySecretMismatch", Level = LogLevel.Warning,
        Message = "A request carried a wrong proxy secret; treated as a direct request.")]
    private static partial void LogProxySecretMismatch(ILogger logger);

    [LoggerMessage(EventName = "ProxyClientIpMissing", Level = LogLevel.Warning,
        Message = "A proxied request had a missing or malformed client IP header; using the shared fallback bucket.")]
    private static partial void LogProxyClientIpMissing(ILogger logger);
}
