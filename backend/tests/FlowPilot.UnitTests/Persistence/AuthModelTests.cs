using FlowPilot.Infrastructure.Identity;
using FlowPilot.Infrastructure.Persistence;
using FlowPilot.Infrastructure.Persistence.Configurations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

namespace FlowPilot.UnitTests.Persistence;

/// <summary>
/// Checks the EF model behind the auth tables (docs/features/auth.md §3.2–3.3) without a database.
/// Uses the design-time model, which keeps check constraints and index filters that the runtime model drops.
/// The real schema is checked again against Postgres by the integration tests once the migration exists.
/// </summary>
public sealed class AuthModelTests : IDisposable
{
    private readonly AppDbContext _db = new(
        new DbContextOptionsBuilder<AppDbContext>().UseNpgsql("Host=unused.invalid;Database=unused").Options);

    private IModel Model => _db.GetService<IDesignTimeModel>().Model;

    private IEntityType Tokens => Model.FindEntityType(typeof(RefreshToken)).ShouldNotBeNull();

    [Fact]
    public void Every_model_change_is_covered_by_a_migration()
    {
        // Compares the model with the latest migration snapshot; no database needed. Fails when someone
        // changes an entity or configuration and forgets `dotnet ef migrations add`.
        _db.Database.HasPendingModelChanges().ShouldBeFalse();
    }

    [Fact]
    public void Has_identity_user_tables_but_no_role_tables()
    {
        var tables = Model.GetEntityTypes().Select(e => e.GetTableName()).ToList();

        tables.ShouldBe(
            ["AspNetUsers", "AspNetUserClaims", "AspNetUserLogins", "AspNetUserTokens", "RefreshTokens"],
            ignoreOrder: true);
    }

    [Fact]
    public void Email_index_is_unique()
    {
        var users = Model.FindEntityType(typeof(ApplicationUser)).ShouldNotBeNull();

        users.GetIndexes().Single(i => i.GetDatabaseName() == "EmailIndex").IsUnique.ShouldBeTrue();
        users.GetIndexes().Single(i => i.GetDatabaseName() == "UserNameIndex").IsUnique.ShouldBeTrue();
    }

    [Fact]
    public void Ids_are_generated_by_our_code_not_the_database()
    {
        Model.FindEntityType(typeof(ApplicationUser))!.FindProperty(nameof(ApplicationUser.Id))!
            .ValueGenerated.ShouldBe(ValueGenerated.Never);
        Tokens.FindProperty(nameof(RefreshToken.Id))!.ValueGenerated.ShouldBe(ValueGenerated.Never);
    }

    [Fact]
    public void Token_hash_is_required_and_unique()
    {
        Tokens.FindProperty(nameof(RefreshToken.TokenHash))!.IsNullable.ShouldBeFalse();
        Tokens.FindProperty(nameof(RefreshToken.StampHash))!.IsNullable.ShouldBeFalse();

        var index = Tokens.GetIndexes().Single(i => i.Properties.Single().Name == nameof(RefreshToken.TokenHash));
        index.IsUnique.ShouldBeTrue();
        index.GetDatabaseName().ShouldBe("IX_RefreshTokens_TokenHash");
    }

    [Fact]
    public void Family_index_covers_only_active_rows()
    {
        var index = Tokens.GetIndexes().Single(i => i.GetDatabaseName() == RefreshTokenConfiguration.ActiveFamilyIndex);

        index.Properties.Single().Name.ShouldBe(nameof(RefreshToken.FamilyId));
        index.IsUnique.ShouldBeFalse(); // the grace path can leave two active siblings
        index.GetFilter().ShouldBe("\"RevokedAt\" IS NULL");
    }

    [Fact]
    public void Deleting_the_user_cascades_to_their_tokens()
    {
        var fk = Tokens.GetForeignKeys().ShouldHaveSingleItem(); // and none on ReplacedById

        fk.PrincipalEntityType.ClrType.ShouldBe(typeof(ApplicationUser));
        fk.Properties.Single().Name.ShouldBe(nameof(RefreshToken.UserId));
        fk.DeleteBehavior.ShouldBe(DeleteBehavior.Cascade);
        Tokens.GetIndexes().ShouldContain(i => i.GetDatabaseName() == "IX_RefreshTokens_UserId");
    }

    [Fact]
    public void Revoked_reason_is_stored_as_short_text()
    {
        var property = Tokens.FindProperty(nameof(RefreshToken.RevokedReason))!;

        property.IsNullable.ShouldBeTrue();
        property.GetMaxLength().ShouldBe(20);
        property.GetProviderClrType().ShouldBe(typeof(string));
    }

    [Fact]
    public void Check_constraints_guard_row_consistency()
    {
        var checks = Tokens.GetCheckConstraints().ToDictionary(c => c.ModelName, c => c.Sql);

        checks.Count.ShouldBe(4);
        checks[RefreshTokenConfiguration.TokenHashLengthCheck].ShouldBe("octet_length(\"TokenHash\") = 32");
        checks[RefreshTokenConfiguration.StampHashLengthCheck].ShouldBe("octet_length(\"StampHash\") = 16");
        checks[RefreshTokenConfiguration.ExpiryWithinFamilyCheck].ShouldBe("\"ExpiresAt\" <= \"FamilyExpiresAt\"");
        checks[RefreshTokenConfiguration.RevocationConsistentCheck]
            .ShouldBe("(\"RevokedAt\" IS NULL) = (\"RevokedReason\" IS NULL)");
    }

    [Fact]
    public void Generated_sql_matches_the_spec()
    {
        // The DDL EF would run for an empty database: a preview of what the migration will contain.
        var sql = _db.Database.GenerateCreateScript();

        sql.ShouldContain("CREATE UNIQUE INDEX \"EmailIndex\"");
        sql.ShouldContain("CREATE UNIQUE INDEX \"IX_RefreshTokens_TokenHash\"");
        sql.ShouldContain("CREATE INDEX \"IX_RefreshTokens_FamilyId_Active\" ON \"RefreshTokens\" (\"FamilyId\") WHERE \"RevokedAt\" IS NULL");
        sql.ShouldContain("\"TokenHash\" bytea NOT NULL");
        sql.ShouldContain("\"CreatedAt\" timestamp with time zone NOT NULL");
        sql.ShouldContain("\"RevokedReason\" character varying(20)");
        sql.ShouldContain("ON DELETE CASCADE");
        sql.ShouldNotContain("AspNetRoles");
    }

    public void Dispose() => _db.Dispose();
}
