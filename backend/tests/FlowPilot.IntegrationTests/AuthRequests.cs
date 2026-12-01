using System.Net.Http.Json;
using System.Text.Json;
using FlowPilot.Api.Auth;
using FlowPilot.Api.ClientContext;
using Microsoft.AspNetCore.Mvc.Testing;

namespace FlowPilot.IntegrationTests;

/// <summary>
/// Builds auth requests the way real clients send them (docs/features/auth.md §8.3):
/// <see cref="Native"/> = an iOS/Android app calling Render directly; <see cref="Web"/> = a browser call
/// that came through our Pages proxy (proxy secret, client IP, proxy origin, Origin, X-FlowPilot-Client).
/// </summary>
internal static class AuthRequests
{
    public const string ProxyOrigin = "https://flowpilot-64c.pages.dev";

    /// <summary>
    /// HTTPS base address (so Secure cookies would be valid) and no automatic cookie handling: tests read
    /// Set-Cookie and send Cookie explicitly, so every cookie is visible in the test.
    /// </summary>
    public static HttpClient CreateClient(ApiFactory factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            HandleCookies = false,
            AllowAutoRedirect = false,
        });

    public static HttpRequestMessage Native(HttpMethod method, string path, object? body = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        return request;
    }

    public static HttpRequestMessage Web(
        HttpMethod method, string path, object? body = null, string? cookie = null, string clientIp = "203.0.113.10", string origin = ProxyOrigin)
    {
        var request = Native(method, path, body);
        request.Headers.Add(ClientContextMiddleware.SecretHeader, ApiFactory.TestProxySecret);
        request.Headers.Add(ClientContextMiddleware.ClientIpHeader, clientIp);
        request.Headers.Add(ClientContextMiddleware.ProxyOriginHeader, ProxyOrigin);
        request.Headers.Add("Origin", origin);
        request.Headers.Add(AuthTransport.ClientHeader, AuthTransport.WebClient);
        if (cookie is not null)
        {
            request.Headers.Add("Cookie", cookie);
        }

        return request;
    }

    public static async Task<JsonElement> ReadJsonAsync(this HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);

    /// <summary>The refresh cookie's Set-Cookie header, lower-cased and split into parts, or null.</summary>
    public static List<string>? RefreshSetCookie(this HttpResponseMessage response) =>
        response.Headers.TryGetValues("Set-Cookie", out var values)
            ? values.Where(v => v.StartsWith("__Host-fp_rt=", StringComparison.Ordinal))
                .Select(v => v.Split("; ").ToList())
                .SingleOrDefault()
            : null;

    /// <summary>"name=value" from a Set-Cookie header, ready to send back as a Cookie header.</summary>
    public static string? RefreshCookiePair(this HttpResponseMessage response) => response.RefreshSetCookie()?[0];
}
