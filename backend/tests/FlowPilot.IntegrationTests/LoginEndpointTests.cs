using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using FlowPilot.Application.Auth;
using Microsoft.EntityFrameworkCore;

namespace FlowPilot.IntegrationTests;

/// <summary><c>POST /api/auth/login</c> end to end against Postgres (docs/features/auth.md §4.4, §8.3).</summary>
[Trait("Category", "Integration")]
public sealed class LoginEndpointTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>, IAsyncDisposable
{
    private const string Path = "/api/auth/login";
    private const string Password = "correct horse battery";

    private readonly ApiFactory _factory = new(postgres.ConnectionString);

    private CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Native_sign_in_returns_200_with_tokens_in_the_body()
    {
        var email = await RegisterAsync();

        using var response = await SendAsync(AuthRequests.Native(HttpMethod.Post, Path, new { email, password = Password }));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.RefreshSetCookie().ShouldBeNull();
        var body = await response.ReadJsonAsync();
        body.EnumerateObject().Select(p => p.Name).ShouldBe(
            ["accessToken", "tokenType", "expiresIn", "expiresAt", "refreshToken", "refreshTokenExpiresAt", "user"]);
        body.GetProperty("refreshToken").GetString()!.Length.ShouldBe(43);
        (await MeStatusAsync(body.GetProperty("accessToken").GetString()!)).ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Web_sign_in_sets_the_cookie_and_returns_no_refresh_token()
    {
        var email = await RegisterAsync();

        using var response = await SendAsync(AuthRequests.Web(HttpMethod.Post, Path, new { email, password = Password }));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.RefreshSetCookie().ShouldNotBeNull();
        (await response.ReadJsonAsync()).GetProperty("refreshToken").ValueKind.ShouldBe(JsonValueKind.Null);
    }

    [Fact]
    public async Task Email_is_matched_ignoring_case_and_surrounding_spaces()
    {
        var email = await RegisterAsync();

        using var response = await SendAsync(
            AuthRequests.Native(HttpMethod.Post, Path, new { email = $"  {email.ToUpperInvariant()} ", password = Password }));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Unknown_email_wrong_password_and_locked_account_look_identical()
    {
        var email = await RegisterAsync();
        var locked = await RegisterAsync();
        await LockAsync(locked);

        var unknown = await FailedBodyAsync(new { email = $"nobody-{Guid.NewGuid():N}@example.com", password = Password });
        var wrong = await FailedBodyAsync(new { email, password = "not the password" });
        var lockedOut = await FailedBodyAsync(new { email = locked, password = Password }); // right password, still 401

        unknown.ShouldBe(wrong);
        wrong.ShouldBe(lockedOut);
        unknown.ShouldContain("\"title\":\"Email or password is incorrect\"");
        unknown.ShouldContain("\"detail\":\"Email or password is incorrect.\"");
    }

    [Fact]
    public async Task Ten_failures_lock_the_account_for_15_minutes_without_ending_its_sessions()
    {
        var email = await RegisterAsync();
        var existingSession = await SignInNativeAsync(email);

        await LockAsync(email);

        await using var db = postgres.CreateDbContext();
        var user = await db.Users.AsNoTracking().SingleAsync(u => u.NormalizedEmail == email.ToUpperInvariant(), Ct);
        user.LockoutEnd.ShouldNotBeNull();
        user.LockoutEnd.Value.ShouldBeInRange(DateTimeOffset.UtcNow.AddMinutes(14), DateTimeOffset.UtcNow.AddMinutes(16));
        // Lockout brakes password guessing; it must not sign the real owner out (that would be a DoS).
        (await MeStatusAsync(existingSession)).ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_successful_sign_in_resets_the_failure_count()
    {
        var email = await RegisterAsync();
        for (var i = 0; i < 3; i++)
        {
            (await SendAsync(AuthRequests.Native(HttpMethod.Post, Path, new { email, password = "wrong" }))).Dispose();
        }

        await SignInNativeAsync(email);

        await using var db = postgres.CreateDbContext();
        (await db.Users.AsNoTracking().SingleAsync(u => u.NormalizedEmail == email.ToUpperInvariant(), Ct))
            .AccessFailedCount.ShouldBe(0);
    }

    [Fact]
    public async Task Each_sign_in_is_its_own_session()
    {
        var email = await RegisterAsync();

        await SignInNativeAsync(email);
        await SignInNativeAsync(email);

        await using var db = postgres.CreateDbContext();
        var userId = await db.Users.Where(u => u.NormalizedEmail == email.ToUpperInvariant()).Select(u => u.Id).SingleAsync(Ct);
        (await db.RefreshTokens.Where(t => t.UserId == userId && t.RevokedAt == null).Select(t => t.FamilyId).Distinct().CountAsync(Ct))
            .ShouldBe(3); // register + two sign-ins
    }

    [Fact]
    public async Task Signing_in_again_on_a_browser_replaces_its_old_session()
    {
        var email = NewEmail();
        using var registered = await SendAsync(AuthRequests.Web(HttpMethod.Post, "/api/auth/register", new { email, password = Password }));
        var oldCookie = registered.RefreshCookiePair().ShouldNotBeNull();
        var oldAccess = (await registered.ReadJsonAsync()).GetProperty("accessToken").GetString()!;

        using var response = await SendAsync(AuthRequests.Web(HttpMethod.Post, Path, new { email, password = Password }, cookie: oldCookie));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.RefreshCookiePair().ShouldNotBe(oldCookie);
        (await ReasonForCookieAsync(oldCookie)).ShouldBe(RefreshTokenRevocationReason.Replaced);
        (await MeStatusAsync(oldAccess)).ShouldBe(HttpStatusCode.Unauthorized); // the old session's access token dies too
    }

    [Fact]
    public async Task A_wrong_password_leaves_the_browsers_session_alone()
    {
        var email = NewEmail();
        using var registered = await SendAsync(AuthRequests.Web(HttpMethod.Post, "/api/auth/register", new { email, password = Password }));
        var cookie = registered.RefreshCookiePair().ShouldNotBeNull();

        using var response = await SendAsync(AuthRequests.Web(HttpMethod.Post, Path, new { email, password = "wrong" }, cookie: cookie));

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await ReasonForCookieAsync(cookie)).ShouldBeNull(); // still active
    }

    [Fact]
    public async Task Blank_fields_are_400()
    {
        using var response = await SendAsync(AuthRequests.Native(HttpMethod.Post, Path, new { email = " ", password = "" }));

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var errors = (await response.ReadJsonAsync()).GetProperty("errors");
        errors.GetProperty("email")[0].GetString().ShouldBe("Email is required.");
        errors.GetProperty("password")[0].GetString().ShouldBe("Password is required.");
    }

    [Fact]
    public async Task Claiming_web_without_the_proxy_is_403()
    {
        var email = await RegisterAsync();
        using var request = AuthRequests.Native(HttpMethod.Post, Path, new { email, password = Password });
        request.Headers.Add("X-FlowPilot-Client", "web");

        using var response = await SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    private async Task<string> RegisterAsync()
    {
        var email = NewEmail();
        using var response = await SendAsync(AuthRequests.Native(HttpMethod.Post, "/api/auth/register", new { email, password = Password }));
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return email;
    }

    private async Task<string> SignInNativeAsync(string email)
    {
        using var response = await SendAsync(AuthRequests.Native(HttpMethod.Post, Path, new { email, password = Password }));
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return (await response.ReadJsonAsync()).GetProperty("accessToken").GetString()!;
    }

    private async Task LockAsync(string email)
    {
        for (var i = 0; i < 10; i++)
        {
            using var failed = await SendAsync(AuthRequests.Native(HttpMethod.Post, Path, new { email, password = "wrong" }));
            failed.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        }
    }

    /// <summary>The 401 body without its per-request traceId, for comparing failures.</summary>
    private async Task<string> FailedBodyAsync(object body)
    {
        using var response = await SendAsync(AuthRequests.Native(HttpMethod.Post, Path, body));
        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        var json = await response.ReadJsonAsync();
        return JsonSerializer.Serialize(json.EnumerateObject()
            .Where(p => p.Name != "traceId")
            .ToDictionary(p => p.Name, p => p.Value));
    }

    private async Task<HttpStatusCode> MeStatusAsync(string accessToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/me");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await SendAsync(request);
        return response.StatusCode;
    }

    private async Task<RefreshTokenRevocationReason?> ReasonForCookieAsync(string cookiePair)
    {
        RefreshTokenFactory.TryHash(cookiePair["__Host-fp_rt=".Length..], out var hash).ShouldBeTrue();
        await using var db = postgres.CreateDbContext();
        return await db.RefreshTokens.Where(t => t.TokenHash == hash).Select(t => t.RevokedReason).SingleAsync(Ct);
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
}
