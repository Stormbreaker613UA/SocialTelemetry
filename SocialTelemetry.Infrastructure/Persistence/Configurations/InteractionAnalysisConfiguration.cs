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
        builder.HasIndex(message => new { message.ChatId, message.CreatedAt, message.Id });
        builder.HasIndex(message => message.ReplyToMessageId).IsUnique();
        builder.HasOne<AnalysisConversationMessage>().WithOne()
            .HasForeignKey<AnalysisConversationMessage>(message => message.ReplyToMessageId)
            .OnDelete(DeleteBehavior.NoAction);
        builder.Property(message => message.LastFailureCode).HasMaxLength(64);
        builder.HasOne(message => message.Chat)
            .WithMany()
            .HasForeignKey(message => message.ChatId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class ChatConfiguration : IEntityTypeConfiguration<Chat>, IEntityTypeConfiguration<ChatSummary>
{
    public void Configure(EntityTypeBuilder<Chat> builder)
    {
        builder.Property(chat => chat.Id).ValueGeneratedNever();
        builder.ToTable("Chats", table => table.HasCheckConstraint("CK_Chats_OneParent",
            """
            (CASE WHEN "InteractionId" IS NULL THEN 0 ELSE 1 END +
             CASE WHEN "PersonId" IS NULL THEN 0 ELSE 1 END +
             CASE WHEN "UserProfileId" IS NULL THEN 0 ELSE 1 END) = 1
            """));
        builder.HasOne(chat => chat.Interaction).WithOne().HasForeignKey<Chat>(chat => chat.InteractionId)
            .OnDelete(DeleteBehavior.Cascade);
        builder.HasOne(chat => chat.Person).WithOne().HasForeignKey<Chat>(chat => chat.PersonId)
            .OnDelete(DeleteBehavior.Cascade);
        builder.HasOne(chat => chat.UserProfile).WithMany().HasForeignKey(chat => chat.UserProfileId)
            .OnDelete(DeleteBehavior.Cascade);
    }

    public void Configure(EntityTypeBuilder<ChatSummary> builder)
    {
        builder.HasKey(summary => summary.ChatId);
        builder.Property(summary => summary.ChatId).ValueGeneratedNever();
        builder.HasOne(summary => summary.Chat).WithOne().HasForeignKey<ChatSummary>(summary => summary.ChatId)
            .OnDelete(DeleteBehavior.Cascade);
        builder.Property(summary => summary.Version).IsConcurrencyToken();
        builder.Property(summary => summary.Provider).HasMaxLength(200);
        builder.Property(summary => summary.Model).HasMaxLength(200);
    }
}
