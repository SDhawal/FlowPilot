namespace FlowPilot.Infrastructure.Auth;

/// <summary>Access-token settings (<c>Jwt</c> config section, docs/features/auth.md §4.14).</summary>
/// <remarks><see cref="SigningKey"/> is a secret: user-secrets locally, <c>Jwt__SigningKey</c> on Render, never in git.</remarks>
public sealed class JwtOptions
{
    public const string SectionName = "Jwt";
    public const int MinSigningKeyBytes = 32;

    public string Issuer { get; set; } = string.Empty;

    public string Audience { get; set; } = string.Empty;

    public int AccessTokenMinutes { get; set; } = 15;

    /// <summary>Base64 of at least 32 random bytes (256 bits: the HS256 key size).</summary>
    public string SigningKey { get; set; } = string.Empty;

    public TimeSpan AccessTokenLifetime => TimeSpan.FromMinutes(AccessTokenMinutes);

    /// <summary>The key bytes, or <c>null</c> when the value isn't valid base64 of at least <see cref="MinSigningKeyBytes"/> bytes.</summary>
    public byte[]? TryDecodeSigningKey()
    {
        if (string.IsNullOrWhiteSpace(SigningKey))
        {
            return null;
        }

        var buffer = new byte[SigningKey.Length]; // base64 always decodes to fewer bytes than characters
        return Convert.TryFromBase64String(SigningKey, buffer, out var written) && written >= MinSigningKeyBytes
            ? buffer[..written]
            : null;
    }
}
