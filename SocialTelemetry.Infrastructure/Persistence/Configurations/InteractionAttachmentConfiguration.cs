using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using SocialTelemetry.Domain.Interactions;

namespace SocialTelemetry.Infrastructure.Persistence.Configurations;

public sealed class InteractionAttachmentConfiguration : IEntityTypeConfiguration<InteractionAttachment>
{
    public void Configure(EntityTypeBuilder<InteractionAttachment> builder)
    {
        builder.ToTable("InteractionAttachments", table => table.HasCheckConstraint("CK_Attachments_OneParent",
            """("InteractionId" IS NULL) <> ("ChatId" IS NULL)"""));
        builder.HasOne(row => row.Interaction).WithMany(row => row.Attachments).HasForeignKey(row => row.InteractionId)
            .OnDelete(DeleteBehavior.Cascade);
        builder.HasOne(row => row.Chat).WithMany().HasForeignKey(row => row.ChatId)
            .OnDelete(DeleteBehavior.Cascade);
        builder.Property(attachment => attachment.Status)
            .HasConversion<int>()
            .HasDefaultValue(AttachmentStatus.Ready)
            .HasSentinel(AttachmentStatus.Ready)
            .IsConcurrencyToken();
    }
}
