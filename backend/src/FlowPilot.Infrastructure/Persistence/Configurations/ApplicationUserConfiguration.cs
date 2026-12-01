using FlowPilot.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace FlowPilot.Infrastructure.Persistence.Configurations;

/// <summary>Our changes to Identity's <c>AspNetUsers</c> mapping (docs/features/auth.md §3.2).</summary>
public sealed class ApplicationUserConfiguration : IEntityTypeConfiguration<ApplicationUser>
{
    public void Configure(EntityTypeBuilder<ApplicationUser> builder)
    {
        // Ids come from Guid.CreateVersion7() in IdentityService (time-ordered, index-friendly).
        builder.Property(u => u.Id).ValueGeneratedNever();

        builder.Property(u => u.CreatedAt).IsRequired();

        // Identity creates EmailIndex as non-unique. "One account per email" should be a database rule,
        // not only an application check, or two racing registrations could both succeed.
        builder.HasIndex(u => u.NormalizedEmail).HasDatabaseName("EmailIndex").IsUnique();
    }
}
