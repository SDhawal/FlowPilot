using FlowPilot.Application.Auth;

namespace FlowPilot.Infrastructure.Identity;

/// <summary>
/// One issued refresh token (<c>RefreshTokens</c>, docs/features/auth.md §3.3). An auth persistence record,
/// not a domain entity. A <b>family</b> is every token descended from one sign-in; its id is the session id
/// (<c>sid</c>) in access tokens.
/// </summary>
/// <remarks>Only the SHA-256 of the token is stored, so a database leak yields no usable tokens.</remarks>
public sealed class RefreshToken
{
    public const int TokenHashLength = 32;
    public const int StampHashLength = 16;
    public const int RevokedReasonMaxLength = 20;

    public Guid Id { get; set; }

    /// <summary>Owner. Deleting the user deletes their tokens (cascade).</summary>
    public Guid UserId { get; set; }

    public Guid FamilyId { get; set; }

    /// <summary>SHA-256 of the 32 raw token bytes. Unique; the lookup key.</summary>
    public byte[] TokenHash { get; set; } = [];

    /// <summary>First 16 bytes of SHA-256 of the owner's security stamp when the family was created.</summary>
    public byte[] StampHash { get; set; } = [];

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Idle expiry of this token: <c>min(CreatedAt + idle, FamilyExpiresAt)</c>.</summary>
    public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>Absolute cap, fixed at sign-in and copied to every token of the family.</summary>
    public DateTimeOffset FamilyExpiresAt { get; set; }

    /// <summary><c>null</c> while active.</summary>
    public DateTimeOffset? RevokedAt { get; set; }

    /// <summary>Set exactly when <see cref="RevokedAt"/> is (a check constraint enforces it).</summary>
    public RefreshTokenRevocationReason? RevokedReason { get; set; }

    /// <summary>The successor's id when rotated. Forensics only, so deliberately no foreign key.</summary>
    public Guid? ReplacedById { get; set; }
}
