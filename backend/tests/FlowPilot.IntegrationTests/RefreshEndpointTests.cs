using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using FlowPilot.Application.Auth;
using Microsoft.EntityFrameworkCore;

namespace FlowPilot.IntegrationTests;

/// <summary><c>POST /api/auth/refresh</c> end to end against Postgres (docs/features/auth.md §4.5, §8.3).</summary>
[Trait("Category", "Integration")]
public sealed class RefreshEndpointTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>, IAsyncDisposable
{
    private const string Path = "/api/auth/refresh";
    private const string Password = "correct horse battery";

    private readonly ApiFactory _factory = new(postgres.ConnectionString);

    // Grace 0: any reuse is outside the window, so reuse detection can be tested without waiting 30 s.
    private readonly ApiFactory _noGrace = new(
        postgres.ConnectionString, new Dictionary<string, string?> { ["RefreshTokens:ReuseGraceSeconds"] = "0" });

    private CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Native_refresh_rotates_the_token_in_the_same_session()
    {
        var first = await RegisterNativeAsync();

        using var response = await SendAsync(_factory, AuthRequests.Native(HttpMethod.Post, Path, new { refreshToken = first.RefreshToken }));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.RefreshSetCookie().ShouldBeNull();
        var body = await response.ReadJsonAsync();
        var next = body.GetProperty("refreshToken").GetString()!;
        next.Length.ShouldBe(43);
        next.ShouldNotBe(first.RefreshToken);

        var old = await RowAsync(first.RefreshToken);
        var successor = await RowAsync(next);
        old.RevokedReason.ShouldBe(RefreshTokenRevocationReason.Rotated);
        old.ReplacedById.ShouldBe(successor.Id);
        successor.FamilyId.ShouldBe(old.FamilyId);
        (await MeStatusAsync(body.GetProperty("accessToken").GetString()!)).ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Web_refresh_uses_only_the_cookie_and_sets_a_new_one()
    {
        var email = NewEmail();
        using var registered = await SendAsync(_factory, AuthRequests.Web(HttpMethod.Post, "/api/auth/register", new { email, password = Password }));
        var cookie = registered.RefreshCookiePair()!;

        // A body token is ignored in web mode: a script that could plant one can't steer which session refreshes.
        using var response = await SendAsync(
            _factory, AuthRequests.Web(HttpMethod.Post, Path, new { refreshToken = "ignored-in-web-mode" }, cookie: cookie));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.ReadJsonAsync()).GetProperty("refreshToken").ValueKind.ShouldBe(JsonValueKind.Null);
        var newCookie = response.RefreshCookiePair().ShouldNotBeNull();
        newCookie.ShouldNotBe(cookie);
        (await RowAsync(cookie[CookiePrefix.Length..])).RevokedReason.ShouldBe(RefreshTokenRevocationReason.Rotated);
    }

    [Fact]
    public async Task Web_refresh_accepts_an_empty_body()
    {
        var email = NewEmail();
        using var registered = await SendAsync(_factory, AuthRequests.Web(HttpMethod.Post, "/api/auth/register", new { email, password = Password }));
        using var request = AuthRequests.Web(HttpMethod.Post, Path, body: null, cookie: registered.RefreshCookiePair());

        using var response = await SendAsync(_factory, request);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Reusing_a_rotated_token_revokes_the_session_for_everyone()
    {
        var first = await RegisterNativeAsync(_noGrace);
        using var rotated = await SendAsync(_noGrace, AuthRequests.Native(HttpMethod.Post, Path, new { refreshToken = first.RefreshToken }));
        var current = await rotated.ReadJsonAsync();

        // The old token comes back: thief or owner, we can't tell, so the whole family ends.
        using var reused = await SendAsync(_noGrace, AuthRequests.Native(HttpMethod.Post, Path, new { refreshToken = first.RefreshToken }));

        reused.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await RowAsync(current.GetProperty("refreshToken").GetString()!)).RevokedReason
            .ShouldBe(RefreshTokenRevocationReason.ReuseDetected);
        using var currentRefresh = await SendAsync(
            _noGrace, AuthRequests.Native(HttpMethod.Post, Path, new { refreshToken = current.GetProperty("refreshToken").GetString() }));
        currentRefresh.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await MeStatusAsync(current.GetProperty("accessToken").GetString()!)).ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Reuse_within_the_grace_window_gets_a_sibling_not_a_sign_out()
    {
        var first = await RegisterNativeAsync();
        (await SendAsync(_factory, AuthRequests.Native(HttpMethod.Post, Path, new { refreshToken = first.RefreshToken }))).Dispose();

        using var again = await SendAsync(_factory, AuthRequests.Native(HttpMethod.Post, Path, new { refreshToken = first.RefreshToken }));

        again.StatusCode.ShouldBe(HttpStatusCode.OK);
        var familyId = (await RowAsync(first.RefreshToken)).FamilyId;
        await using var db = postgres.CreateDbContext();
        (await db.RefreshTokens.CountAsync(t => t.FamilyId == familyId && t.RevokedAt == null, Ct)).ShouldBe(2);
    }

    [Fact]
    public async Task Five_concurrent_refreshes_of_one_token_all_stay_signed_in()
    {
        var first = await RegisterNativeAsync();

        // §1 acceptance criterion: 5 concurrent requests with the same token.
        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ =>
            SendAsync(_factory, AuthRequests.Native(HttpMethod.Post, Path, new { refreshToken = first.RefreshToken }))));

        // One rotates; the others lose the compare-and-set (or arrive just after) and take the grace path.
        responses.ShouldAllBe(r => r.StatusCode == HttpStatusCode.OK);
        var tokens = new List<string>();
        foreach (var r in responses)
        {
            tokens.Add((await r.ReadJsonAsync()).GetProperty("refreshToken").GetString()!);
            r.Dispose();
        }

        tokens.Distinct().Count().ShouldBe(5); // everyone got their own token

        var original = await RowAsync(first.RefreshToken);
        original.RevokedReason.ShouldBe(RefreshTokenRevocationReason.Rotated);
        original.ReplacedById.ShouldNotBeNull(); // exactly one request won the rotation
        await using var db = postgres.CreateDbContext();
        (await db.RefreshTokens.CountAsync(t => t.FamilyId == original.FamilyId && t.RevokedAt == null, Ct)).ShouldBe(5);
        (await db.RefreshTokens.CountAsync(
            t => t.FamilyId == original.FamilyId && t.RevokedReason == RefreshTokenRevocationReason.ReuseDetected, Ct)).ShouldBe(0);
    }

    [Fact]
    public async Task An_idle_expired_token_is_401()
    {
        var first = await RegisterNativeAsync();
        await UpdateRowAsync(first.RefreshToken, expiresAt: DateTimeOffset.UtcNow.AddSeconds(-1));

        using var response = await SendAsync(_factory, AuthRequests.Native(HttpMethod.Post, Path, new { refreshToken = first.RefreshToken }));

        await AssertSessionExpiredAsync(response);
    }

    [Fact]
    public async Task A_changed_security_stamp_kills_existing_refresh_tokens()
    {
        var first = await RegisterNativeAsync();
        await using (var db = postgres.CreateDbContext())
        {
            await db.Users.Where(u => u.Id == first.UserId).ExecuteUpdateAsync(s => s.SetProperty(u => u.SecurityStamp, "NEW"), Ct);
        }

        using var response = await SendAsync(_factory, AuthRequests.Native(HttpMethod.Post, Path, new { refreshToken = first.RefreshToken }));

        await AssertSessionExpiredAsync(response);
    }

    [Fact]
    public async Task A_signed_out_token_is_401()
    {
        var first = await RegisterNativeAsync();
        await UpdateRowAsync(first.RefreshToken, revoke: RefreshTokenRevocationReason.Logout);

        using var response = await SendAsync(_factory, AuthRequests.Native(HttpMethod.Post, Path, new { refreshToken = first.RefreshToken }));

        await AssertSessionExpiredAsync(response);
    }

    [Theory]
    [InlineData("junk")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public async Task Unknown_tokens_are_401(string token)
    {
        using var response = await SendAsync(_factory, AuthRequests.Native(HttpMethod.Post, Path, new { refreshToken = token }));

        await AssertSessionExpiredAsync(response);
    }

    [Fact]
    public async Task Web_without_a_cookie_is_401_and_clears_the_cookie()
    {
        using var response = await SendAsync(_factory, AuthRequests.Web(HttpMethod.Post, Path));

        await AssertSessionExpiredAsync(response);
        response.RefreshSetCookie().ShouldNotBeNull().ShouldContain(p => p.Equals("max-age=0", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Native_401_sets_no_cookie()
    {
        using var response = await SendAsync(_factory, AuthRequests.Native(HttpMethod.Post, Path, new { refreshToken = "junk" }));

        response.RefreshSetCookie().ShouldBeNull();
    }

    [Theory]
    [InlineData("{}", "Refresh token is required.")]
    [InlineData("{\"refreshToken\":\"\"}", "Refresh token is required.")]
    [InlineData("long", "Refresh token must be at most 128 characters.")]
    public async Task Native_needs_a_token_of_sane_length_in_the_body(string json, string message)
    {
        if (json == "long")
        {
            json = JsonSerializer.Serialize(new { refreshToken = new string('x', 129) });
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, Path) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        using var response = await SendAsync(_factory, request);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await response.ReadJsonAsync()).GetProperty("errors").GetProperty("refreshToken")[0].GetString().ShouldBe(message);
    }

    [Fact]
    public async Task Claiming_web_without_the_proxy_is_403_and_rotates_nothing()
    {
        var first = await RegisterNativeAsync();
        using var request = AuthRequests.Native(HttpMethod.Post, Path, new { refreshToken = first.RefreshToken });
        request.Headers.Add("X-FlowPilot-Client", "web");

        using var response = await SendAsync(_factory, request);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await RowAsync(first.RefreshToken)).RevokedAt.ShouldBeNull();
    }

    public async ValueTask DisposeAsync()
    {
        await _factory.DisposeAsync();
        await _noGrace.DisposeAsync();
    }

    private const string CookiePrefix = "__Host-fp_rt=";

    private async Task<(Guid UserId, string RefreshToken, string AccessToken)> RegisterNativeAsync(ApiFactory? factory = null)
    {
        using var response = await SendAsync(
            factory ?? _factory, AuthRequests.Native(HttpMethod.Post, "/api/auth/register", new { email = NewEmail(), password = Password }));
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        var body = await response.ReadJsonAsync();
        return (
            body.GetProperty("user").GetProperty("id").GetGuid(),
            body.GetProperty("refreshToken").GetString()!,
            body.GetProperty("accessToken").GetString()!);
    }

    private static async Task AssertSessionExpiredAsync(HttpResponseMessage response)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        var problem = await response.ReadJsonAsync();
        problem.GetProperty("title").GetString().ShouldBe("Session expired");
        problem.GetProperty("detail").GetString().ShouldBe("Your session has expired. Sign in again.");
    }

    private async Task<Infrastructure.Identity.RefreshToken> RowAsync(string token)
    {
        RefreshTokenFactory.TryHash(token, out var hash).ShouldBeTrue();
        await using var db = postgres.CreateDbContext();
        return await db.RefreshTokens.AsNoTracking().SingleAsync(t => t.TokenHash == hash, Ct);
    }

    private async Task UpdateRowAsync(string token, DateTimeOffset? expiresAt = null, RefreshTokenRevocationReason? revoke = null)
    {
        RefreshTokenFactory.TryHash(token, out var hash).ShouldBeTrue();
        await using var db = postgres.CreateDbContext();
        var row = await db.RefreshTokens.SingleAsync(t => t.TokenHash == hash, Ct);
        if (expiresAt is not null)
        {
            row.ExpiresAt = expiresAt.Value;
        }

        if (revoke is not null)
        {
            row.RevokedAt = DateTimeOffset.UtcNow;
            row.RevokedReason = revoke;
        }

        await db.SaveChangesAsync(Ct);
    }

    private async Task<HttpStatusCode> MeStatusAsync(string accessToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/me");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await SendAsync(_factory, request);
        return response.StatusCode;
    }

    private async Task<HttpResponseMessage> SendAsync(ApiFactory factory, HttpRequestMessage request)
    {
        using (request)
        {
            using var client = AuthRequests.CreateClient(factory);
            return await client.SendAsync(request, Ct);
        }
    }

    private static string NewEmail() => $"user-{Guid.NewGuid():N}@example.com";
}
