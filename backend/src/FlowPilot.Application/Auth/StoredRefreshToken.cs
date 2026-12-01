namespace FlowPilot.Application.Auth;

/// <summary>A refresh-token row as the refresh flow reads it, joined to its owner.</summary>
/// <param name="StampHash">16-byte hash of the owner's security stamp when the family was created.</param>
/// <param name="Owner">The account, or <c>null</c> if it's gone (the cascade makes that rare, but it's checked).</param>
public sealed record StoredRefreshToken(
    Guid Id,
    Guid UserId,
    Guid FamilyId,
    byte[] StampHash,
    DateTimeOffset ExpiresAt,
    DateTimeOffset FamilyExpiresAt,
    DateTimeOffset? RevokedAt,
    RefreshTokenRevocationReason? RevokedReason,
    AuthUser? Owner)
{
    public bool IsActive => RevokedAt is null;
}
