using Microsoft.Extensions.Options;

namespace FlowPilot.Api.Auth;

/// <summary>
/// The only code that reads or writes the web refresh cookie (docs/features/auth.md §4.1):
/// <c>__Host-fp_rt=…; Max-Age=…; Path=/; Secure; HttpOnly; SameSite=Strict</c>, never a <c>Domain</c>.
/// </summary>
public sealed class RefreshCookie(IOptions<AuthCookieOptions> options, TimeProvider timeProvider)
{
    public string Name => options.Value.Name;

    public string? Read(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var value = request.Cookies[Name];
        return string.IsNullOrEmpty(value) ? null : value;
    }

    /// <summary>Sets the cookie until <paramref name="expiresAt"/> (persistent: survives a browser restart).</summary>
    public void Write(HttpResponse response, string token, DateTimeOffset expiresAt)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentException.ThrowIfNullOrEmpty(token);

        var seconds = Math.Max(0, (long)(expiresAt - timeProvider.GetUtcNow()).TotalSeconds);
        response.Cookies.Append(Name, token, CreateOptions(TimeSpan.FromSeconds(seconds)));
    }

    /// <summary>Clears the cookie: same name, path and flags, empty value, <c>Max-Age=0</c>.</summary>
    public void Clear(HttpResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);

        response.Cookies.Append(Name, string.Empty, CreateOptions(TimeSpan.Zero));
    }

    private CookieOptions CreateOptions(TimeSpan maxAge) => new()
    {
        Path = "/", // required by __Host-; the proxy forwards the cookie only to /api/auth/*
        Domain = null, // required by __Host-: a subdomain (preview) can't set or overwrite it
        Secure = options.Value.Secure,
        HttpOnly = true, // page scripts (and so XSS) can't read it
        SameSite = SameSiteMode.Strict, // never sent on cross-site requests
        MaxAge = maxAge,
        IsEssential = true, // a sign-in cookie, not tracking: never suppressed by consent policies
    };
}
