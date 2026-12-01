using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace FlowPilot.Application.Auth;

/// <summary>
/// Hashes Identity's security stamp for use outside the users table: the access token's <c>sst</c> claim and
/// the refresh family's <c>StampHash</c>. Changing the stamp (sign out everywhere, later password change)
/// makes every token carrying the old hash fail.
/// </summary>
/// <remarks>
/// A hash rather than the stamp itself, because a JWT's payload is readable by whoever holds the token.
/// Truncating SHA-256 to 16 bytes (128 bits) keeps tokens short and is still far beyond guessing.
/// </remarks>
public static class StampHasher
{
    public const int HashLength = 16;

    public static byte[] Hash(string securityStamp)
    {
        ArgumentException.ThrowIfNullOrEmpty(securityStamp);

        return SHA256.HashData(Encoding.UTF8.GetBytes(securityStamp))[..HashLength];
    }

    /// <summary>The <c>sst</c> claim value: the hash as base64url (22 characters).</summary>
    public static string ToClaim(string securityStamp) => Base64Url.EncodeToString(Hash(securityStamp));

    /// <summary>Constant-time check that <paramref name="stampHash"/> belongs to <paramref name="securityStamp"/>.</summary>
    public static bool Matches(string securityStamp, ReadOnlySpan<byte> stampHash) =>
        stampHash.Length == HashLength && CryptographicOperations.FixedTimeEquals(Hash(securityStamp), stampHash);

    /// <summary>Constant-time check of an <c>sst</c> claim. A malformed claim simply doesn't match.</summary>
    public static bool MatchesClaim(string securityStamp, string? claim)
    {
        Span<byte> decoded = stackalloc byte[HashLength];
        // IsValid with the decoded length first: TryDecodeFromChars throws on invalid characters.
        return claim is not null
            && Base64Url.IsValid(claim, out var decodedLength)
            && decodedLength == HashLength
            && Base64Url.TryDecodeFromChars(claim, decoded, out var written)
            && written == HashLength
            && Matches(securityStamp, decoded);
    }
}
