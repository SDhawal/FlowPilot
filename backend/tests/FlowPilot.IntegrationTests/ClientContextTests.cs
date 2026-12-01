using System.Net.Http.Json;
using System.Text.Json;
using FlowPilot.Api.ClientContext;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace FlowPilot.IntegrationTests;

/// <summary>
/// The proxy-trust rules through the real pipeline (forwarded headers included), plus fail-fast startup.
/// No database is needed.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ClientContextTests
{
    private const string UnreachableConnectionString =
        "Host=127.0.0.1;Port=1;Database=flowpilot;Username=x;Password=x;Timeout=2;Command Timeout=2";

    private const string ProxyOrigin = "https://flowpilot-64c.pages.dev";

    [Fact]
    public async Task Proxied_request_uses_the_verified_client_ip_not_the_connection()
    {
        var echo = await SendAsync(
            "Production",
            (ClientContextMiddleware.SecretHeader, ApiFactory.TestProxySecret),
            (ClientContextMiddleware.ClientIpHeader, "203.0.113.7"),
            (ClientContextMiddleware.ProxyOriginHeader, ProxyOrigin),
            ("X-Forwarded-For", "172.64.0.1")); // what Render appends: a Cloudflare egress address

        echo.GetProperty("isWebProxy").GetBoolean().ShouldBeTrue();
        echo.GetProperty("clientIp").GetString().ShouldBe("203.0.113.7");
        echo.GetProperty("proxyOrigin").GetString().ShouldBe(ProxyOrigin);
        echo.GetProperty("proxyHeadersSeen").GetInt32().ShouldBe(0);
    }

    [Fact]
    public async Task Direct_request_with_a_spoofed_ip_header_uses_the_forwarded_ip()
    {
        var echo = await SendAsync(
            "Production",
            (ClientContextMiddleware.ClientIpHeader, "198.51.100.1"),
            ("X-Forwarded-For", "203.0.113.9"));

        echo.GetProperty("isWebProxy").GetBoolean().ShouldBeFalse();
        echo.GetProperty("clientIp").GetString().ShouldBe("203.0.113.9");
        echo.GetProperty("proxyHeadersSeen").GetInt32().ShouldBe(0);
    }

    [Fact]
    public async Task Wrong_secret_is_treated_as_direct()
    {
        var echo = await SendAsync(
            "Production",
            (ClientContextMiddleware.SecretHeader, ProxyOptions.DevelopmentSharedSecret),
            (ClientContextMiddleware.ClientIpHeader, "198.51.100.1"),
            ("X-Forwarded-For", "203.0.113.9"));

        echo.GetProperty("isWebProxy").GetBoolean().ShouldBeFalse();
        echo.GetProperty("clientIp").GetString().ShouldBe("203.0.113.9");
    }

    [Fact]
    public async Task Development_trusts_the_committed_dev_proxy_value()
    {
        // In Development the committed value comes from appsettings.Development.json, as the dev proxy sends it.
        var echo = await SendAsync(
            "Development",
            new Dictionary<string, string?> { ["Proxy:SharedSecret"] = null },
            (ClientContextMiddleware.SecretHeader, ProxyOptions.DevelopmentSharedSecret),
            (ClientContextMiddleware.ClientIpHeader, "127.0.0.1"));

        echo.GetProperty("isWebProxy").GetBoolean().ShouldBeTrue();
        echo.GetProperty("clientIp").GetString().ShouldBe("127.0.0.1");
    }

    [Theory]
    [InlineData("")]
    [InlineData(ProxyOptions.DevelopmentSharedSecret)]
    public async Task Production_refuses_to_start_without_a_real_proxy_secret(string secret)
    {
        await using var factory = new ApiFactory(
            UnreachableConnectionString,
            new Dictionary<string, string?> { ["Proxy:SharedSecret"] = secret },
            environment: "Production");

        var ex = Should.Throw<Exception>(() => factory.CreateClient());

        Flatten(ex).ShouldContain(m => m.Contains("Proxy:SharedSecret", StringComparison.Ordinal));
    }

    private static async Task<JsonElement> SendAsync(string environment, params (string Name, string Value)[] headers) =>
        await SendAsync(environment, settings: null, headers);

    private static async Task<JsonElement> SendAsync(
        string environment, IReadOnlyDictionary<string, string?>? settings, params (string Name, string Value)[] headers)
    {
        await using var factory = new ApiFactory(UnreachableConnectionString, settings, environment)
            .WithWebHostBuilder(builder =>
                builder.ConfigureServices(services => services.AddSingleton<IStartupFilter, EchoClientContextFilter>()));
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, EchoClientContextFilter.Path);
        foreach (var (name, value) in headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
    }

    private static IEnumerable<string> Flatten(Exception ex)
    {
        for (var e = (Exception?)ex; e is not null; e = e.InnerException)
        {
            yield return e.Message;
            if (e is AggregateException aggregate)
            {
                foreach (var message in aggregate.InnerExceptions.SelectMany(Flatten))
                {
                    yield return message;
                }
            }
        }
    }

    // Appended after the app's own pipeline, so it sees what endpoints will see.
    private sealed class EchoClientContextFilter : IStartupFilter
    {
        public const string Path = "/__test/client-context";

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            next(app);
            app.Map(Path, branch => branch.Run(context =>
            {
                var feature = context.GetClientContext();
                return context.Response.WriteAsJsonAsync(new
                {
                    isWebProxy = feature.IsWebProxy,
                    clientIp = feature.ClientIp?.ToString(),
                    proxyOrigin = feature.ProxyOrigin,
                    proxyHeadersSeen = context.Request.Headers.Keys.Count(k => k.StartsWith("X-FlowPilot-", StringComparison.OrdinalIgnoreCase)),
                });
            }));
        };
    }
}
