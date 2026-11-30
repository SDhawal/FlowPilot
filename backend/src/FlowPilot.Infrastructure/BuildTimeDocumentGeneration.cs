using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace FlowPilot.Infrastructure;

/// <summary>
/// Detects the build-time OpenAPI generator, which starts the app (in Production, without secrets) only to read
/// its endpoints. ASP.NET Core documents this check for skipping startup work that needs real configuration.
/// </summary>
public static class BuildTimeDocumentGeneration
{
    private const string GeneratorAssembly = "GetDocument.Insider";

    public static bool IsActive { get; } =
        string.Equals(Assembly.GetEntryAssembly()?.GetName().Name, GeneratorAssembly, StringComparison.Ordinal);

    /// <summary>
    /// <c>ValidateOnStart</c> for every real run: a bad secret stops the app at startup. Skipped only for the
    /// build-time generator, which has no secrets (locally or in CI) and never serves a request.
    /// </summary>
    public static OptionsBuilder<TOptions> ValidateOnStartOutsideDocumentGeneration<TOptions>(this OptionsBuilder<TOptions> builder)
        where TOptions : class
    {
        ArgumentNullException.ThrowIfNull(builder);
        return IsActive ? builder : builder.ValidateOnStart();
    }
}
