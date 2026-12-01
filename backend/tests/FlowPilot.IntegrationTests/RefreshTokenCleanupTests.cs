using FlowPilot.Application.Auth;
using FlowPilot.Infrastructure.Auth;
using FlowPilot.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace FlowPilot.IntegrationTests;

/// <summary>The expired-token sweep against real Postgres (docs/features/auth.md §4.15, §8.3).</summary>
[Trait("Category", "Integration")]
public sealed class RefreshTokenCleanupTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    // Far in the future, so rows other test classes create in this container count as live, not expired.
    private static readonly DateTimeOffset Now = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Batched_delete_removes_only_expired_rows_across_several_batches()
    {
        var user = await AddUserAsync();
        var expired = new List<Guid>();
        for (var i = 0; i < 5; i++)
        {
            expired.Add(await AddTokenAsync(user, Now.AddMinutes(-1 - i)));
        }

        var live = await AddTokenAsync(user, Now.AddMinutes(1));
        var revokedButLive = await AddTokenAsync(user, Now.AddDays(1), revoked: true); // kept for reuse detection

        await using var db = postgres.CreateDbContext();
        var store = new RefreshTokenStore(db);
        var batches = new List<int>();
        int deleted;
        do
        {
            deleted = await store.DeleteExpiredBatchAsync(Now, batchSize: 2, Ct);
            batches.Add(deleted);
        }
        while (deleted == 2);

        batches.Sum().ShouldBeGreaterThanOrEqualTo(5); // other classes' rows don't expire before 2030, but be lenient
        batches.Count.ShouldBeGreaterThanOrEqualTo(3); // really batched: 2 + 2 + 1 (+ 0)
        (await db.RefreshTokens.CountAsync(t => expired.Contains(t.Id), Ct)).ShouldBe(0);
        (await db.RefreshTokens.CountAsync(t => t.Id == live || t.Id == revokedButLive, Ct)).ShouldBe(2);
    }

    [Fact]
    public async Task A_sweep_reports_what_it_deleted()
    {
        var user = await AddUserAsync();
        await AddTokenAsync(user, Now.AddYears(5)); // live
        for (var i = 0; i < 3; i++)
        {
            await AddTokenAsync(user, Now.AddMinutes(-10));
        }

        await using var db = postgres.CreateDbContext();
        var sweeper = new RefreshTokenSweeper(
            new RefreshTokenStore(db), new FakeTimeProvider(Now), NullLogger<RefreshTokenSweeper>.Instance, batchSize: 2);

        var result = await sweeper.SweepAsync(Ct);

        result.DeletedCount.ShouldBeGreaterThanOrEqualTo(3);
        result.Batches.ShouldBeGreaterThanOrEqualTo(2);
        (await db.RefreshTokens.CountAsync(t => t.UserId == user.Id, Ct)).ShouldBe(1);
    }

    private async Task<ApplicationUser> AddUserAsync()
    {
        var email = $"user-{Guid.NewGuid():N}@example.com";
        var user = new ApplicationUser
        {
            Id = Guid.CreateVersion7(),
            UserName = email,
            NormalizedUserName = email.ToUpperInvariant(),
            Email = email,
            NormalizedEmail = email.ToUpperInvariant(),
            SecurityStamp = Guid.NewGuid().ToString("N"),
            CreatedAt = Now.AddDays(-30),
        };
        await using var db = postgres.CreateDbContext();
        db.Users.Add(user);
        await db.SaveChangesAsync(Ct);
        return user;
    }

    private async Task<Guid> AddTokenAsync(ApplicationUser user, DateTimeOffset expiresAt, bool revoked = false)
    {
        var token = new RefreshToken
        {
            Id = Guid.CreateVersion7(),
            UserId = user.Id,
            FamilyId = Guid.CreateVersion7(),
            TokenHash = RefreshTokenFactory.Create().Hash,
            StampHash = StampHasher.Hash(user.SecurityStamp!),
            CreatedAt = expiresAt.AddDays(-14),
            ExpiresAt = expiresAt,
            FamilyExpiresAt = expiresAt.AddDays(60),
            RevokedAt = revoked ? Now.AddMinutes(-5) : null,
            RevokedReason = revoked ? RefreshTokenRevocationReason.Logout : null,
        };
        await using var db = postgres.CreateDbContext();
        db.RefreshTokens.Add(token);
        await db.SaveChangesAsync(Ct);
        return token.Id;
    }
}
