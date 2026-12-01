using System.Net;
using FlowPilot.Api.ClientContext;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace FlowPilot.UnitTests.ClientContext;

public sealed class ClientContextMiddlewareTests
{
    private const string Secret = "c2VjcmV0LXNlY3JldC1zZWNyZXQtc2VjcmV0LXNlY3JldA=="; // 35 bytes
    private const string ProxyOrigin = "https://flowpilot-64c.pages.dev";
    private static readonly IPAddress ConnectionIp = IPAddress.Parse("10.0.0.9");

    private readonly CapturingLogger<ClientContextMiddleware> _logger = new();

    [Fact]
    public async Task Correct_secret_trusts_the_proxy_headers()
    {
        var (feature, headers) = await RunAsync(
            (ClientContextMiddleware.SecretHeader, Secret),
            (ClientContextMiddleware.ClientIpHeader, "203.0.113.7"),
            (ClientContextMiddleware.ProxyOriginHeader, ProxyOrigin));

        feature.IsWebProxy.ShouldBeTrue();
        feature.ClientIp.ShouldBe(IPAddress.Parse("203.0.113.7"));
        feature.ProxyOrigin.ShouldBe(ProxyOrigin);
        _logger.EventNames.ShouldBeEmpty();
        AssertProxyHeadersRemoved(headers);
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("203.0.113.7, 198.51.100.1")] // a list
    [InlineData("203.0.113.7:443")] // with a port
    [InlineData("1")] // IPAddress.TryParse would read this as 0.0.0.1
    [InlineData("203.0.113")] // and this as 203.0.0.113
    [InlineData("")]
    public async Task Correct_secret_with_a_bad_ip_keeps_web_mode_but_no_ip(string ip)
    {
        var (feature, _) = await RunAsync(
            (ClientContextMiddleware.SecretHeader, Secret),
            (ClientContextMiddleware.ClientIpHeader, ip));

        feature.IsWebProxy.ShouldBeTrue();
        feature.ClientIp.ShouldBeNull();
        _logger.EventNames.ShouldBe(["ProxyClientIpMissing"]);
    }

    [Fact]
    public async Task Correct_secret_without_an_ip_header_logs_the_fallback()
    {
        var (feature, _) = await RunAsync((ClientContextMiddleware.SecretHeader, Secret));

        feature.ClientIp.ShouldBeNull();
        _logger.EventNames.ShouldBe(["ProxyClientIpMissing"]);
    }

    [Theory]
    [InlineData("2001:db8::1", "2001:db8::1")]
    [InlineData("::ffff:203.0.113.7", "203.0.113.7")] // IPv4-mapped becomes plain IPv4: one client, one key
    public async Task Ipv6_is_accepted_and_mapped_ipv4_is_unwrapped(string header, string expected)
    {
        var (feature, _) = await RunAsync(
            (ClientContextMiddleware.SecretHeader, Secret),
            (ClientContextMiddleware.ClientIpHeader, header));

        feature.ClientIp.ShouldBe(IPAddress.Parse(expected));
    }

    [Theory]
    [InlineData("zq7-not-our-secret")] // distinctive, so the "never logged" check is meaningful
    [InlineData(Secret + "x")]
    [InlineData("c2VjcmV0")] // a prefix of nothing, just short
    public async Task Wrong_secret_ignores_proxy_headers_and_logs_once(string secret)
    {
        var (feature, headers) = await RunAsync(
            (ClientContextMiddleware.SecretHeader, secret),
            (ClientContextMiddleware.ClientIpHeader, "198.51.100.1"),
            (ClientContextMiddleware.ProxyOriginHeader, ProxyOrigin));

        feature.IsWebProxy.ShouldBeFalse();
        feature.ClientIp.ShouldBe(ConnectionIp);
        feature.ProxyOrigin.ShouldBeNull();
        _logger.EventNames.ShouldBe(["ProxySecretMismatch"]);
        _logger.Messages.ShouldAllBe(m => !m.Contains(secret) && !m.Contains("198.51.100.1"));
        AssertProxyHeadersRemoved(headers);
    }

    [Fact]
    public async Task No_secret_is_a_direct_request_and_logs_nothing()
    {
        var (feature, headers) = await RunAsync(
            (ClientContextMiddleware.ClientIpHeader, "198.51.100.1"),
            (ClientContextMiddleware.ProxyOriginHeader, ProxyOrigin));

        feature.IsWebProxy.ShouldBeFalse();
        feature.ClientIp.ShouldBe(ConnectionIp);
        feature.ProxyOrigin.ShouldBeNull();
        _logger.EventNames.ShouldBeEmpty();
        AssertProxyHeadersRemoved(headers);
    }

    [Fact]
    public async Task Two_secret_values_are_not_trusted()
    {
        var context = NewContext();
        context.Request.Headers[ClientContextMiddleware.SecretHeader] = new[] { Secret, Secret };

        var feature = await InvokeAsync(context);

        feature.IsWebProxy.ShouldBeFalse();
    }

    private async Task<(IClientContextFeature Feature, IHeaderDictionary Headers)> RunAsync(params (string Name, string Value)[] headers)
    {
        var context = NewContext();
        foreach (var (name, value) in headers)
        {
            context.Request.Headers[name] = value;
        }

        return (await InvokeAsync(context), context.Request.Headers);
    }

    private async Task<IClientContextFeature> InvokeAsync(HttpContext context)
    {
        IClientContextFeature? seen = null;
        var middleware = new ClientContextMiddleware(
            next: ctx =>
            {
                seen = ctx.GetClientContext();
                return Task.CompletedTask;
            },
            Options.Create(new ProxyOptions { SharedSecret = Secret }),
            _logger);

        await middleware.InvokeAsync(context);
        return seen.ShouldNotBeNull();
    }

    private static DefaultHttpContext NewContext()
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = ConnectionIp;
        return context;
    }

    private static void AssertProxyHeadersRemoved(IHeaderDictionary headers)
    {
        headers.ContainsKey(ClientContextMiddleware.SecretHeader).ShouldBeFalse();
        headers.ContainsKey(ClientContextMiddleware.ClientIpHeader).ShouldBeFalse();
        headers.ContainsKey(ClientContextMiddleware.ProxyOriginHeader).ShouldBeFalse();
    }
}

/// <summary>Records event names and rendered messages, so tests can check what was logged and that no value leaked.</summary>
internal sealed class CapturingLogger<T> : ILogger<T>
{
    public List<string> EventNames { get; } = [];

    public List<string> Messages { get; } = [];

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        EventNames.Add(eventId.Name ?? eventId.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Messages.Add(formatter(state, exception));
    }
}
