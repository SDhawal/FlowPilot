using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace FlowPilot.IntegrationTests;

/// <summary>
/// Secure by default, enforced: every <c>/api</c> endpoint must require authorization, except an explicit
/// allowlist of anonymous ones (docs/features/auth.md §4.9). A new endpoint that forgets the requirement, or an
/// <c>AllowAnonymous</c> added to a group, fails here instead of shipping.
/// </summary>
[Trait("Category", "Integration")]
public sealed class EndpointAuthorizationGuardTests
{
    private const string UnreachableConnectionString =
        "Host=127.0.0.1;Port=1;Database=flowpilot;Username=x;Password=x;Timeout=2;Command Timeout=2";

    /// <summary>Method + route of every endpoint that may be anonymous. Grows in PR A tasks 10–13.</summary>
    private static readonly HashSet<string> AnonymousAllowlist = new(StringComparer.Ordinal)
    {
        "POST /api/auth/register",
        "POST /api/auth/login",
        "POST /api/auth/refresh",
        "POST /api/auth/logout",

        // Deliberately absent: "POST /api/auth/logout-all" must require a valid access token.
    };

    [Fact]
    public async Task Every_api_endpoint_requires_authorization_unless_allowlisted()
    {
        await using var factory = new ApiFactory(UnreachableConnectionString);
        var endpoints = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>();

        var apiEndpoints = endpoints
            .Where(e => e.RoutePattern.RawText?.StartsWith("/api", StringComparison.Ordinal) == true)
            .ToList();

        apiEndpoints.ShouldNotBeEmpty(); // the scan itself must see endpoints, or it proves nothing

        var unprotected = apiEndpoints
            .Where(e => !e.Metadata.OfType<IAuthorizeData>().Any() || e.Metadata.OfType<IAllowAnonymous>().Any())
            .Select(Describe)
            .Where(d => !AnonymousAllowlist.Contains(d))
            .ToList();

        unprotected.ShouldBeEmpty("These /api endpoints don't require authorization: " + string.Join(", ", unprotected));
    }

    private static string Describe(RouteEndpoint endpoint)
    {
        var methods = endpoint.Metadata.OfType<HttpMethodMetadata>().FirstOrDefault()?.HttpMethods ?? ["*"];
        return string.Join("|", methods) + " " + endpoint.RoutePattern.RawText;
    }
}
