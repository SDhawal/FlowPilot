using System.Net;

namespace FlowPilot.Api.ClientContext;

/// <summary>
/// Who is calling, as far as the API can trust it. Set once per request by <see cref="ClientContextMiddleware"/>.
/// Rate limiting, the transport mode and the CSRF check read this, never the raw headers.
/// </summary>
public interface IClientContextFeature
{
    /// <summary>The caller's IP: the proxy's verified header for web, the connection IP otherwise. May be <c>null</c>.</summary>
    IPAddress? ClientIp { get; }

    /// <summary><c>true</c> only when the request carried the correct proxy secret (web mode).</summary>
    bool IsWebProxy { get; }

    /// <summary>The proxy's own origin (for the CSRF check). Always <c>null</c> unless <see cref="IsWebProxy"/>.</summary>
    string? ProxyOrigin { get; }
}

internal sealed record ClientContextFeature(IPAddress? ClientIp, bool IsWebProxy, string? ProxyOrigin) : IClientContextFeature;

public static class ClientContextHttpContextExtensions
{
    /// <summary>The request's client context. Throws if the middleware didn't run: a wiring bug, never a user error.</summary>
    public static IClientContextFeature GetClientContext(this HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        return context.Features.Get<IClientContextFeature>()
            ?? throw new InvalidOperationException("ClientContextMiddleware didn't run for this request.");
    }
}
