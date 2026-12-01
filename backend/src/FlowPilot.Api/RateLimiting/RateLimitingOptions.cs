using Microsoft.Extensions.Options;

namespace FlowPilot.Api.RateLimiting;

/// <summary>Auth rate limits (<c>RateLimiting</c> config section, docs/features/auth.md §4.12, §4.14).</summary>
public sealed class RateLimitingOptions
{
    public const string SectionName = "RateLimiting";

    /// <summary><c>auth-login</c>: sliding window, per client IP.</summary>
    public LimitOptions Login { get; set; } = new() { PermitLimit = 10, WindowSeconds = 300, SegmentsPerWindow = 5 };

    /// <summary><c>auth-register</c>: fixed window, per client IP.</summary>
    public LimitOptions Register { get; set; } = new() { PermitLimit = 5, WindowSeconds = 3600, SegmentsPerWindow = 1 };

    /// <summary><c>auth-session</c>: sliding window shared by refresh and logout, per client IP.</summary>
    public LimitOptions Session { get; set; } = new() { PermitLimit = 60, WindowSeconds = 300, SegmentsPerWindow = 5 };

    public sealed class LimitOptions
    {
        public int PermitLimit { get; set; }

        public int WindowSeconds { get; set; }

        /// <summary>Sliding windows only: how finely the window slides. Ignored for fixed windows.</summary>
        public int SegmentsPerWindow { get; set; } = 1;

        public TimeSpan Window => TimeSpan.FromSeconds(WindowSeconds);
    }
}

public sealed class RateLimitingOptionsValidator : IValidateOptions<RateLimitingOptions>
{
    public ValidateOptionsResult Validate(string? name, RateLimitingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var failures = new List<string>();
        Check(nameof(RateLimitingOptions.Login), options.Login, failures);
        Check(nameof(RateLimitingOptions.Register), options.Register, failures);
        Check(nameof(RateLimitingOptions.Session), options.Session, failures);

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private static void Check(string policy, RateLimitingOptions.LimitOptions limit, List<string> failures)
    {
        var prefix = $"{RateLimitingOptions.SectionName}:{policy}";
        if (limit.PermitLimit < 1)
        {
            failures.Add($"{prefix}:PermitLimit must be at least 1.");
        }

        if (limit.WindowSeconds < 1)
        {
            failures.Add($"{prefix}:WindowSeconds must be at least 1.");
        }

        if (limit.SegmentsPerWindow < 1 || limit.SegmentsPerWindow > Math.Max(1, limit.WindowSeconds))
        {
            failures.Add($"{prefix}:SegmentsPerWindow must be between 1 and WindowSeconds.");
        }
    }
}
