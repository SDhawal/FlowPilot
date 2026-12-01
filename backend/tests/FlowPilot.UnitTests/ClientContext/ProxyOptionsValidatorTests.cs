using System.Security.Cryptography;
using FlowPilot.Api.ClientContext;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace FlowPilot.UnitTests.ClientContext;

public sealed class ProxyOptionsValidatorTests
{
    private static readonly string RealSecret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    [Theory]
    [InlineData("Production")]
    [InlineData("Development")]
    [InlineData("Testing")]
    public void A_real_secret_is_valid_everywhere(string environment)
    {
        Validate(environment, RealSecret).Succeeded.ShouldBeTrue();
    }

    [Theory]
    [InlineData("")]
    [InlineData("not base64!")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA==")] // 31 bytes
    public void Missing_or_short_secrets_fail_without_echoing_the_value(string secret)
    {
        var result = Validate("Production", secret);

        result.Failed.ShouldBeTrue();
        result.FailureMessage.ShouldContain("Proxy:SharedSecret");
        if (secret.Length > 0)
        {
            result.FailureMessage.ShouldNotContain(secret);
        }
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Testing")]
    [InlineData("Staging")]
    public void The_committed_development_value_is_refused_outside_development(string environment)
    {
        var result = Validate(environment, ProxyOptions.DevelopmentSharedSecret);

        result.Failed.ShouldBeTrue();
        result.FailureMessage.ShouldContain("Development value");
        result.FailureMessage.ShouldNotContain(ProxyOptions.DevelopmentSharedSecret);
    }

    [Fact]
    public void The_committed_development_value_works_in_development()
    {
        Validate("Development", ProxyOptions.DevelopmentSharedSecret).Succeeded.ShouldBeTrue();
    }

    private static Microsoft.Extensions.Options.ValidateOptionsResult Validate(string environment, string secret) =>
        new ProxyOptionsValidator(new FakeHostEnvironment(environment))
            .Validate(null, new ProxyOptions { SharedSecret = secret });

    private sealed class FakeHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;

        public string ApplicationName { get; set; } = "FlowPilot.Tests";

        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
