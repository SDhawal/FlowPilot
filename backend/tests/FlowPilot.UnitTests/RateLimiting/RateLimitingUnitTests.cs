using System.Net;
using FlowPilot.Api.ClientContext;
using FlowPilot.Api.RateLimiting;

namespace FlowPilot.UnitTests.RateLimiting;

public sealed class ClientPartitionKeyTests
{
    [Fact]
    public void Ipv4_is_its_own_bucket()
    {
        Key("203.0.113.7").ShouldBe("203.0.113.7");
        Key("203.0.113.8").ShouldNotBe(Key("203.0.113.7"));
    }

    [Fact]
    public void Ipv6_addresses_in_one_slash_64_share_a_bucket()
    {
        // A customer can pick any of 2^64 addresses in their /64; per-address limits would be no limit.
        Key("2001:db8:1:2::1").ShouldBe(Key("2001:db8:1:2:ffff:ffff:ffff:ffff"));
        Key("2001:db8:1:2::1").ShouldBe("v6:20010db800010002::/64");
    }

    [Fact]
    public void Different_ipv6_prefixes_are_different_buckets()
    {
        Key("2001:db8:1:2::1").ShouldNotBe(Key("2001:db8:1:3::1"));
    }

    [Fact]
    public void Ipv4_mapped_ipv6_counts_as_the_ipv4_address()
    {
        Key("::ffff:203.0.113.7").ShouldBe("203.0.113.7");
    }

    [Fact]
    public void Missing_ips_fall_into_shared_buckets()
    {
        ClientPartitionKey.For(new Context(null, IsWebProxy: true)).ShouldBe("proxy-unknown");
        ClientPartitionKey.For(new Context(null, IsWebProxy: false)).ShouldBe("unknown");
    }

    private static string Key(string ip) => ClientPartitionKey.For(new Context(IPAddress.Parse(ip), IsWebProxy: false));

    private sealed record Context(IPAddress? ClientIp, bool IsWebProxy, string? ProxyOrigin = null) : IClientContextFeature;
}

public sealed class RateLimitingOptionsValidatorTests
{
    private readonly RateLimitingOptionsValidator _validator = new();

    [Fact]
    public void Defaults_are_valid_and_match_the_spec()
    {
        var options = new RateLimitingOptions();

        _validator.Validate(null, options).Succeeded.ShouldBeTrue();
        (options.Login.PermitLimit, options.Login.WindowSeconds, options.Login.SegmentsPerWindow).ShouldBe((10, 300, 5));
        (options.Register.PermitLimit, options.Register.WindowSeconds).ShouldBe((5, 3600));
        (options.Session.PermitLimit, options.Session.WindowSeconds, options.Session.SegmentsPerWindow).ShouldBe((60, 300, 5));
    }

    [Theory]
    [InlineData(0, 300, 5, "RateLimiting:Login:PermitLimit")]
    [InlineData(10, 0, 1, "RateLimiting:Login:WindowSeconds")]
    [InlineData(10, 300, 0, "RateLimiting:Login:SegmentsPerWindow")]
    [InlineData(10, 3, 5, "RateLimiting:Login:SegmentsPerWindow")]
    public void Nonsense_limits_fail_naming_the_setting(int permits, int seconds, int segments, string setting)
    {
        var options = new RateLimitingOptions
        {
            Login = new RateLimitingOptions.LimitOptions { PermitLimit = permits, WindowSeconds = seconds, SegmentsPerWindow = segments },
        };

        var result = _validator.Validate(null, options);

        result.Failed.ShouldBeTrue();
        result.FailureMessage.ShouldContain(setting);
    }
}
