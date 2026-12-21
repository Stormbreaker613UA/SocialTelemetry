using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using SocialTelemetry.Domain.Interactions;

namespace SocialTelemetry.Infrastructure.Persistence.Configurations;

public sealed class InteractionAnalysisConfiguration : IEntityTypeConfiguration<InteractionAnalysis>
{
    public void Configure(EntityTypeBuilder<InteractionAnalysis> builder)
    {
        builder.Property(analysis => analysis.PromptVersion).HasMaxLength(64);
        builder.Property(analysis => analysis.ContextFingerprint).HasMaxLength(64);

        builder.HasOne(analysis => analysis.Interaction)
            .WithMany(interaction => interaction.Analyses)
            .HasForeignKey(analysis => analysis.InteractionId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasMany(analysis => analysis.ConversationMessages)
            .WithOne(message => message.InteractionAnalysis)
            .HasForeignKey(message => message.InteractionAnalysisId)
            .OnDelete(DeleteBehavior.SetNull);
    }
}

public sealed class AnalysisConversationMessageConfiguration : IEntityTypeConfiguration<AnalysisConversationMessage>
{
    public void Configure(EntityTypeBuilder<AnalysisConversationMessage> builder)
    {
        builder.HasIndex(message => new { message.InteractionId, message.CreatedAt, message.Id });
        builder.HasIndex(message => message.ReplyToMessageId).IsUnique();
        builder.HasOne<AnalysisConversationMessage>().WithOne()
            .HasForeignKey<AnalysisConversationMessage>(message => message.ReplyToMessageId)
            .OnDelete(DeleteBehavior.NoAction);
        builder.Property(message => message.LastFailureCode).HasMaxLength(64);
        builder.HasOne(message => message.Interaction)
            .WithMany()
            .HasForeignKey(message => message.InteractionId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
