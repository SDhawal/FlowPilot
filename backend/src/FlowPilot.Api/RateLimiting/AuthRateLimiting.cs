using System.Globalization;
using System.Threading.RateLimiting;
using FlowPilot.Api.ClientContext;
using FlowPilot.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace FlowPilot.Api.RateLimiting;

/// <summary>
/// Per-client-IP limits on the auth endpoints (docs/features/auth.md §4.12), with the built-in rate limiter.
/// In memory, single instance: counters reset on restart (revisit if we ever run more than one instance).
/// </summary>
public static class AuthRateLimiting
{
    public const string Login = "auth-login";
    public const string Register = "auth-register";
    public const string Session = "auth-session";

    public static IServiceCollection AddAuthRateLimiting(this IServiceCollection services)
    {
        services.AddOptions<RateLimitingOptions>()
            .BindConfiguration(RateLimitingOptions.SectionName)
            .ValidateOnStartOutsideDocumentGeneration();
        services.AddSingleton<IValidateOptions<RateLimitingOptions>, RateLimitingOptionsValidator>();

        services.AddRateLimiter(limiter =>
        {
            limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            limiter.OnRejected = WriteTooManyAttemptsAsync;

            // Sliding windows for sign-in and session calls: no burst at a window boundary. Queue 0: over the
            // limit is an immediate 429, never a held connection.
            limiter.AddPolicy(Login, context => Sliding(context, o => o.Login));
            limiter.AddPolicy(Session, context => Sliding(context, o => o.Session));
            limiter.AddPolicy(Register, context =>
            {
                var limit = Limits(context).Register;
                return RateLimitPartition.GetFixedWindowLimiter(Key(context), _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = limit.PermitLimit,
                    Window = limit.Window,
                    QueueLimit = 0,
                });
            });
        });

        return services;
    }

    private static RateLimitPartition<string> Sliding(
        HttpContext context, Func<RateLimitingOptions, RateLimitingOptions.LimitOptions> select)
    {
        var limit = select(Limits(context));
        return RateLimitPartition.GetSlidingWindowLimiter(Key(context), _ => new SlidingWindowRateLimiterOptions
        {
            PermitLimit = limit.PermitLimit,
            Window = limit.Window,
            SegmentsPerWindow = limit.SegmentsPerWindow,
            QueueLimit = 0,
        });
    }

    private static RateLimitingOptions Limits(HttpContext context) =>
        context.RequestServices.GetRequiredService<IOptions<RateLimitingOptions>>().Value;

    // The verified client context, never a raw header: a spoofed X-FlowPilot-Client-IP can't pick the bucket.
    private static string Key(HttpContext context) => ClientPartitionKey.For(context.GetClientContext());

    /// <summary>
    /// The fixed-window limiter knows exactly when its window resets and says so on the lease. The sliding-window
    /// limiter gives nothing, and the exact answer depends on when the earlier attempts fell; the whole window is
    /// an honest upper bound (by then every earlier attempt has slid out), so a client that waits it out succeeds.
    /// </summary>
    private static TimeSpan? RetryAfter(OnRejectedContext rejected)
    {
        if (rejected.Lease.TryGetMetadata(MetadataName.RetryAfter, out var exact))
        {
            return exact;
        }

        var policy = rejected.HttpContext.GetEndpoint()?.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName;
        var limits = Limits(rejected.HttpContext);
        return policy switch
        {
            Login => limits.Login.Window,
            Session => limits.Session.Window,
            _ => null,
        };
    }

    private static async ValueTask WriteTooManyAttemptsAsync(OnRejectedContext rejected, CancellationToken cancellationToken)
    {
        var http = rejected.HttpContext;
        if (RetryAfter(rejected) is { } retryAfter)
        {
            // Whole seconds, rounded up, so a client that waits exactly this long isn't rejected again.
            http.Response.Headers.RetryAfter =
                ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        }

        await http.RequestServices.GetRequiredService<IProblemDetailsService>().WriteAsync(new ProblemDetailsContext
        {
            HttpContext = http,
            ProblemDetails = new ProblemDetails
            {
                Status = StatusCodes.Status429TooManyRequests,
                Title = "Too many attempts",
                Detail = "Too many attempts. Wait a moment and try again.",
            },
        });
    }
}
