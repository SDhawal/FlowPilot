using System.Net;
using System.Net.Http.Headers;
using FlowPilot.Application.Auth;
using Microsoft.EntityFrameworkCore;

namespace FlowPilot.IntegrationTests;

/// <summary>
/// Sign out and sign out everywhere (docs/features/auth.md §4.6–4.7). The point of the design: revocation is
/// immediate, for refresh tokens <em>and</em> for access tokens that haven't expired yet.
/// </summary>
[Trait("Category", "Integration")]
public sealed class LogoutEndpointTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>, IAsyncDisposable
{
    private const string Password = "correct horse battery";

    private readonly ApiFactory _factory = new(postgres.ConnectionString);

    private CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Sign_out_ends_this_session_immediately_including_its_access_token()
    {
        var email = NewEmail();
        var phone = await RegisterAsync(email);
        var laptop = await SignInAsync(email);

        using var response = await SendAsync(AuthRequests.Native(HttpMethod.Post, "/api/auth/logout", new { refreshToken = phone.RefreshToken }));

        response.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await MeStatusAsync(phone.AccessToken)).ShouldBe(HttpStatusCode.Unauthorized); // 15-min token, dead now
        (await RefreshStatusAsync(phone.RefreshToken)).ShouldBe(HttpStatusCode.Unauthorized);
        (await ReasonAsync(phone.RefreshToken)).ShouldBe(RefreshTokenRevocationReason.Logout);
        (await MeStatusAsync(laptop.AccessToken)).ShouldBe(HttpStatusCode.OK); // other devices unaffected
    }

    [Fact]
    public async Task Web_sign_out_clears_the_cookie()
    {
        using var registered = await SendAsync(
            AuthRequests.Web(HttpMethod.Post, "/api/auth/register", new { email = NewEmail(), password = Password }));
        var cookie = registered.RefreshCookiePair()!;

        using var response = await SendAsync(AuthRequests.Web(HttpMethod.Post, "/api/auth/logout", cookie: cookie));

        response.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        response.RefreshSetCookie().ShouldNotBeNull().ShouldContain(p => p.Equals("max-age=0", StringComparison.OrdinalIgnoreCase));
        (await ReasonAsync(cookie["__Host-fp_rt=".Length..])).ShouldBe(RefreshTokenRevocationReason.Logout);
    }

    [Theory]
    [InlineData("junk")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public async Task Sign_out_with_an_unknown_token_is_still_204(string token)
    {
        using var response = await SendAsync(AuthRequests.Native(HttpMethod.Post, "/api/auth/logout", new { refreshToken = token }));

        response.StatusCode.ShouldBe(HttpStatusCode.NoContent); // reveals nothing about the token
    }

    [Fact]
    public async Task Signing_out_twice_is_204_both_times()
    {
        var session = await RegisterAsync(NewEmail());

        using var first = await SendAsync(AuthRequests.Native(HttpMethod.Post, "/api/auth/logout", new { refreshToken = session.RefreshToken }));
        using var second = await SendAsync(AuthRequests.Native(HttpMethod.Post, "/api/auth/logout", new { refreshToken = session.RefreshToken }));

        first.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        second.StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Native_sign_out_without_a_token_is_400()
    {
        using var response = await SendAsync(AuthRequests.Native(HttpMethod.Post, "/api/auth/logout", new { }));

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Sign_out_from_a_page_that_fails_the_csrf_check_is_403_and_revokes_nothing()
    {
        using var registered = await SendAsync(
            AuthRequests.Web(HttpMethod.Post, "/api/auth/register", new { email = NewEmail(), password = Password }));
        var cookie = registered.RefreshCookiePair()!;

        // A same-site preview page trying to sign the user out of production.
        using var response = await SendAsync(
            AuthRequests.Web(HttpMethod.Post, "/api/auth/logout", cookie: cookie, origin: "https://abc.flowpilot-64c.pages.dev"));

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await ReasonAsync(cookie["__Host-fp_rt=".Length..])).ShouldBeNull();
    }

    [Fact]
    public async Task Sign_out_everywhere_ends_every_session_at_once()
    {
        var email = NewEmail();
        var phone = await RegisterAsync(email);
        var laptop = await SignInAsync(email);

        using var response = await SendAsync(WithBearer(AuthRequests.Native(HttpMethod.Post, "/api/auth/logout-all"), laptop.AccessToken));

        response.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        foreach (var session in new[] { phone, laptop })
        {
            (await MeStatusAsync(session.AccessToken)).ShouldBe(HttpStatusCode.Unauthorized);
            (await RefreshStatusAsync(session.RefreshToken)).ShouldBe(HttpStatusCode.Unauthorized);
            (await ReasonAsync(session.RefreshToken)).ShouldBe(RefreshTokenRevocationReason.LogoutAll);
        }

        // The account itself is fine: signing in again works.
        (await SignInAsync(email)).AccessToken.ShouldNotBeNullOrEmpty();
    }

    [Fact]
    public async Task Sign_out_everywhere_requires_a_valid_access_token()
    {
        using var response = await SendAsync(AuthRequests.Native(HttpMethod.Post, "/api/auth/logout-all"));

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Web_sign_out_everywhere_clears_the_cookie_and_still_runs_the_csrf_check()
    {
        using var registered = await SendAsync(
            AuthRequests.Web(HttpMethod.Post, "/api/auth/register", new { email = NewEmail(), password = Password }));
        var cookie = registered.RefreshCookiePair()!;
        var access = (await registered.ReadJsonAsync()).GetProperty("accessToken").GetString()!;

        using var rejected = await SendAsync(WithBearer(
            AuthRequests.Web(HttpMethod.Post, "/api/auth/logout-all", cookie: cookie, origin: "https://evil.example"), access));
        rejected.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await MeStatusAsync(access)).ShouldBe(HttpStatusCode.OK); // nothing happened

        using var accepted = await SendAsync(WithBearer(AuthRequests.Web(HttpMethod.Post, "/api/auth/logout-all", cookie: cookie), access));
        accepted.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        accepted.RefreshSetCookie().ShouldNotBeNull().ShouldContain(p => p.Equals("max-age=0", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Deleting_the_account_ends_every_session_immediately()
    {
        // What account deletion (a later issue) will rely on: the cascade removes the rows, and the session
        // check finds no user, so even unexpired access tokens stop working on the next request.
        var email = NewEmail();
        var phone = await RegisterAsync(email);
        await using (var db = postgres.CreateDbContext())
        {
            await db.Users.Where(u => u.NormalizedEmail == email.ToUpperInvariant()).ExecuteDeleteAsync(Ct);
            (await db.RefreshTokens.CountAsync(t => t.UserId == phone.UserId, Ct)).ShouldBe(0);
        }

        (await MeStatusAsync(phone.AccessToken)).ShouldBe(HttpStatusCode.Unauthorized);
        (await RefreshStatusAsync(phone.RefreshToken)).ShouldBe(HttpStatusCode.Unauthorized);
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    private async Task<Session> RegisterAsync(string email)
    {
        using var response = await SendAsync(AuthRequests.Native(HttpMethod.Post, "/api/auth/register", new { email, password = Password }));
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return await ReadSessionAsync(response);
    }

    private async Task<Session> SignInAsync(string email)
    {
        using var response = await SendAsync(AuthRequests.Native(HttpMethod.Post, "/api/auth/login", new { email, password = Password }));
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return await ReadSessionAsync(response);
    }

    private static async Task<Session> ReadSessionAsync(HttpResponseMessage response)
    {
        var body = await response.ReadJsonAsync();
        return new Session(
            body.GetProperty("user").GetProperty("id").GetGuid(),
            body.GetProperty("accessToken").GetString()!,
            body.GetProperty("refreshToken").GetString()!);
    }

    private async Task<HttpStatusCode> MeStatusAsync(string accessToken)
    {
        using var response = await SendAsync(WithBearer(new HttpRequestMessage(HttpMethod.Get, "/api/me"), accessToken));
        return response.StatusCode;
    }

    private async Task<HttpStatusCode> RefreshStatusAsync(string refreshToken)
    {
        using var response = await SendAsync(AuthRequests.Native(HttpMethod.Post, "/api/auth/refresh", new { refreshToken }));
        return response.StatusCode;
    }

    private async Task<RefreshTokenRevocationReason?> ReasonAsync(string refreshToken)
    {
        RefreshTokenFactory.TryHash(refreshToken, out var hash).ShouldBeTrue();
        await using var db = postgres.CreateDbContext();
        return await db.RefreshTokens.Where(t => t.TokenHash == hash).Select(t => t.RevokedReason).SingleAsync(Ct);
    }

    private static HttpRequestMessage WithBearer(HttpRequestMessage request, string accessToken)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return request;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request)
    {
        using (request)
        {
            using var client = AuthRequests.CreateClient(_factory);
            return await client.SendAsync(request, Ct);
        }
    }

    private static string NewEmail() => $"user-{Guid.NewGuid():N}@example.com";

    private sealed record Session(Guid UserId, string AccessToken, string RefreshToken);
}
