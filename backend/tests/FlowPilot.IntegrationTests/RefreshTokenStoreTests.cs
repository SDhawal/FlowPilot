using System.Security.Cryptography;
using FlowPilot.Application.Auth;
using FlowPilot.Infrastructure.Auth;
using FlowPilot.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;

namespace FlowPilot.IntegrationTests;

/// <summary>
/// <see cref="RefreshTokenStore"/> against real Postgres (docs/features/auth.md §4.5): the compare-and-set that
/// makes rotation safe under concurrency, transactions, and family/user revocation.
/// </summary>
[Trait("Category", "Integration")]
public sealed class RefreshTokenStoreTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    private CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Added_token_is_found_by_hash_with_its_owner()
    {
        var user = await AddUserAsync();
        var token = NewToken(user);
        await using (var db = postgres.CreateDbContext())
        {
            await new RefreshTokenStore(db).AddAsync(token, Ct);
        }

        await using var read = postgres.CreateDbContext();
        var found = await new RefreshTokenStore(read).FindByHashAsync(token.TokenHash, Ct);

        found.ShouldNotBeNull();
        found.Id.ShouldBe(token.Id);
        found.FamilyId.ShouldBe(token.FamilyId);
        found.StampHash.ShouldBe(token.StampHash);
        found.ExpiresAt.ShouldBe(token.ExpiresAt);
        found.IsActive.ShouldBeTrue();
        found.Owner.ShouldNotBeNull();
        found.Owner.User.Id.ShouldBe(user.Id);
        found.Owner.User.Email.ShouldBe(user.Email);
        found.Owner.SecurityStamp.ShouldBe(user.SecurityStamp);
    }

    [Fact]
    public async Task Unknown_hash_is_not_found()
    {
        await using var db = postgres.CreateDbContext();

        (await new RefreshTokenStore(db).FindByHashAsync(RandomNumberGenerator.GetBytes(32), Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task Rotation_marks_the_token_and_links_its_successor_only_once()
    {
        var user = await AddUserAsync();
        var token = await AddTokenAsync(user);
        var successor = Guid.CreateVersion7();
        await using var db = postgres.CreateDbContext();
        var store = new RefreshTokenStore(db);

        (await store.TryRotateAsync(token.Id, successor, Now, Ct)).ShouldBeTrue();
        (await store.TryRotateAsync(token.Id, Guid.CreateVersion7(), Now, Ct)).ShouldBeFalse(); // already rotated

        var row = await ReadAsync(token.Id);
        row.RevokedAt.ShouldBe(Now);
        row.RevokedReason.ShouldBe(RefreshTokenRevocationReason.Rotated);
        row.ReplacedById.ShouldBe(successor);
    }

    [Fact]
    public async Task Two_concurrent_rotations_of_one_token_let_exactly_one_win()
    {
        var user = await AddUserAsync();
        var token = await AddTokenAsync(user);
        await using var dbA = postgres.CreateDbContext();
        await using var dbB = postgres.CreateDbContext();
        var storeA = new RefreshTokenStore(dbA);
        var storeB = new RefreshTokenStore(dbB);
        var aRotated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // A rotates and holds its transaction open (and so the row lock).
        var a = storeA.InTransactionAsync(
            async ct =>
            {
                var won = await storeA.TryRotateAsync(token.Id, Guid.CreateVersion7(), Now, ct);
                aRotated.SetResult();
                await releaseA.Task;
                return won;
            },
            Ct);
        await aRotated.Task;

        // B tries the same token while A is uncommitted: Postgres makes it wait for A's row lock.
        var b = storeB.InTransactionAsync(ct => storeB.TryRotateAsync(token.Id, Guid.CreateVersion7(), Now, ct), Ct);
        await Task.Delay(300, Ct);
        b.IsCompleted.ShouldBeFalse();

        // A commits; B wakes up, re-checks "RevokedAt IS NULL" against the committed row, and updates nothing.
        releaseA.SetResult();
        (await a).ShouldBeTrue();
        (await b).ShouldBeFalse();
    }

    [Theory]
    [InlineData("family")]
    [InlineData("user")]
    public async Task Revocation_catches_a_successor_inserted_by_a_concurrent_rotation(string scope)
    {
        // Review finding (MAJOR 2). Under READ COMMITTED, an UPDATE that waits on a locked row re-checks that row
        // but never sees rows the other transaction inserted. Sign-out must still end the session.
        var user = await AddUserAsync();
        var token = await AddTokenAsync(user);
        var successor = NewToken(user, familyId: token.FamilyId);
        await using var dbA = postgres.CreateDbContext();
        await using var dbB = postgres.CreateDbContext();
        var storeA = new RefreshTokenStore(dbA);
        var storeB = new RefreshTokenStore(dbB);
        var aRotated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // A: a refresh in flight. Rotates T and inserts S, then holds its transaction open.
        var refresh = storeA.InTransactionAsync(
            async ct =>
            {
                await storeA.TryRotateAsync(token.Id, successor.Id, Now, ct);
                await storeA.AddAsync(successor, ct);
                aRotated.SetResult();
                await releaseA.Task;
                return true;
            },
            Ct);
        await aRotated.Task;

        // B: sign-out (or sign out everywhere) arrives now. It blocks on T's row lock.
        var revoke = scope == "family"
            ? storeB.RevokeFamilyAsync(token.FamilyId, RefreshTokenRevocationReason.Logout, Now, Ct)
            : storeB.RevokeAllForUserAsync(user.Id, RefreshTokenRevocationReason.LogoutAll, Now, Ct);
        await Task.Delay(300, Ct);
        revoke.IsCompleted.ShouldBeFalse();

        releaseA.SetResult();
        await refresh;
        (await revoke).ShouldBe(1); // S: T was already rotated by A

        (await ReadAsync(successor.Id)).RevokedAt.ShouldNotBeNull(); // the session is really over
    }

    [Fact]
    public async Task A_failed_unit_of_work_rolls_back_everything()
    {
        var user = await AddUserAsync();
        var token = await AddTokenAsync(user);
        var successor = NewToken(user, familyId: token.FamilyId);
        await using var db = postgres.CreateDbContext();
        var store = new RefreshTokenStore(db);

        await Should.ThrowAsync<InvalidOperationException>(() => store.InTransactionAsync<bool>(
            async ct =>
            {
                await store.TryRotateAsync(token.Id, successor.Id, Now, ct);
                await store.AddAsync(successor, ct);
                throw new InvalidOperationException("crash before commit");
            },
            Ct));

        (await ReadAsync(token.Id)).RevokedAt.ShouldBeNull(); // rotation undone
        await using var check = postgres.CreateDbContext();
        (await check.RefreshTokens.AnyAsync(t => t.Id == successor.Id, Ct)).ShouldBeFalse(); // insert undone
    }

    [Fact]
    public async Task A_family_may_have_two_active_siblings()
    {
        // The grace path inserts a sibling while the first successor is still active.
        var user = await AddUserAsync();
        var first = await AddTokenAsync(user);
        var sibling = await AddTokenAsync(user, familyId: first.FamilyId);

        await using var db = postgres.CreateDbContext();
        (await db.RefreshTokens.CountAsync(t => t.FamilyId == first.FamilyId && t.RevokedAt == null, Ct)).ShouldBe(2);
        sibling.FamilyId.ShouldBe(first.FamilyId);
    }

    [Fact]
    public async Task Family_is_active_only_with_an_unrevoked_unexpired_token()
    {
        var user = await AddUserAsync();
        var active = await AddTokenAsync(user);
        var expired = await AddTokenAsync(user, expiresAt: Now.AddMinutes(-1));
        var revoked = await AddTokenAsync(user);
        await using var db = postgres.CreateDbContext();
        var store = new RefreshTokenStore(db);
        await store.RevokeFamilyAsync(revoked.FamilyId, RefreshTokenRevocationReason.Logout, Now, Ct);

        (await store.FamilyHasActiveTokenAsync(active.FamilyId, Now, Ct)).ShouldBeTrue();
        (await store.FamilyHasActiveTokenAsync(expired.FamilyId, Now, Ct)).ShouldBeFalse();
        (await store.FamilyHasActiveTokenAsync(revoked.FamilyId, Now, Ct)).ShouldBeFalse();
    }

    [Fact]
    public async Task Revoking_a_family_touches_only_its_active_rows()
    {
        var user = await AddUserAsync();
        var rotated = await AddTokenAsync(user);
        var current = await AddTokenAsync(user, familyId: rotated.FamilyId);
        var otherFamily = await AddTokenAsync(user);
        await using var db = postgres.CreateDbContext();
        var store = new RefreshTokenStore(db);
        await store.TryRotateAsync(rotated.Id, current.Id, Now.AddMinutes(-5), Ct);

        var count = await store.RevokeFamilyAsync(rotated.FamilyId, RefreshTokenRevocationReason.ReuseDetected, Now, Ct);

        count.ShouldBe(1);
        (await ReadAsync(current.Id)).RevokedReason.ShouldBe(RefreshTokenRevocationReason.ReuseDetected);
        (await ReadAsync(rotated.Id)).RevokedReason.ShouldBe(RefreshTokenRevocationReason.Rotated); // history kept
        (await ReadAsync(otherFamily.Id)).RevokedAt.ShouldBeNull();
    }

    [Fact]
    public async Task Revoking_a_user_ends_all_their_sessions_and_nobody_elses()
    {
        var user = await AddUserAsync();
        var other = await AddUserAsync();
        var phone = await AddTokenAsync(user);
        var laptop = await AddTokenAsync(user);
        var someoneElse = await AddTokenAsync(other);
        await using var db = postgres.CreateDbContext();

        var count = await new RefreshTokenStore(db).RevokeAllForUserAsync(user.Id, RefreshTokenRevocationReason.LogoutAll, Now, Ct);

        count.ShouldBe(2);
        (await ReadAsync(phone.Id)).RevokedReason.ShouldBe(RefreshTokenRevocationReason.LogoutAll);
        (await ReadAsync(laptop.Id)).RevokedReason.ShouldBe(RefreshTokenRevocationReason.LogoutAll);
        (await ReadAsync(someoneElse.Id)).RevokedAt.ShouldBeNull();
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
            CreatedAt = Now,
        };
        await using var db = postgres.CreateDbContext();
        db.Users.Add(user);
        await db.SaveChangesAsync(Ct);
        return user;
    }

    private async Task<NewRefreshToken> AddTokenAsync(ApplicationUser user, Guid? familyId = null, DateTimeOffset? expiresAt = null)
    {
        var token = NewToken(user, familyId, expiresAt);
        await using var db = postgres.CreateDbContext();
        await new RefreshTokenStore(db).AddAsync(token, Ct);
        return token;
    }

    private static NewRefreshToken NewToken(ApplicationUser user, Guid? familyId = null, DateTimeOffset? expiresAt = null) => new(
        Guid.CreateVersion7(),
        user.Id,
        familyId ?? Guid.CreateVersion7(),
        RefreshTokenFactory.Create().Hash,
        StampHasher.Hash(user.SecurityStamp!),
        Now.AddMinutes(-10),
        expiresAt ?? Now.AddDays(14),
        Now.AddDays(90));

    private async Task<RefreshToken> ReadAsync(Guid id)
    {
        await using var db = postgres.CreateDbContext();
        return await db.RefreshTokens.AsNoTracking().SingleAsync(t => t.Id == id, Ct);
    }
}
