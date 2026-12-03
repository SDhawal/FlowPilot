using System.Net;
using Microsoft.AspNetCore.Http.HttpResults;

namespace FlowPilot.Api.Diagnostics;

/// <summary>
/// <b>TEMPORARY</b> (remove in the client-IP fix PR). Shows a signed-in caller the forwarding headers <em>their own</em>
/// request arrived with, so we can see what Render and Cloudflare actually add (docs/features/auth.md §4.10,
/// "Production finding"). Render's documentation doesn't say, and production check 3 showed the right-most
/// <c>X-Forwarded-For</c> entry isn't the client.
/// </summary>
/// <remarks>
/// Safe enough to deploy briefly: it requires a valid session, returns only the caller's own request data (plus the
/// addresses of the hops in front of us), is hidden from OpenAPI, and logs nothing.
/// </remarks>
public static class ForwardingDiagnostics
{
    private const string ItemKey = "FlowPilot.RawForwarding";

    /// <summary>The headers we want to see, exactly as named on the wire.</summary>
    private static readonly string[] HeaderNames =
        ["X-Forwarded-For", "X-Forwarded-Proto", "X-Forwarded-Host", "CF-Connecting-IP", "True-Client-IP", "X-Real-IP", "Forwarded"];

    /// <summary>
    /// Must run <b>first</b>, before <c>UseForwardedHeaders</c>: that middleware consumes the right-most
    /// <c>X-Forwarded-For</c> entry and rewrites the header, so anything later would see processed values.
    /// </summary>
    public static IApplicationBuilder UseRawForwardingCapture(this IApplicationBuilder app) =>
        app.Use((context, next) =>
        {
            context.Items[ItemKey] = new RawForwarding(
                context.Connection.RemoteIpAddress?.ToString(),
                HeaderNames.ToDictionary(
                    name => name,
                    name => context.Request.Headers.TryGetValue(name, out var values) ? values.ToArray() : null,
                    StringComparer.Ordinal));
            return next(context);
        });

    /// <summary>Maps <c>GET /debug/forwarding</c> on the authenticated <c>/api</c> group.</summary>
    public static RouteGroupBuilder MapForwardingDiagnostics(this RouteGroupBuilder api)
    {
        api.MapGet("/debug/forwarding", GetForwarding)
            .WithName("DebugForwarding")
            .ExcludeFromDescription(); // not part of the API contract; the mobile client never sees it

        return api;
    }

    private static Ok<ForwardingReport> GetForwarding(HttpContext context)
    {
        var raw = context.Items[ItemKey] as RawForwarding;
        var xff = raw?.Headers.GetValueOrDefault("X-Forwarded-For");
        var xffEntries = xff?
            .SelectMany(v => (v ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .ToArray() ?? [];

        context.Response.Headers.CacheControl = "no-store";
        return TypedResults.Ok(new ForwardingReport(
            ConnectionIpBeforeForwarding: raw?.ConnectionIp,
            ConnectionIpAfterForwarding: context.Connection.RemoteIpAddress?.ToString(),
            RateLimitClientIp: ClientContext.ClientContextHttpContextExtensions.GetClientContext(context).ClientIp?.ToString(),
            XForwardedForEntries: xffEntries,
            RawHeaders: raw?.Headers ?? new Dictionary<string, string?[]?>()));
    }

    private sealed record RawForwarding(string? ConnectionIp, Dictionary<string, string?[]?> Headers);

    /// <summary>What the caller's request looked like on arrival, and what the API made of it.</summary>
    /// <param name="XForwardedForEntries">Left to right, as received; the right-most was added by the last hop.</param>
    public sealed record ForwardingReport(
        string? ConnectionIpBeforeForwarding,
        string? ConnectionIpAfterForwarding,
        string? RateLimitClientIp,
        string[] XForwardedForEntries,
        IReadOnlyDictionary<string, string?[]?> RawHeaders);
}
