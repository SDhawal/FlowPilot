namespace FlowPilot.Application.Auth;

/// <summary>
/// Security events decided inside Application handlers (docs/features/auth.md §7.3). Ids only: never tokens,
/// emails or IP addresses. Implemented in Infrastructure with structured logging, so Application needs no
/// logging package and tests can assert that an event was raised.
/// </summary>
public interface IAuthEventLog
{
    /// <summary>A just-rotated token came back inside the grace window (two tabs, a retry). Normal; Information.</summary>
    void RefreshTokenGraceReuse(Guid userId, Guid familyId);

    /// <summary>A rotated token came back after the grace window: likely theft. The family was revoked; Warning.</summary>
    void RefreshTokenReuseDetected(Guid userId, Guid familyId);

    /// <summary>A session (or all of a user's sessions) was ended on purpose.</summary>
    void SessionRevoked(Guid userId, Guid? familyId, RefreshTokenRevocationReason reason);
}
