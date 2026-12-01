using FlowPilot.Application.Auth;
using Microsoft.Extensions.Logging;

namespace FlowPilot.Infrastructure.Auth;

/// <summary><see cref="IAuthEventLog"/> as structured log events with stable names.</summary>
public sealed partial class AuthEventLog(ILogger<AuthEventLog> logger) : IAuthEventLog
{
    public void RefreshTokenGraceReuse(Guid userId, Guid familyId) => LogGraceReuse(logger, userId, familyId);

    public void RefreshTokenReuseDetected(Guid userId, Guid familyId) => LogReuseDetected(logger, userId, familyId);

    public void SessionRevoked(Guid userId, Guid? familyId, RefreshTokenRevocationReason reason) =>
        LogSessionRevoked(logger, userId, familyId, reason);

    [LoggerMessage(EventName = "RefreshTokenGraceReuse", Level = LogLevel.Information,
        Message = "Rotated refresh token reused within the grace window for user {UserId}, family {FamilyId}; issued a sibling")]
    private static partial void LogGraceReuse(ILogger logger, Guid userId, Guid familyId);

    [LoggerMessage(EventName = "RefreshTokenReuseDetected", Level = LogLevel.Warning,
        Message = "Rotated refresh token reused after the grace window for user {UserId}; revoked family {FamilyId}")]
    private static partial void LogReuseDetected(ILogger logger, Guid userId, Guid familyId);

    [LoggerMessage(EventName = "SessionRevoked", Level = LogLevel.Information,
        Message = "Session revoked for user {UserId}, family {FamilyId}: {Reason}")]
    private static partial void LogSessionRevoked(ILogger logger, Guid userId, Guid? familyId, RefreshTokenRevocationReason reason);
}
