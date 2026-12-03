using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace FlowPilot.IntegrationTests;

/// <summary>
/// TEMPORARY, with the endpoint it tests (removed in the client-IP fix PR). Proves the diagnostic shows the raw headers
/// as they arrived, before the forwarded-headers middleware consumed them, and that it's protected and undocumented.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ForwardingDiagnosticsTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>, IAsyncDisposable
{
    private const string Path = "/api/debug/forwarding";

    private readonly ApiFactory _factory = new(postgres.ConnectionString);

    private CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Requires_a_signed_in_caller()
    {
        using var client = AuthRequests.CreateClient(_factory);

        using var response = await client.GetAsync(Path, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Shows_the_raw_headers_and_what_the_api_made_of_them()
    {
        var accessToken = await RegisterAsync();
        using var request = new HttpRequestMessage(HttpMethod.Get, Path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Add("X-Forwarded-For", "198.51.100.9, 203.0.113.50");
        request.Headers.Add("CF-Connecting-IP", "192.0.2.1");
        request.Headers.Add("True-Client-IP", "192.0.2.2");

        using var client = AuthRequests.CreateClient(_factory);
        using var response = await client.SendAsync(request, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Headers.CacheControl?.NoStore.ShouldBeTrue();
        var report = await response.ReadJsonAsync();

        // Captured before UseForwardedHeaders consumed anything: both entries, left to right.
        report.GetProperty("xForwardedForEntries").EnumerateArray().Select(e => e.GetString())
            .ShouldBe(["198.51.100.9", "203.0.113.50"]);
        // Today's rule (ForwardLimit = 1): the right-most entry becomes the connection IP and the rate-limit key.
        report.GetProperty("connectionIpAfterForwarding").GetString().ShouldBe("203.0.113.50");
        report.GetProperty("rateLimitClientIp").GetString().ShouldBe("203.0.113.50");

        var raw = report.GetProperty("rawHeaders");
        Single(raw, "CF-Connecting-IP").ShouldBe("192.0.2.1");
        Single(raw, "True-Client-IP").ShouldBe("192.0.2.2");
        raw.GetProperty("X-Real-IP").ValueKind.ShouldBe(JsonValueKind.Null); // absent headers are shown as null
    }

    [Fact]
    public void Is_not_part_of_the_api_contract()
    {
        var endpoint = _factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Single(e => e.RoutePattern.RawText == Path);

        endpoint.Metadata.OfType<IExcludeFromDescriptionMetadata>().ShouldContain(m => m.ExcludeFromDescription);
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    private static string? Single(JsonElement raw, string header) =>
        raw.GetProperty(header).EnumerateArray().Single().GetString();

    private async Task<string> RegisterAsync()
    {
        using var client = AuthRequests.CreateClient(_factory);
        using var request = AuthRequests.Native(
            HttpMethod.Post, "/api/auth/register", new { email = $"diag-{Guid.NewGuid():N}@example.com", password = "correct horse battery" });
        using var response = await client.SendAsync(request, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await response.ReadJsonAsync()).GetProperty("accessToken").GetString()!;
    }
}
