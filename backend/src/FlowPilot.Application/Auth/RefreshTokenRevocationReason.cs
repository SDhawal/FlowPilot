namespace FlowPilot.Application.Auth;

/// <summary>Why a refresh token stopped being active. Stored as a string (<c>RevokedReason</c>).</summary>
public enum RefreshTokenRevocationReason
{
    /// <summary>Exchanged for a successor on refresh. Presenting it again outside the grace window is reuse.</summary>
    Rotated,

    /// <summary>The user signed out of this session.</summary>
    Logout,

    /// <summary>The user signed out everywhere.</summary>
    LogoutAll,

    /// <summary>A rotated token was presented again, so the whole family was revoked.</summary>
    ReuseDetected,

    /// <summary>A new sign-in on the same browser replaced this session.</summary>
    Replaced,
}
