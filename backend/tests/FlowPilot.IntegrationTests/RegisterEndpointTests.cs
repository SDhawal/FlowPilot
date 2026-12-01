using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;

namespace FlowPilot.IntegrationTests;

/// <summary><c>POST /api/auth/register</c> end to end against Postgres (docs/features/auth.md §4.3, §8.3).</summary>
[Trait("Category", "Integration")]
public sealed class RegisterEndpointTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>, IAsyncDisposable
{
    private const string Path = "/api/auth/register";
    private const string GoodPassword = "correct horse battery";

    private readonly ApiFactory _factory = new(postgres.ConnectionString);

    private CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Native_registration_returns_201_with_the_refresh_token_in_the_body_and_no_cookie()
    {
        var email = NewEmail();

        using var response = await SendAsync(AuthRequests.Native(HttpMethod.Post, Path, new { email = $"  {email}  ", password = GoodPassword }));

        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        response.Headers.Location!.OriginalString.ShouldBe("/api/me");
        response.RefreshSetCookie().ShouldBeNull();

        var body = await response.ReadJsonAsync();
        body.EnumerateObject().Select(p => p.Name).ShouldBe(
            ["accessToken", "tokenType", "expiresIn", "expiresAt", "refreshToken", "refreshTokenExpiresAt", "user"]);
        body.GetProperty("tokenType").GetString().ShouldBe("Bearer");
        body.GetProperty("expiresIn").GetInt32().ShouldBe(900);
        body.GetProperty("user").GetProperty("email").GetString().ShouldBe(email); // trimmed
        var refreshToken = body.GetProperty("refreshToken").GetString().ShouldNotBeNull();
        refreshToken.Length.ShouldBe(43);

        // The new access token works straight away.
        await AssertAccessTokenWorksAsync(body.GetProperty("accessToken").GetString()!);
        // The database holds the hash, never the token.
        await AssertStoredAsHashAsync(refreshToken);
    }

    [Fact]
    public async Task Web_registration_sets_the_host_cookie_and_keeps_the_token_out_of_the_body()
    {
        using var response = await SendAsync(AuthRequests.Web(HttpMethod.Post, Path, new { email = NewEmail(), password = GoodPassword }));

        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        var body = await response.ReadJsonAsync();
        body.GetProperty("refreshToken").ValueKind.ShouldBe(System.Text.Json.JsonValueKind.Null);

        var cookie = response.RefreshSetCookie().ShouldNotBeNull();
        var parts = cookie.Select(p => p.ToLowerInvariant()).ToList();
        parts.ShouldContain("path=/");
        parts.ShouldContain("secure");
        parts.ShouldContain("httponly");
        parts.ShouldContain("samesite=strict");
        parts.ShouldNotContain(p => p.StartsWith("domain=", StringComparison.Ordinal));
        int.Parse(parts.Single(p => p.StartsWith("max-age=", StringComparison.Ordinal))[8..], System.Globalization.CultureInfo.InvariantCulture)
            .ShouldBeGreaterThan(0);

        await AssertStoredAsHashAsync(cookie[0]["__Host-fp_rt=".Length..]);
    }

    [Fact]
    public async Task Reports_every_failed_rule_for_both_fields_and_creates_nothing()
    {
        using var response = await SendAsync(AuthRequests.Native(HttpMethod.Post, Path, new { email = "nope", password = "aaa" }));

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var errors = (await response.ReadJsonAsync()).GetProperty("errors");
        Messages(errors, "email").ShouldBe(["Enter a valid email address."]);
        Messages(errors, "password").ShouldBe(
            ["Password must be at least 12 characters.", "Password must use at least 4 different characters."],
            ignoreOrder: true);
    }

    [Fact]
    public async Task Missing_fields_are_reported_as_required()
    {
        using var response = await SendAsync(AuthRequests.Native(HttpMethod.Post, Path, new { }));

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var errors = (await response.ReadJsonAsync()).GetProperty("errors");
        Messages(errors, "email").ShouldBe(["Email is required."]);
        Messages(errors, "password").ShouldBe(["Password is required."]);
    }

    [Fact]
    public async Task A_taken_email_is_409_whatever_its_case_or_spacing()
    {
        var email = NewEmail();
        (await SendAsync(AuthRequests.Native(HttpMethod.Post, Path, new { email, password = GoodPassword }))).Dispose();

        using var response = await SendAsync(
            AuthRequests.Native(HttpMethod.Post, Path, new { email = $" {email.ToUpperInvariant()} ", password = GoodPassword }));

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var problem = await response.ReadJsonAsync();
        problem.GetProperty("title").GetString().ShouldBe("Email already registered");
        problem.GetProperty("detail").GetString().ShouldBe("An account with this email already exists. Sign in instead.");
        Messages(problem.GetProperty("errors"), "email").ShouldBe(["An account with this email already exists."]);
    }

    [Fact]
    public async Task Concurrent_registrations_of_one_email_create_exactly_one_account()
    {
        var email = NewEmail();

        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ =>
            SendAsync(AuthRequests.Native(HttpMethod.Post, Path, new { email, password = GoodPassword }))));

        responses.Count(r => r.StatusCode == HttpStatusCode.Created).ShouldBe(1);
        responses.Count(r => r.StatusCode == HttpStatusCode.Conflict).ShouldBe(4); // never a 500
        await using var db = postgres.CreateDbContext();
        (await db.Users.CountAsync(u => u.NormalizedEmail == email.ToUpperInvariant(), Ct)).ShouldBe(1);
        foreach (var r in responses)
        {
            r.Dispose();
        }
    }

    [Fact]
    public async Task Claiming_web_without_the_proxy_is_403_and_creates_nothing()
    {
        var email = NewEmail();
        using var request = AuthRequests.Native(HttpMethod.Post, Path, new { email, password = GoodPassword });
        request.Headers.Add("X-FlowPilot-Client", "web");

        using var response = await SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await response.ReadJsonAsync()).GetProperty("title").GetString().ShouldBe("Request rejected");
        await AssertNoUserAsync(email);
    }

    [Fact]
    public async Task Web_request_from_another_origin_is_403_and_creates_nothing()
    {
        var email = NewEmail();

        using var response = await SendAsync(
            AuthRequests.Web(HttpMethod.Post, Path, new { email, password = GoodPassword }, origin: "https://preview.flowpilot-64c.pages.dev"));

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        await AssertNoUserAsync(email);
    }

    [Fact]
    public async Task Wrong_content_type_is_415()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Path)
        {
            Content = new StringContent("email=a&password=b", Encoding.UTF8, "application/x-www-form-urlencoded"),
        };

        using var response = await SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.UnsupportedMediaType);
    }

    [Fact]
    public async Task Malformed_json_is_400()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Path)
        {
            Content = new StringContent("{ \"email\": ", Encoding.UTF8, "application/json"),
        };

        using var response = await SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_body_over_4_kb_is_refused_by_kestrel_before_any_work()
    {
        // On real Kestrel: the in-memory TestServer doesn't enforce request-size limits (it read and validated
        // the whole body), so only a real server can prove the 4 KB metadata is honoured.
        await using var kestrel = new ApiFactory(postgres.ConnectionString);
        kestrel.UseKestrel(0);
        kestrel.StartServer();
        using var client = kestrel.CreateClient();
        var email = NewEmail();
        using var request = AuthRequests.Native(HttpMethod.Post, Path, new { email, password = new string('p', 5000) });

        using var response = await client.SendAsync(request, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.RequestEntityTooLarge);
        await AssertNoUserAsync(email);
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request)
    {
        using var client = AuthRequests.CreateClient(_factory);
        return await client.SendAsync(request, Ct);
    }

    private async Task AssertAccessTokenWorksAsync(string accessToken)
    {
        using var me = new HttpRequestMessage(HttpMethod.Get, "/api/me");
        me.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await SendAsync(me);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    private async Task AssertStoredAsHashAsync(string refreshToken)
    {
        var raw = Base64Url.DecodeFromChars(refreshToken);
        var hash = SHA256.HashData(raw);
        await using var db = postgres.CreateDbContext();
        (await db.RefreshTokens.CountAsync(t => t.TokenHash == hash, Ct)).ShouldBe(1);
        (await db.RefreshTokens.CountAsync(t => t.TokenHash == raw, Ct)).ShouldBe(0);
    }

    private async Task AssertNoUserAsync(string email)
    {
        await using var db = postgres.CreateDbContext();
        (await db.Users.AnyAsync(u => u.NormalizedEmail == email.ToUpperInvariant(), Ct)).ShouldBeFalse();
    }

    private static string[] Messages(System.Text.Json.JsonElement errors, string field) =>
        errors.GetProperty(field).EnumerateArray().Select(e => e.GetString()!).ToArray();

    private static string NewEmail() => $"user-{Guid.NewGuid():N}@example.com";
}
