using System.Net;
using System.Net.Http.Headers;
using FlowPilot.Api.ClientContext;

namespace FlowPilot.IntegrationTests;

/// <summary>
/// The auth rate limits through the real pipeline (docs/features/auth.md §4.12, §8.3), with limits lowered so a
/// test can reach them. Each test gets its own factory, so counters never leak between tests.
/// </summary>
[Trait("Category", "Integration")]
public sealed class RateLimitingTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string Password = "correct horse battery";

    private CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Login_over_the_limit_is_429_problem_details()
    {
        await using var factory = Factory(login: 3);

        var statuses = await SendManyAsync(factory, 3, _ => Direct(Login(), "198.51.100.1"));

        statuses.ShouldAllBe(s => s == HttpStatusCode.Unauthorized); // wrong password, but counted
        using var limited = await SendAsync(factory, Direct(Login(), "198.51.100.1"));
        limited.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        limited.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");
        var problem = await limited.ReadJsonAsync();
        problem.GetProperty("status").GetInt32().ShouldBe(429);
        problem.GetProperty("title").GetString().ShouldBe("Too many attempts");
        // .NET's sliding-window limiter gives no RetryAfter on a rejected lease; we send the whole window (300 s),
        // an upper bound: by then every earlier attempt has slid out, so waiting it out always succeeds.
        limited.Headers.RetryAfter.ShouldNotBeNull().Delta.ShouldBe(TimeSpan.FromSeconds(300));
    }

    [Fact]
    public async Task Fixed_window_429_carries_retry_after_in_whole_seconds()
    {
        await using var factory = Factory(register: 1);
        (await SendAsync(factory, Direct(Register(), "198.51.100.1"))).Dispose();

        using var limited = await SendAsync(factory, Direct(Register(), "198.51.100.1"));

        limited.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        var retryAfter = limited.Headers.RetryAfter.ShouldNotBeNull().Delta.ShouldNotBeNull();
        retryAfter.TotalSeconds.ShouldBeInRange(1, 3600);
        retryAfter.TotalSeconds.ShouldBe(Math.Floor(retryAfter.TotalSeconds)); // whole seconds
    }

    [Fact]
    public async Task Each_client_ip_has_its_own_bucket()
    {
        await using var factory = Factory(login: 2);
        await SendManyAsync(factory, 3, _ => Direct(Login(), "198.51.100.1"));

        using var other = await SendAsync(factory, Direct(Login(), "198.51.100.2"));

        other.StatusCode.ShouldBe(HttpStatusCode.Unauthorized); // not limited
    }

    [Fact]
    public async Task A_spoofed_client_ip_header_does_not_buy_a_fresh_bucket()
    {
        await using var factory = Factory(login: 3);

        // Direct to the API (no proxy secret) with a different made-up IP each time: all share one bucket,
        // keyed by the connection's forwarded IP.
        var statuses = await SendManyAsync(factory, 5, i =>
        {
            var request = Direct(Login(), "198.51.100.1");
            request.Headers.Add(ClientContextMiddleware.ClientIpHeader, $"203.0.113.{i}");
            return request;
        });

        statuses.Count(s => s == HttpStatusCode.TooManyRequests).ShouldBe(2);
    }

    [Fact]
    public async Task A_wrong_proxy_secret_does_not_buy_a_fresh_bucket_either()
    {
        await using var factory = Factory(login: 3);

        var statuses = await SendManyAsync(factory, 5, i =>
        {
            var request = Direct(Login(), "198.51.100.1");
            request.Headers.Add(ClientContextMiddleware.SecretHeader, "zq7-not-our-secret");
            request.Headers.Add(ClientContextMiddleware.ClientIpHeader, $"203.0.113.{i}");
            return request;
        });

        statuses.Count(s => s == HttpStatusCode.TooManyRequests).ShouldBe(2);
    }

    [Fact]
    public async Task Through_the_proxy_each_browser_ip_gets_its_own_bucket()
    {
        // All arrive from one Cloudflare address; only the verified header tells users apart.
        await using var factory = Factory(login: 2);

        var statuses = await SendManyAsync(factory, 6, i =>
            Direct(AuthRequests.Web(HttpMethod.Post, "/api/auth/login", WrongCredentials, clientIp: $"203.0.113.{i}"), "172.64.0.1"));

        statuses.ShouldAllBe(s => s == HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Ipv6_clients_in_one_slash_64_share_a_bucket()
    {
        await using var factory = Factory(login: 2);

        var statuses = await SendManyAsync(factory, 3, i =>
            Direct(AuthRequests.Web(HttpMethod.Post, "/api/auth/login", WrongCredentials, clientIp: $"2001:db8:1:2::{i + 1}"), "172.64.0.1"));

        statuses[2].ShouldBe(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task Register_has_its_own_stricter_bucket()
    {
        await using var factory = Factory(register: 2);

        var statuses = await SendManyAsync(factory, 3, _ =>
            Direct(AuthRequests.Native(HttpMethod.Post, "/api/auth/register", new { email = NewEmail(), password = Password }), "198.51.100.1"));

        statuses.ShouldBe([HttpStatusCode.Created, HttpStatusCode.Created, HttpStatusCode.TooManyRequests]);
        using var login = await SendAsync(factory, Direct(Login(), "198.51.100.1"));
        login.StatusCode.ShouldBe(HttpStatusCode.Unauthorized); // sign-in isn't affected
    }

    [Fact]
    public async Task Refresh_and_logout_share_one_session_bucket()
    {
        await using var factory = Factory(session: 3);

        using var a = await SendAsync(factory, Direct(Refresh(), "198.51.100.1"));
        using var b = await SendAsync(factory, Direct(Logout(), "198.51.100.1"));
        using var c = await SendAsync(factory, Direct(Refresh(), "198.51.100.1"));
        using var d = await SendAsync(factory, Direct(Logout(), "198.51.100.1"));

        d.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task Authenticated_endpoints_are_not_rate_limited()
    {
        await using var factory = Factory(login: 1, session: 1, register: 1);
        using var registered = await SendAsync(
            factory, Direct(AuthRequests.Native(HttpMethod.Post, "/api/auth/register", new { email = NewEmail(), password = Password }), "198.51.100.1"));
        var access = (await registered.ReadJsonAsync()).GetProperty("accessToken").GetString()!;

        for (var i = 0; i < 5; i++)
        {
            using var me = new HttpRequestMessage(HttpMethod.Get, "/api/me");
            me.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
            using var response = await SendAsync(factory, Direct(me, "198.51.100.1"));
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
        }
    }

    private static readonly object WrongCredentials = new { email = "nobody@example.com", password = "wrong" };

    private static HttpRequestMessage Login() => AuthRequests.Native(HttpMethod.Post, "/api/auth/login", WrongCredentials);

    private static HttpRequestMessage Register() =>
        AuthRequests.Native(HttpMethod.Post, "/api/auth/register", new { email = NewEmail(), password = Password });

    private static HttpRequestMessage Refresh() => AuthRequests.Native(HttpMethod.Post, "/api/auth/refresh", new { refreshToken = "junk" });

    private static HttpRequestMessage Logout() => AuthRequests.Native(HttpMethod.Post, "/api/auth/logout", new { refreshToken = "junk" });

    /// <summary>As Render delivers it: the connecting IP in the right-most X-Forwarded-For entry.</summary>
    private static HttpRequestMessage Direct(HttpRequestMessage request, string connectingIp)
    {
        request.Headers.Add("X-Forwarded-For", connectingIp);
        return request;
    }

    private ApiFactory Factory(int login = 1000, int register = 1000, int session = 1000) =>
        new(postgres.ConnectionString, new Dictionary<string, string?>
        {
            ["RateLimiting:Login:PermitLimit"] = login.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["RateLimiting:Register:PermitLimit"] = register.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["RateLimiting:Session:PermitLimit"] = session.ToString(System.Globalization.CultureInfo.InvariantCulture),
        });

    private async Task<HttpStatusCode[]> SendManyAsync(ApiFactory factory, int count, Func<int, HttpRequestMessage> build)
    {
        var statuses = new HttpStatusCode[count];
        for (var i = 0; i < count; i++)
        {
            using var response = await SendAsync(factory, build(i));
            statuses[i] = response.StatusCode;
        }

        return statuses;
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
