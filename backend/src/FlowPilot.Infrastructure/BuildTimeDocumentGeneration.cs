using System.Reflection;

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
}
