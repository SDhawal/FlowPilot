using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace FlowPilot.IntegrationTests;

public sealed class ApiFactory(
    string connectionString,
    IReadOnlyDictionary<string, string?>? settings = null,
    string environment = "Testing") : WebApplicationFactory<Program>
{
    public static readonly string TestSigningKey = Convert.ToBase64String(Enumerable.Repeat((byte)1, 32).ToArray());

    /// <summary>Test-only proxy secret (32 bytes of 0x02): what a test "proxy" sends to be trusted.</summary>
    public static readonly string TestProxySecret = Convert.ToBase64String(Enumerable.Repeat((byte)2, 32).ToArray());

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(environment);
        builder.ConfigureAppConfiguration((_, config) =>
        {
            var values = new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = connectionString,
                // Test-only key (32 bytes of 0x01), so every environment the tests use starts. Overridable.
                ["Jwt:SigningKey"] = TestSigningKey,
                ["Proxy:SharedSecret"] = TestProxySecret,
                ["RefreshTokens:CleanupIntervalHours"] = "0",
                // Most tests share one client IP; real limits would make them trip over each other.
                // RateLimitingTests lower these on purpose.
                ["RateLimiting:Login:PermitLimit"] = "100000",
                ["RateLimiting:Register:PermitLimit"] = "100000",
                ["RateLimiting:Session:PermitLimit"] = "100000",
            };
            // A null override removes the test default, so the environment's appsettings value applies.
            foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
            {
                if (value is null)
                {
                    values.Remove(key);
                }
                else
                {
                    values[key] = value;
                }
            }

            config.AddInMemoryCollection(values);
        });
    }
}
