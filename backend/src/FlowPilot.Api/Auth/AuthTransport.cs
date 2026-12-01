using FlowPilot.Api.ClientContext;
using FlowPilot.Application.Auth;
using FlowPilot.Application.Common;
using Microsoft.Extensions.Primitives;

namespace FlowPilot.Api.Auth;

/// <summary>How the refresh token travels for this request (docs/features/auth.md §4.1).</summary>
public enum TransportMode
{
    /// <summary>Through our web proxy: the refresh token lives only in the httpOnly cookie, never in a body.</summary>
    Web,

    /// <summary>iOS/Android, direct to the API: the refresh token travels in JSON bodies; cookies are never read or set.</summary>
    Native,
}

/// <summary>
/// Picks web or native mode from a fact the client can't forge (the verified proxy secret), runs the CSRF checks
/// for web mode, and moves the refresh token in or out accordingly. Used by register, login, refresh, logout
/// and logout-all.
/// </summary>
public sealed partial class AuthTransport(RefreshCookie cookie, ILogger<AuthTransport> logger)
{
    public const string ClientHeader = "X-FlowPilot-Client";
    public const string WebClient = "web";

    /// <summary>
    /// The mode for this request, or <see cref="AuthErrors.RequestRejected"/> (403). Nothing may be issued, rotated
    /// or revoked before this succeeds.
    /// </summary>
    public Result<TransportMode> Resolve(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var client = context.GetClientContext();
        var claimsWeb = IsWebClientHeader(context.Request.Headers[ClientHeader]);

        if (!client.IsWebProxy)
        {
            // Says "web" but didn't come through the proxy: a misconfigured or half-rotated proxy secret.
            // Fail closed rather than hand a browser its refresh token in a readable body.
            return claimsWeb ? Reject(CsrfReason.WebWithoutProxy) : TransportMode.Native;
        }

        // Web mode. SameSite=Strict blocks other sites; these checks block same-site pages (previews) too.
        if (!claimsWeb)
        {
            // A custom header can't come from an HTML form, and a cross-origin fetch with it needs a preflight,
            // which the proxy refuses.
            return Reject(CsrfReason.MissingClientHeader);
        }

        if (client.ProxyOrigin is null)
        {
            return Reject(CsrfReason.MissingProxyOrigin);
        }

        var origin = context.Request.Headers.Origin;
        if (origin.Count != 1 || string.IsNullOrEmpty(origin[0]))
        {
            return Reject(CsrfReason.MissingOrigin);
        }

        // Defence in depth: the proxy already checks Origin, but the API doesn't rely on that alone.
        return string.Equals(origin[0], client.ProxyOrigin, StringComparison.OrdinalIgnoreCase)
            ? TransportMode.Web
            : Reject(CsrfReason.OriginMismatch);
    }

    /// <summary>The presented refresh token: from the cookie in web mode (a body value is ignored), from the body in native mode (cookies are never read).</summary>
    public string? ReadRefreshToken(HttpContext context, TransportMode mode, string? bodyToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        return mode == TransportMode.Web ? cookie.Read(context.Request) : bodyToken;
    }

    /// <summary>
    /// Hands a new refresh token to the client. Web: sets the cookie and returns <c>null</c> for the body.
    /// Native: returns the token for the body and sets no cookie.
    /// </summary>
    public string? DeliverRefreshToken(HttpContext context, TransportMode mode, string token, DateTimeOffset expiresAt)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (mode == TransportMode.Native)
        {
            return token;
        }

        cookie.Write(context.Response, token, expiresAt);
        return null;
    }

    /// <summary>Removes the client's refresh token where we can: the cookie in web mode. Native clients delete their own copy.</summary>
    public void ClearRefreshToken(HttpContext context, TransportMode mode)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (mode == TransportMode.Web)
        {
            cookie.Clear(context.Response);
        }
    }

    private static bool IsWebClientHeader(StringValues values) =>
        values.Count == 1 && string.Equals(values[0], WebClient, StringComparison.Ordinal);

    private Error Reject(CsrfReason reason)
    {
        LogCsrfCheckFailed(logger, reason);
        return AuthErrors.RequestRejected;
    }

    [LoggerMessage(EventName = "CsrfCheckFailed", Level = LogLevel.Information, Message = "Auth request rejected: {Reason}")]
    private static partial void LogCsrfCheckFailed(ILogger logger, CsrfReason reason);

    private enum CsrfReason
    {
        WebWithoutProxy,
        MissingClientHeader,
        MissingProxyOrigin,
        MissingOrigin,
        OriginMismatch,
    }
}
