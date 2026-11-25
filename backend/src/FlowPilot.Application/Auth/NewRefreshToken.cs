namespace FlowPilot.Application.Auth;

/// <summary>A refresh-token row to insert. Only the hash of the token is stored, never the token.</summary>
/// <param name="TokenHash">SHA-256 of the 32 raw token bytes.</param>
/// <param name="StampHash">16-byte hash of the owner's security stamp, copied to every token of the family.</param>
/// <param name="ExpiresAt">Idle expiry: <c>min(CreatedAt + idle, FamilyExpiresAt)</c>.</param>
/// <param name="FamilyExpiresAt">Absolute cap, fixed at sign-in.</param>
public sealed record NewRefreshToken(
    Guid Id,
    Guid UserId,
    Guid FamilyId,
    byte[] TokenHash,
    byte[] StampHash,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset FamilyExpiresAt);
