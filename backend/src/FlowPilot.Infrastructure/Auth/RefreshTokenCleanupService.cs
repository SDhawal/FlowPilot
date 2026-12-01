using FlowPilot.Application.Auth;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace FlowPilot.Infrastructure.Auth;

/// <summary>
/// Runs <see cref="RefreshTokenSweeper"/> in the background (docs/features/auth.md §4.15): first 5 minutes after
/// start, then every <c>RefreshTokens:CleanupIntervalHours</c> (0 turns it off; tests do that).
/// It runs only while Render is awake, which means there's traffic and Neon is awake too.
/// </summary>
public sealed partial class RefreshTokenCleanupService(
    IServiceScopeFactory scopes,
    IOptions<RefreshTokenOptions> options,
    TimeProvider timeProvider,
    ILogger<RefreshTokenCleanupService> logger) : BackgroundService
{
    /// <summary>Not at startup: let the app warm up and serve its first requests before housekeeping.</summary>
    public static readonly TimeSpan FirstRunDelay = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var hours = options.Value.CleanupIntervalHours;
        if (hours <= 0)
        {
            return;
        }

        try
        {
            await Task.Delay(FirstRunDelay, timeProvider, stoppingToken);
            using var timer = new PeriodicTimer(TimeSpan.FromHours(hours), timeProvider);
            do
            {
                await SweepOnceAsync(stoppingToken);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down.
        }
    }

    private async Task SweepOnceAsync(CancellationToken stoppingToken)
    {
        try
        {
            // A fresh scope (and DbContext) per sweep: the service lives for the whole process.
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<RefreshTokenSweeper>().SweepAsync(stoppingToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            // A failed sweep (database asleep, network blip) must never crash the host; the next tick retries.
            LogSweepFailed(logger, ex);
        }
    }

    [LoggerMessage(EventName = "RefreshTokenSweepFailed", Level = LogLevel.Error,
        Message = "Refresh token sweep failed; will retry at the next interval")]
    private static partial void LogSweepFailed(ILogger logger, Exception exception);
}
