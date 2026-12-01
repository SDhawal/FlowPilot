namespace FlowPilot.Application.Auth;

/// <summary>The expiry rule for refresh tokens (docs/features/auth.md §3.3).</summary>
public static class RefreshTokenLifetime
{
    /// <summary>Expiry of the first token of a new family (sign-in or registration).</summary>
    public static (DateTimeOffset ExpiresAt, DateTimeOffset FamilyExpiresAt) ForNewFamily(
        DateTimeOffset now, RefreshTokenOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var familyExpiresAt = now + options.Absolute;
        return (Next(now, familyExpiresAt, options), familyExpiresAt);
    }

    /// <summary>
    /// Expiry of a token issued now in an existing family: idle time from now, but never past the
    /// family's absolute cap. So a family kept alive by constant use still ends.
    /// </summary>
    public static DateTimeOffset Next(DateTimeOffset now, DateTimeOffset familyExpiresAt, RefreshTokenOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var idleExpiry = now + options.Idle;
        return idleExpiry < familyExpiresAt ? idleExpiry : familyExpiresAt;
    }
}
