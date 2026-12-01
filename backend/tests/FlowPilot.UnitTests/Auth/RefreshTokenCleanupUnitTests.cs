using FlowPilot.Application.Auth;
using FlowPilot.Infrastructure.Auth;
using FlowPilot.UnitTests.ClientContext;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace FlowPilot.UnitTests.Auth;

public sealed class RefreshTokenSweeperTests
{
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
    private readonly CapturingLogger<RefreshTokenSweeper> _logger = new();

    [Fact]
    public async Task Deletes_in_batches_until_one_comes_back_short_and_logs_counts_only()
    {
        var deleter = new ScriptedDeleter(_clock, [3, 3, 1]);

        var result = await new RefreshTokenSweeper(deleter, _clock, _logger, batchSize: 3).SweepAsync(CancellationToken.None);

        (result.DeletedCount, result.Batches).ShouldBe((7, 3));
        deleter.Cutoffs.Distinct().ShouldHaveSingleItem().ShouldBe(_clock.GetUtcNow()); // one cut-off per sweep
        _logger.EventNames.ShouldBe(["RefreshTokenSweepCompleted"]);
        _logger.Messages[0].ShouldContain("deleted 7 expired rows in 3 batches");
    }

    [Fact]
    public async Task Nothing_to_delete_is_one_empty_batch()
    {
        var result = await new RefreshTokenSweeper(new ScriptedDeleter(_clock, [0]), _clock, _logger, batchSize: 3)
            .SweepAsync(CancellationToken.None);

        (result.DeletedCount, result.Batches).ShouldBe((0, 1));
    }

    [Fact]
    public async Task A_sweep_over_one_second_also_logs_the_slow_warning()
    {
        var deleter = new ScriptedDeleter(_clock, [3, 0], takesEach: TimeSpan.FromMilliseconds(600));

        var result = await new RefreshTokenSweeper(deleter, _clock, _logger, batchSize: 3).SweepAsync(CancellationToken.None);

        result.Elapsed.ShouldBe(TimeSpan.FromMilliseconds(1200));
        _logger.EventNames.ShouldBe(["RefreshTokenSweepCompleted", "RefreshTokenSweepSlow"]);
        _logger.Messages[1].ShouldContain("1200 ms");
    }

    [Fact]
    public async Task Exactly_one_second_is_not_slow()
    {
        var deleter = new ScriptedDeleter(_clock, [0], takesEach: TimeSpan.FromSeconds(1));

        await new RefreshTokenSweeper(deleter, _clock, _logger, batchSize: 3).SweepAsync(CancellationToken.None);

        _logger.EventNames.ShouldBe(["RefreshTokenSweepCompleted"]);
    }

    /// <summary>Returns scripted counts, and advances the fake clock to simulate how long each batch took.</summary>
    internal sealed class ScriptedDeleter(FakeTimeProvider clock, int[] counts, TimeSpan takesEach = default) : IExpiredRefreshTokenDeleter
    {
        private int _call;

        public List<DateTimeOffset> Cutoffs { get; } = [];

        public int Calls => _call;

        public Exception? ThrowOnce { get; set; }

        public Task<int> DeleteExpiredBatchAsync(DateTimeOffset now, int batchSize, CancellationToken cancellationToken)
        {
            if (ThrowOnce is { } ex)
            {
                ThrowOnce = null;
                _call++;
                throw ex;
            }

            Cutoffs.Add(now);
            clock.Advance(takesEach);
            var count = counts[Math.Min(_call, counts.Length - 1)];
            _call++;
            return Task.FromResult(count);
        }
    }
}

public sealed class RefreshTokenCleanupServiceTests
{
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
    private readonly CapturingLogger<RefreshTokenCleanupService> _logger = new();

    [Fact]
    public async Task First_sweep_runs_five_minutes_after_start_then_every_interval()
    {
        var deleter = new RefreshTokenSweeperTests.ScriptedDeleter(_clock, [0]);
        using var service = Create(deleter, intervalHours: 6);
        await StartAsync(service);

        _clock.Advance(TimeSpan.FromMinutes(4));
        await SettleAsync();
        deleter.Calls.ShouldBe(0); // not at startup

        _clock.Advance(TimeSpan.FromMinutes(1));
        await WaitForAsync(() => deleter.Calls == 1);

        _clock.Advance(TimeSpan.FromHours(6));
        await WaitForAsync(() => deleter.Calls == 2);

        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_failed_sweep_is_logged_and_the_next_interval_runs_anyway()
    {
        var deleter = new RefreshTokenSweeperTests.ScriptedDeleter(_clock, [0]) { ThrowOnce = new TimeoutException("db asleep") };
        using var service = Create(deleter, intervalHours: 6);
        await StartAsync(service);

        _clock.Advance(TimeSpan.FromMinutes(5));
        await WaitForAsync(() => _logger.EventNames.Contains("RefreshTokenSweepFailed"));

        _clock.Advance(TimeSpan.FromHours(6));
        await WaitForAsync(() => deleter.Calls == 2); // still alive

        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Interval_zero_turns_the_sweep_off()
    {
        var deleter = new RefreshTokenSweeperTests.ScriptedDeleter(_clock, [0]);
        using var service = Create(deleter, intervalHours: 0);
        await StartAsync(service);

        _clock.Advance(TimeSpan.FromDays(2));
        await SettleAsync();

        deleter.Calls.ShouldBe(0);
        await service.StopAsync(CancellationToken.None);
    }

    private RefreshTokenCleanupService Create(IExpiredRefreshTokenDeleter deleter, int intervalHours)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => new RefreshTokenSweeper(deleter, _clock, NullLogger<RefreshTokenSweeper>.Instance));
        var provider = services.BuildServiceProvider();

        return new RefreshTokenCleanupService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new RefreshTokenOptions { CleanupIntervalHours = intervalHours }),
            _clock,
            _logger);
    }

    /// <summary>
    /// Since .NET 10, BackgroundService runs ExecuteAsync on a background thread, so StartAsync can return before the
    /// loop has registered its first delay with the fake clock. Advancing the clock before that would be lost.
    /// Wait until the loop's timer is actually registered.
    /// </summary>
    private async Task StartAsync(RefreshTokenCleanupService service)
    {
        var before = _clock.GetUtcNow();
        await service.StartAsync(CancellationToken.None);
        await SettleAsync();
        _clock.GetUtcNow().ShouldBe(before); // nothing advanced the clock meanwhile
    }

    // The loop continues on the thread pool after the fake clock fires; give it a moment to get there.
    private static Task SettleAsync() => Task.Delay(200, TestContext.Current.CancellationToken);

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++)
        {
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        condition().ShouldBeTrue();
    }
}
