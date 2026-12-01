using FlowPilot.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace FlowPilot.Infrastructure.Persistence.Configurations;

/// <summary>
/// The <c>RefreshTokens</c> table (docs/features/auth.md §3.3). The rules that keep rows consistent live in
/// the database as check constraints, so even a hand-written SQL fix in the Neon editor can't break them.
/// </summary>
public sealed class RefreshTokenConfiguration : IEntityTypeConfiguration<RefreshToken>
{
    public const string TableName = "RefreshTokens";
    public const string ActiveFamilyIndex = "IX_RefreshTokens_FamilyId_Active";
    public const string TokenHashLengthCheck = "CK_RefreshTokens_TokenHash_Length";
    public const string StampHashLengthCheck = "CK_RefreshTokens_StampHash_Length";
    public const string ExpiryWithinFamilyCheck = "CK_RefreshTokens_ExpiresAt_WithinFamily";
    public const string RevocationConsistentCheck = "CK_RefreshTokens_Revocation_Consistent";

    public void Configure(EntityTypeBuilder<RefreshToken> builder)
    {
        builder.ToTable(TableName, table =>
        {
            table.HasCheckConstraint(TokenHashLengthCheck, $"octet_length(\"TokenHash\") = {RefreshToken.TokenHashLength}");
            table.HasCheckConstraint(StampHashLengthCheck, $"octet_length(\"StampHash\") = {RefreshToken.StampHashLength}");
            table.HasCheckConstraint(ExpiryWithinFamilyCheck, "\"ExpiresAt\" <= \"FamilyExpiresAt\"");
            // Revoked ⇔ has a reason: no "revoked for no reason" or "active but with a reason" rows.
            table.HasCheckConstraint(RevocationConsistentCheck, "(\"RevokedAt\" IS NULL) = (\"RevokedReason\" IS NULL)");
        });

        builder.HasKey(t => t.Id);
        builder.Property(t => t.Id).ValueGeneratedNever(); // Guid.CreateVersion7() in code

        builder.Property(t => t.TokenHash).IsRequired();
        builder.Property(t => t.StampHash).IsRequired();

        // Stored as text ("Rotated", "Logout", …) so rows are readable in the SQL editor.
        builder.Property(t => t.RevokedReason)
            .HasConversion<string>()
            .HasMaxLength(RefreshToken.RevokedReasonMaxLength);

        // The lookup key on every refresh. Unique: two rows with one hash would make a token ambiguous.
        builder.HasIndex(t => t.TokenHash).IsUnique();

        // Normally one row per family matches "active". Serves the per-request session check,
        // the grace check and family revocation, and stays tiny because revoked rows aren't in it.
        builder.HasIndex(t => t.FamilyId)
            .HasDatabaseName(ActiveFamilyIndex)
            .HasFilter("\"RevokedAt\" IS NULL");

        // No navigation properties: the token knows its owner's id, nothing more. Deleting the account
        // deletes its tokens, which is what makes account deletion end every session at once.
        // The FK also creates IX_RefreshTokens_UserId (revoke-all, cascade).
        builder.HasOne<ApplicationUser>()
            .WithMany()
            .HasForeignKey(t => t.UserId)
            .OnDelete(DeleteBehavior.Cascade);

        // ReplacedById: deliberately no foreign key, so the cleanup sweep can delete rows in any order.
    }
}
