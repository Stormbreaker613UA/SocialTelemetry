using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using SocialTelemetry.Domain.Journal;

namespace SocialTelemetry.Infrastructure.Persistence.Configurations;

public sealed class JournalEntryConfiguration : IEntityTypeConfiguration<JournalEntry>, IEntityTypeConfiguration<JournalSource>
{
    public void Configure(EntityTypeBuilder<JournalEntry> builder)
    {
        builder.HasOne(row => row.UserProfile).WithMany().HasForeignKey(row => row.UserProfileId)
            .OnDelete(DeleteBehavior.Cascade);
        builder.HasOne(row => row.Person).WithMany().HasForeignKey(row => row.PersonId)
            .OnDelete(DeleteBehavior.SetNull);
    }

    public void Configure(EntityTypeBuilder<JournalSource> builder)
    {
        builder.HasKey(row => new { row.JournalEntryId, row.Kind, row.SourceId });
        builder.HasOne(row => row.Entry).WithMany(row => row.Sources).HasForeignKey(row => row.JournalEntryId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
