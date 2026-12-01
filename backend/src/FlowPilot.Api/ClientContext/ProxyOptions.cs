namespace FlowPilot.Api.ClientContext;

/// <summary>
/// Trust settings for the web proxy (<c>Proxy</c> config section, docs/features/auth.md §4.10).
/// <see cref="SharedSecret"/> is <c>Proxy__SharedSecret</c> on Render and <c>PROXY_SHARED_SECRET</c> on Pages.
/// </summary>
public sealed class ProxyOptions
{
    public const string SectionName = "Proxy";
    public const int MinSecretBytes = 32;

    /// <summary>
    /// The value committed in <c>appsettings.Development.json</c> and sent by the local dev proxy.
    /// <b>Not a secret</b>, which is exactly why every other environment must refuse it.
    /// </summary>
    public const string DevelopmentSharedSecret = "Vm1ruICN3/0+egbtAbBYmJYlMpIfWxbgLIU4OarH2qg=";

    /// <summary>Base64 of at least 32 random bytes.</summary>
    public string SharedSecret { get; set; } = string.Empty;

    /// <summary>Whether <see cref="SharedSecret"/> is valid base64 of at least <see cref="MinSecretBytes"/> bytes.</summary>
    public bool HasValidSecret()
    {
        if (string.IsNullOrWhiteSpace(SharedSecret))
        {
            return false;
        }

        var buffer = new byte[SharedSecret.Length];
        return Convert.TryFromBase64String(SharedSecret, buffer, out var written) && written >= MinSecretBytes;
    }
}
