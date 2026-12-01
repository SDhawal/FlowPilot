using System.Net;
using FlowPilot.Api.Auth;
using FlowPilot.Api.ClientContext;
using FlowPilot.Application.Auth;
using FlowPilot.UnitTests.ClientContext;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace FlowPilot.UnitTests.Auth;

public sealed class AuthTransportTests
{
    private const string ProxyOrigin = "https://flowpilot-64c.pages.dev";
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 9, 0, 0, TimeSpan.Zero);

    private readonly CapturingLogger<AuthTransport> _logger = new();
    private readonly AuthTransport _transport;

    public AuthTransportTests()
    {
        _transport = new AuthTransport(NewCookie(), _logger);
    }

    // --- Mode table (§4.1) ---

    [Fact]
    public void Proxied_request_with_header_and_matching_origin_is_web()
    {
        var context = WebRequest();

        _transport.Resolve(context).Value.ShouldBe(TransportMode.Web);
        _logger.EventNames.ShouldBeEmpty();
    }

    [Fact]
    public void Direct_request_is_native()
    {
        var context = DirectRequest();

        _transport.Resolve(context).Value.ShouldBe(TransportMode.Native);
    }

    [Fact]
    public void Direct_request_claiming_web_is_rejected_so_a_broken_proxy_fails_closed()
    {
        var context = DirectRequest();
        context.Request.Headers[AuthTransport.ClientHeader] = "web";

        AssertRejected(context, "WebWithoutProxy");
    }

    // --- CSRF checks in web mode (§4.11) ---

    [Theory]
    [InlineData(null)]
    [InlineData("mobile")]
    [InlineData("WEB")] // exact value only
    public void Web_mode_needs_the_client_header(string? header)
    {
        var context = WebRequest(clientHeader: header);

        AssertRejected(context, "MissingClientHeader");
    }

    [Fact]
    public void Web_mode_needs_an_origin()
    {
        var context = WebRequest(origin: null);

        AssertRejected(context, "MissingOrigin");
    }

    [Theory]
    [InlineData("https://evil.example")]
    [InlineData("https://abc123.flowpilot-64c.pages.dev")] // a preview is same-site but a different origin
    [InlineData("null")]
    public void Web_mode_needs_the_origin_to_match_the_proxy(string origin)
    {
        var context = WebRequest(origin: origin);

        AssertRejected(context, "OriginMismatch");
    }

    [Fact]
    public void Web_mode_without_a_proxy_origin_is_rejected()
    {
        var context = WebRequest(proxyOrigin: null);

        AssertRejected(context, "MissingProxyOrigin");
    }

    // --- Moving the token (§4.1) ---

    [Fact]
    public void Web_reads_only_the_cookie_and_ignores_a_body_token()
    {
        var context = WebRequest();
        context.Request.Headers.Cookie = "__Host-fp_rt=from-cookie";

        _transport.ReadRefreshToken(context, TransportMode.Web, bodyToken: "from-body").ShouldBe("from-cookie");
    }

    [Fact]
    public void Native_reads_only_the_body_and_never_the_cookie()
    {
        var context = DirectRequest();
        context.Request.Headers.Cookie = "__Host-fp_rt=from-cookie";

        _transport.ReadRefreshToken(context, TransportMode.Native, bodyToken: null).ShouldBeNull();
        _transport.ReadRefreshToken(context, TransportMode.Native, bodyToken: "from-body").ShouldBe("from-body");
    }

    [Fact]
    public void Web_delivery_sets_the_cookie_and_keeps_the_body_empty()
    {
        var context = WebRequest();

        var body = _transport.DeliverRefreshToken(context, TransportMode.Web, "tok", Now.AddDays(14));

        body.ShouldBeNull();
        context.Response.Headers.SetCookie.ToString().ShouldStartWith("__Host-fp_rt=tok;");
    }

    [Fact]
    public void Native_delivery_returns_the_token_and_sets_no_cookie()
    {
        var context = DirectRequest();

        var body = _transport.DeliverRefreshToken(context, TransportMode.Native, "tok", Now.AddDays(14));

        body.ShouldBe("tok");
        context.Response.Headers.SetCookie.Count.ShouldBe(0);
    }

    [Fact]
    public void Clearing_touches_the_cookie_only_in_web_mode()
    {
        var web = WebRequest();
        var native = DirectRequest();

        _transport.ClearRefreshToken(web, TransportMode.Web);
        _transport.ClearRefreshToken(native, TransportMode.Native);

        web.Response.Headers.SetCookie.ToString().ShouldContain("max-age=0", Case.Insensitive);
        native.Response.Headers.SetCookie.Count.ShouldBe(0);
    }

    internal static RefreshCookie NewCookie(AuthCookieOptions? options = null) =>
        new(Options.Create(options ?? new AuthCookieOptions()), new FakeTimeProvider(Now));

    private void AssertRejected(HttpContext context, string reason)
    {
        _transport.Resolve(context).Error.ShouldBeSameAs(AuthErrors.RequestRejected);
        _logger.EventNames.ShouldBe(["CsrfCheckFailed"]);
        _logger.Messages.ShouldHaveSingleItem().ShouldContain(reason);
    }

    private static DefaultHttpContext WebRequest(
        string? clientHeader = "web", string? origin = ProxyOrigin, string? proxyOrigin = ProxyOrigin)
    {
        var context = new DefaultHttpContext();
        context.Features.Set<IClientContextFeature>(new TestClientContext(IPAddress.Loopback, true, proxyOrigin));
        if (clientHeader is not null)
        {
            context.Request.Headers[AuthTransport.ClientHeader] = clientHeader;
        }

        if (origin is not null)
        {
            context.Request.Headers.Origin = origin;
        }

        return context;
    }

    private static DefaultHttpContext DirectRequest()
    {
        var context = new DefaultHttpContext();
        context.Features.Set<IClientContextFeature>(new TestClientContext(IPAddress.Loopback, false, null));
        return context;
    }

    private sealed record TestClientContext(IPAddress? ClientIp, bool IsWebProxy, string? ProxyOrigin) : IClientContextFeature;
}

public sealed class RefreshCookieTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Written_cookie_has_exactly_the_specified_attributes()
    {
        var context = new DefaultHttpContext();

        AuthTransportTests.NewCookie().Write(context.Response, "tok", Now.AddDays(14));

        var header = context.Response.Headers.SetCookie.ToString();
        var parts = header.Split("; ").Select(p => p.ToLowerInvariant()).ToList();
        parts[0].ShouldBe("__host-fp_rt=tok");
        parts.ShouldContain($"max-age={(int)TimeSpan.FromDays(14).TotalSeconds}");
        parts.ShouldContain("path=/");
        parts.ShouldContain("secure");
        parts.ShouldContain("httponly");
        parts.ShouldContain("samesite=strict");
        parts.ShouldNotContain(p => p.StartsWith("domain=", StringComparison.Ordinal)); // __Host- forbids Domain
        parts.ShouldNotContain(p => p.StartsWith("expires=", StringComparison.Ordinal));
    }

    [Fact]
    public void Cleared_cookie_keeps_the_flags_with_an_empty_value_and_max_age_zero()
    {
        var context = new DefaultHttpContext();

        AuthTransportTests.NewCookie().Clear(context.Response);

        var parts = context.Response.Headers.SetCookie.ToString().Split("; ").Select(p => p.ToLowerInvariant()).ToList();
        parts[0].ShouldBe("__host-fp_rt=");
        parts.ShouldContain("max-age=0");
        parts.ShouldContain("path=/");
        parts.ShouldContain("secure");
        parts.ShouldContain("samesite=strict");
    }

    [Fact]
    public void An_already_expired_time_writes_max_age_zero_not_negative()
    {
        var context = new DefaultHttpContext();

        AuthTransportTests.NewCookie().Write(context.Response, "tok", Now.AddSeconds(-5));

        context.Response.Headers.SetCookie.ToString().ShouldContain("max-age=0", Case.Insensitive);
    }

    [Fact]
    public void Reads_only_its_own_cookie()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers.Cookie = "other=x; __Host-fp_rt=tok";

        AuthTransportTests.NewCookie().Read(context.Request).ShouldBe("tok");
    }
}

public sealed class AuthCookieOptionsValidatorTests
{
    [Theory]
    [InlineData("Production")]
    [InlineData("Development")]
    public void Defaults_are_valid(string environment)
    {
        Validate(environment, new AuthCookieOptions()).Succeeded.ShouldBeTrue();
    }

    [Theory]
    [InlineData("fp_rt", true)] // no prefix
    [InlineData("__Secure-fp_rt", true)] // weaker prefix: allows Domain, so a preview could toss a cookie
    [InlineData("__Host-fp_rt", false)] // not Secure
    public void Production_requires_the_host_prefix_and_secure(string name, bool secure)
    {
        Validate("Production", new AuthCookieOptions { Name = name, Secure = secure }).Failed.ShouldBeTrue();
    }

    [Fact]
    public void Development_may_use_the_localhost_fallback()
    {
        Validate("Development", new AuthCookieOptions { Name = "fp_rt_dev", Secure = false }).Succeeded.ShouldBeTrue();
    }

    [Fact]
    public void A_host_cookie_without_secure_is_refused_even_in_development()
    {
        Validate("Development", new AuthCookieOptions { Name = "__Host-fp_rt", Secure = false }).Failed.ShouldBeTrue();
    }

    private static Microsoft.Extensions.Options.ValidateOptionsResult Validate(string environment, AuthCookieOptions options) =>
        new AuthCookieOptionsValidator(new Env(environment)).Validate(null, options);

    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;

        public string ApplicationName { get; set; } = "FlowPilot.Tests";

        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
