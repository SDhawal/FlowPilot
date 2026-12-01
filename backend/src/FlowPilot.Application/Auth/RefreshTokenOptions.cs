namespace FlowPilot.Application.Auth;

/// <summary>
/// Refresh-token lifetimes (<c>RefreshTokens</c> config section, docs/features/auth.md §4.14).
/// A plain class so Application needs no options package; Infrastructure binds and validates it at startup.
/// </summary>
public sealed class RefreshTokenOptions
{
    public const string SectionName = "RefreshTokens";

    /// <summary>A token unused this long expires (sliding: every rotation pushes it out).</summary>
    public int IdleDays { get; set; } = 14;

    /// <summary>Hard cap from sign-in, however actively the family is used.</summary>
    public int AbsoluteDays { get; set; } = 90;

    /// <summary>How long a just-rotated token may be presented again by a racing tab without counting as reuse.</summary>
    public int ReuseGraceSeconds { get; set; } = 30;

    /// <summary>How often expired rows are swept. 0 disables the sweep (tests).</summary>
    public int CleanupIntervalHours { get; set; } = 6;

    public TimeSpan Idle => TimeSpan.FromDays(IdleDays);

    public TimeSpan Absolute => TimeSpan.FromDays(AbsoluteDays);

    public TimeSpan ReuseGrace => TimeSpan.FromSeconds(ReuseGraceSeconds);
}
