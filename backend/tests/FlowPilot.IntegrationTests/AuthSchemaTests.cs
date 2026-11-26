using System.Security.Cryptography;
using FlowPilot.Application.Auth;
using FlowPilot.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace FlowPilot.IntegrationTests;

/// <summary>
/// The auth schema as Postgres actually has it after the migrations (docs/features/auth.md §3, §8.3):
/// read from the system catalogs, and checked by trying to break the rules.
/// </summary>
[Trait("Category", "Integration")]
public sealed class AuthSchemaTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly DateTimeOffset Now = new(2026, 11, 26, 9, 0, 0, TimeSpan.Zero);

    private CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Migrations_leave_no_pending_model_changes()
    {
        await using var db = postgres.CreateDbContext();

        (await db.Database.GetPendingMigrationsAsync(Ct)).ShouldBeEmpty();
        db.Database.HasPendingModelChanges().ShouldBeFalse();
    }

    [Fact]
    public async Task Creates_the_auth_tables_and_no_role_tables()
    {
        var tables = await QueryStringsAsync(
            "SELECT table_name FROM information_schema.tables WHERE table_schema = 'public' AND table_name <> '__EFMigrationsHistory'");

        tables.ShouldBe(
            ["AspNetUsers", "AspNetUserClaims", "AspNetUserLogins", "AspNetUserTokens", "RefreshTokens"],
            ignoreOrder: true);
    }

    [Theory]
    [InlineData("EmailIndex", "CREATE UNIQUE INDEX \"EmailIndex\" ON public.\"AspNetUsers\" USING btree (\"NormalizedEmail\")")]
    [InlineData("UserNameIndex", "CREATE UNIQUE INDEX \"UserNameIndex\" ON public.\"AspNetUsers\" USING btree (\"NormalizedUserName\")")]
    [InlineData("IX_RefreshTokens_TokenHash", "CREATE UNIQUE INDEX \"IX_RefreshTokens_TokenHash\" ON public.\"RefreshTokens\" USING btree (\"TokenHash\")")]
    [InlineData("IX_RefreshTokens_UserId", "CREATE INDEX \"IX_RefreshTokens_UserId\" ON public.\"RefreshTokens\" USING btree (\"UserId\")")]
    [InlineData("IX_RefreshTokens_FamilyId_Active", "CREATE INDEX \"IX_RefreshTokens_FamilyId_Active\" ON public.\"RefreshTokens\" USING btree (\"FamilyId\") WHERE (\"RevokedAt\" IS NULL)")]
    public async Task Indexes_exist_as_designed(string name, string definition)
    {
        // pg_indexes.indexdef is Postgres' own rendering of the index, filter included.
        var actual = await QueryStringsAsync($"SELECT indexdef FROM pg_indexes WHERE indexname = '{name}'");

        actual.ShouldHaveSingleItem().ShouldBe(definition);
    }

    [Fact]
    public async Task Refresh_token_check_constraints_exist()
    {
        var names = await QueryStringsAsync(
            "SELECT conname FROM pg_constraint WHERE conrelid = '\"RefreshTokens\"'::regclass AND contype = 'c'");

        names.ShouldBe(
            [
                "CK_RefreshTokens_TokenHash_Length",
                "CK_RefreshTokens_StampHash_Length",
                "CK_RefreshTokens_ExpiresAt_WithinFamily",
                "CK_RefreshTokens_Revocation_Consistent",
            ],
            ignoreOrder: true);
    }

    [Fact]
    public async Task A_valid_token_row_is_accepted()
    {
        var user = await AddUserAsync();
        await using var db = postgres.CreateDbContext();

        db.RefreshTokens.Add(ValidToken(user.Id));
        await db.SaveChangesAsync(Ct);

        (await db.RefreshTokens.CountAsync(t => t.UserId == user.Id, Ct)).ShouldBe(1);
    }

    [Theory]
    [InlineData("short-token-hash", "CK_RefreshTokens_TokenHash_Length")]
    [InlineData("short-stamp-hash", "CK_RefreshTokens_StampHash_Length")]
    [InlineData("expires-after-family", "CK_RefreshTokens_ExpiresAt_WithinFamily")]
    [InlineData("revoked-without-reason", "CK_RefreshTokens_Revocation_Consistent")]
    [InlineData("reason-without-revoked", "CK_RefreshTokens_Revocation_Consistent")]
    public async Task Check_constraints_reject_inconsistent_rows(string breakage, string constraint)
    {
        var user = await AddUserAsync();
        var token = ValidToken(user.Id);
        switch (breakage)
        {
            case "short-token-hash": token.TokenHash = new byte[31]; break;
            case "short-stamp-hash": token.StampHash = new byte[15]; break;
            case "expires-after-family": token.ExpiresAt = token.FamilyExpiresAt.AddSeconds(1); break;
            case "revoked-without-reason": token.RevokedAt = Now; break;
            case "reason-without-revoked": token.RevokedReason = RefreshTokenRevocationReason.Logout; break;
        }

        await using var db = postgres.CreateDbContext();
        db.RefreshTokens.Add(token);

        var ex = await Should.ThrowAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
        var pg = ex.InnerException.ShouldBeOfType<PostgresException>();
        pg.SqlState.ShouldBe(PostgresErrorCodes.CheckViolation);
        pg.ConstraintName.ShouldBe(constraint);
    }

    [Fact]
    public async Task Token_hash_is_unique()
    {
        var user = await AddUserAsync();
        var first = ValidToken(user.Id);
        var second = ValidToken(user.Id);
        second.TokenHash = first.TokenHash;

        await using var db = postgres.CreateDbContext();
        db.RefreshTokens.AddRange(first, second);

        var ex = await Should.ThrowAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
        ex.InnerException.ShouldBeOfType<PostgresException>().SqlState.ShouldBe(PostgresErrorCodes.UniqueViolation);
    }

    [Fact]
    public async Task Normalized_email_is_unique()
    {
        var first = await AddUserAsync();

        await using var db = postgres.CreateDbContext();
        db.Users.Add(NewUser(first.Email!, userName: "different-" + first.UserName));

        var ex = await Should.ThrowAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
        ex.InnerException.ShouldBeOfType<PostgresException>().ConstraintName.ShouldBe("EmailIndex");
    }

    [Fact]
    public async Task Deleting_a_user_deletes_their_refresh_tokens()
    {
        var user = await AddUserAsync();
        await using (var arrange = postgres.CreateDbContext())
        {
            arrange.RefreshTokens.AddRange(ValidToken(user.Id), ValidToken(user.Id));
            await arrange.SaveChangesAsync(Ct);
        }

        await using var db = postgres.CreateDbContext();
        await db.Users.Where(u => u.Id == user.Id).ExecuteDeleteAsync(Ct);

        (await db.RefreshTokens.CountAsync(t => t.UserId == user.Id, Ct)).ShouldBe(0);
    }

    private async Task<ApplicationUser> AddUserAsync()
    {
        var email = $"user-{Guid.NewGuid():N}@example.com";
        var user = NewUser(email, email);
        await using var db = postgres.CreateDbContext();
        db.Users.Add(user);
        await db.SaveChangesAsync(Ct);
        return user;
    }

    private static ApplicationUser NewUser(string email, string userName) => new()
    {
        Id = Guid.CreateVersion7(),
        UserName = userName,
        NormalizedUserName = userName.ToUpperInvariant(),
        Email = email,
        NormalizedEmail = email.ToUpperInvariant(),
        SecurityStamp = Guid.NewGuid().ToString("N"),
        CreatedAt = Now,
    };

    private static RefreshToken ValidToken(Guid userId) => new()
    {
        Id = Guid.CreateVersion7(),
        UserId = userId,
        FamilyId = Guid.CreateVersion7(),
        TokenHash = RandomNumberGenerator.GetBytes(32),
        StampHash = new byte[16],
        CreatedAt = Now,
        ExpiresAt = Now.AddDays(14),
        FamilyExpiresAt = Now.AddDays(90),
    };

    private async Task<List<string>> QueryStringsAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(postgres.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(Ct);

        var values = new List<string>();
        while (await reader.ReadAsync(Ct))
        {
            values.Add(reader.GetString(0));
        }

        return values;
    }
}
