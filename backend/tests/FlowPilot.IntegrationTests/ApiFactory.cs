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
                ["RefreshTokens:CleanupIntervalHours"] = "0",
            };
            foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
            {
                values[key] = value;
            }

            config.AddInMemoryCollection(values);
        });
    }
}
