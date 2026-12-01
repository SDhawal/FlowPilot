using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using FlowPilot.Api.ClientContext;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Logging;

namespace FlowPilot.IntegrationTests;

/// <summary>
/// No credential ever reaches a log (docs/features/auth.md §7.3, §8.3). Every auth flow runs with logging at Trace
/// (far chattier than production) and every captured message, structured value, scope and exception is searched
/// for every secret the flows handled.
/// </summary>
[Trait("Category", "Integration")]
public sealed class LogSafetyTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string Password = "zq7-Secret-Horse-Battery";
    private const string WebClientIp = "203.0.113.77";
    private const string NativeClientIp = "198.51.100.77";

    private CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task No_credential_or_personal_data_appears_in_any_log()
    {
        var logs = new CapturingLoggerProvider();
        await using var factory = new ApiFactory(
                postgres.ConnectionString, new Dictionary<string, string?> { ["RefreshTokens:ReuseGraceSeconds"] = "0" })
            .WithWebHostBuilder(builder => builder.ConfigureLogging(logging =>
            {
                logging.AddProvider(logs);
                logging.SetMinimumLevel(LogLevel.Trace);
                logging.AddFilter((_, _) => true); // override appsettings filters: everything, from everyone
            }));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            HandleCookies = false,
        });

        var secrets = new List<string> { Password, ApiFactory.TestProxySecret, ApiFactory.TestSigningKey, WebClientIp, NativeClientIp };
        var email = $"ada-{Guid.NewGuid():N}@example.com";
        secrets.Add(email);

        // Native: register, me, refresh, reuse an old token (reuse detection), sign in, sign out everywhere.
        var registered = await SendAsync(client, Native(HttpMethod.Post, "/api/auth/register", new { email, password = Password }), HttpStatusCode.Created);
        var (access1, refresh1) = Tokens(registered);
        secrets.AddRange(TokenForms(access1, refresh1));

        await SendAsync(client, WithBearer(new HttpRequestMessage(HttpMethod.Get, "/api/me"), access1), HttpStatusCode.OK);

        var rotated = await SendAsync(client, Native(HttpMethod.Post, "/api/auth/refresh", new { refreshToken = refresh1 }), HttpStatusCode.OK);
        var (access2, refresh2) = Tokens(rotated);
        secrets.AddRange(TokenForms(access2, refresh2));

        await SendAsync(client, Native(HttpMethod.Post, "/api/auth/refresh", new { refreshToken = refresh1 }), HttpStatusCode.Unauthorized);

        await SendAsync(client, Native(HttpMethod.Post, "/api/auth/login", new { email, password = "wrong-" + Password }), HttpStatusCode.Unauthorized);
        secrets.Add("wrong-" + Password);

        var signedIn = await SendAsync(client, Native(HttpMethod.Post, "/api/auth/login", new { email, password = Password }), HttpStatusCode.OK);
        var (access3, refresh3) = Tokens(signedIn);
        secrets.AddRange(TokenForms(access3, refresh3));

        await SendAsync(client, Native(HttpMethod.Post, "/api/auth/logout", new { refreshToken = refresh3 }), HttpStatusCode.NoContent);

        var again = await SendAsync(client, Native(HttpMethod.Post, "/api/auth/login", new { email, password = Password }), HttpStatusCode.OK);
        var (access4, refresh4) = Tokens(again);
        secrets.AddRange(TokenForms(access4, refresh4));
        await SendAsync(client, WithBearer(Native(HttpMethod.Post, "/api/auth/logout-all"), access4), HttpStatusCode.NoContent);

        // Web: register (cookie), refresh via cookie, a CSRF failure, logout.
        var webEmail = $"web-{Guid.NewGuid():N}@example.com";
        secrets.Add(webEmail);
        var webRegistered = await SendAsync(client, Web(HttpMethod.Post, "/api/auth/register", new { email = webEmail, password = Password }), HttpStatusCode.Created);
        var cookie = webRegistered.Cookie!;
        secrets.Add(cookie["__Host-fp_rt=".Length..]);
        secrets.AddRange(TokenForms(webRegistered.Json.GetProperty("accessToken").GetString()!, cookie["__Host-fp_rt=".Length..]));

        var webRefreshed = await SendAsync(client, Web(HttpMethod.Post, "/api/auth/refresh", cookie: cookie), HttpStatusCode.OK);
        var newCookie = webRefreshed.Cookie!;
        secrets.AddRange(TokenForms(webRefreshed.Json.GetProperty("accessToken").GetString()!, newCookie["__Host-fp_rt=".Length..]));

        await SendAsync(client, Web(HttpMethod.Post, "/api/auth/logout", cookie: newCookie, origin: "https://evil.example"), HttpStatusCode.Forbidden);
        await SendAsync(client, Web(HttpMethod.Post, "/api/auth/logout", cookie: newCookie), HttpStatusCode.NoContent);

        // A wrong proxy secret (logged as ProxySecretMismatch, which must not include the value).
        const string WrongSecret = "zq7-wrong-proxy-secret-value";
        secrets.Add(WrongSecret);
        var mismatch = Native(HttpMethod.Post, "/api/auth/login", new { email, password = Password });
        mismatch.Headers.Add(ClientContextMiddleware.SecretHeader, WrongSecret);
        mismatch.Headers.Add(ClientContextMiddleware.ClientIpHeader, WebClientIp);
        await SendAsync(client, mismatch, HttpStatusCode.OK);

        // --- The checks ---
        var entries = logs.Entries.ToList();
        entries.Count.ShouldBeGreaterThan(50); // the capture really saw the traffic
        entries.ShouldContain(e => e.EventName == "RefreshTokenReuseDetected");
        entries.ShouldContain(e => e.EventName == "ProxySecretMismatch");
        entries.ShouldContain(e => e.EventName == "CsrfCheckFailed");

        var leaks = (
            from entry in entries
            from secret in secrets.Distinct()
            where entry.Text.Contains(secret, StringComparison.OrdinalIgnoreCase)
            select $"[{entry.Category} / {entry.EventName}] contains a secret: {Redact(entry.Text, secret)}").ToList();
        leaks.AddRange(entries
            .Where(e => e.Text.Contains("Bearer ey", StringComparison.Ordinal) || e.Text.Contains("__Host-fp_rt=", StringComparison.Ordinal))
            .Select(e => $"[{e.Category} / {e.EventName}] contains a credential header"));

        leaks.ShouldBeEmpty(string.Join(Environment.NewLine, leaks.Distinct().Take(20)));
    }

    /// <summary>Every form a token could take in a log: as sent, and the hashes we store (base64 and hex).</summary>
    private static IEnumerable<string> TokenForms(string accessToken, string refreshToken)
    {
        yield return accessToken;
        yield return accessToken.Split('.')[2]; // the signature alone
        yield return refreshToken;
        var hash = SHA256.HashData(Base64Url.DecodeFromChars(refreshToken));
        yield return Convert.ToBase64String(hash);
        yield return Base64Url.EncodeToString(hash);
        yield return Convert.ToHexString(hash);
    }

    /// <summary>The offending log text with the secret masked, so the failure message doesn't leak it either.</summary>
    private static string Redact(string text, string secret)
    {
        var redacted = text.Replace(secret, "<SECRET>", StringComparison.OrdinalIgnoreCase);
        return redacted.Length <= 400 ? redacted : redacted[..400];
    }

    private static HttpRequestMessage Native(HttpMethod method, string path, object? body = null)
    {
        var request = AuthRequests.Native(method, path, body);
        request.Headers.Add("X-Forwarded-For", NativeClientIp);
        return request;
    }

    private static HttpRequestMessage Web(HttpMethod method, string path, object? body = null, string? cookie = null, string origin = AuthRequests.ProxyOrigin)
    {
        var request = AuthRequests.Web(method, path, body, cookie, clientIp: WebClientIp, origin: origin);
        request.Headers.Add("X-Forwarded-For", "172.64.0.1");
        return request;
    }

    private static HttpRequestMessage WithBearer(HttpRequestMessage request, string accessToken)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return request;
    }

    private static (string Access, string Refresh) Tokens(Response response) =>
        (response.Json.GetProperty("accessToken").GetString()!, response.Json.GetProperty("refreshToken").GetString()!);

    private async Task<Response> SendAsync(HttpClient client, HttpRequestMessage request, HttpStatusCode expected)
    {
        using (request)
        {
            using var response = await client.SendAsync(request, Ct);
            response.StatusCode.ShouldBe(expected);
            var json = response.Content.Headers.ContentLength is > 0 || response.Content.Headers.ContentType is not null
                ? await response.ReadJsonAsync()
                : default;
            return new Response(json, response.RefreshCookiePair());
        }
    }

    private sealed record Response(System.Text.Json.JsonElement Json, string? Cookie);
}
