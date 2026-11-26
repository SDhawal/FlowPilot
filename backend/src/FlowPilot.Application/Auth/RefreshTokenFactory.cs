using System.Buffers.Text;
using System.Security.Cryptography;

namespace FlowPilot.Application.Auth;

/// <summary>A new refresh token: the value for the client and the hash for the database.</summary>
/// <param name="Token">43 base64url characters. A credential: never log or store it.</param>
/// <param name="Hash">SHA-256 of the 32 raw bytes, the only form that's stored.</param>
public sealed record GeneratedRefreshToken(string Token, byte[] Hash)
{
    public override string ToString() => "GeneratedRefreshToken { … }";
}

/// <summary>Creates refresh tokens and turns presented ones into the stored hash (docs/features/auth.md §3.3, §4.5).</summary>
/// <remarks>
/// Plain SHA-256 is right here, unlike passwords: the input is 256 random bits, so there's nothing to brute-force
/// and a slow hash would only cost CPU. It must also be deterministic for the indexed lookup.
/// </remarks>
public static class RefreshTokenFactory
{
    public const int TokenBytes = 32;

    /// <summary>Base64url length of <see cref="TokenBytes"/> bytes without padding.</summary>
    public const int TokenLength = 43;

    public static GeneratedRefreshToken Create()
    {
        Span<byte> bytes = stackalloc byte[TokenBytes];
        RandomNumberGenerator.Fill(bytes);
        try
        {
            return new GeneratedRefreshToken(Base64Url.EncodeToString(bytes), SHA256.HashData(bytes));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    /// <summary>
    /// The lookup hash of a presented token, or <c>false</c> when it can't be one of ours (wrong length or
    /// not base64url). Rejecting those here means junk input never reaches the database.
    /// </summary>
    public static bool TryHash(string? token, out byte[] hash)
    {
        hash = [];
        // IsValid first: TryDecodeFromChars returns false only for a short buffer and *throws* on invalid
        // characters, which would turn a junk token into a 500 instead of a 401.
        if (token is null || token.Length != TokenLength || !Base64Url.IsValid(token))
        {
            return false;
        }

        Span<byte> bytes = stackalloc byte[TokenBytes];
        if (!Base64Url.TryDecodeFromChars(token, bytes, out var written) || written != TokenBytes)
        {
            return false;
        }

        hash = SHA256.HashData(bytes);
        CryptographicOperations.ZeroMemory(bytes);
        return true;
    }
}
