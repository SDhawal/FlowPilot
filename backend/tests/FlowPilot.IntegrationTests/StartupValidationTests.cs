namespace FlowPilot.IntegrationTests;

/// <summary>
/// Outside Development the API refuses to start without real secrets (docs/features/auth.md §2, §4.14), so a
/// missing variable on Render fails the health check and Render keeps the previous version.
/// </summary>
[Trait("Category", "Integration")]
public sealed class StartupValidationTests
{
    private const string UnreachableConnectionString =
        "Host=127.0.0.1;Port=1;Database=flowpilot;Username=x;Password=x;Timeout=2;Command Timeout=2";

    [Theory]
    [InlineData("")]
    [InlineData("dG9vLXNob3J0")] // valid base64, 9 bytes
    public async Task Production_refuses_to_start_without_a_valid_signing_key(string key)
    {
        await using var factory = new ApiFactory(
            UnreachableConnectionString,
            new Dictionary<string, string?> { ["Jwt:SigningKey"] = key },
            environment: "Production");

        var ex = Should.Throw<Exception>(() => factory.CreateClient());

        var messages = Flatten(ex).ToList();
        messages.ShouldContain(m => m.Contains("Jwt:SigningKey", StringComparison.Ordinal));
        if (key.Length > 0)
        {
            messages.ShouldAllBe(m => !m.Contains(key, StringComparison.Ordinal)); // never the value
        }
    }

    [Fact]
    public async Task Development_starts_without_a_signing_key()
    {
        await using var factory = new ApiFactory(
            UnreachableConnectionString,
            new Dictionary<string, string?> { ["Jwt:SigningKey"] = "", ["Proxy:SharedSecret"] = null },
            environment: "Development");
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/health/live", TestContext.Current.CancellationToken);

        response.IsSuccessStatusCode.ShouldBeTrue();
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
}
