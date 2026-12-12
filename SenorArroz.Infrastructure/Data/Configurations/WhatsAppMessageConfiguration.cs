using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;

namespace SenorArroz.Infrastructure.Data.Configurations;

public class WhatsAppMessageConfiguration : IEntityTypeConfiguration<WhatsAppMessage>
{
    public void Configure(EntityTypeBuilder<WhatsAppMessage> builder)
    {
        builder.ToTable("whatsapp_message");

        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasColumnName("id");
        builder.Property(x => x.ConversationId).HasColumnName("conversation_id").IsRequired();
        builder.Property(x => x.WhatsAppMessageId).HasColumnName("whatsapp_message_id").HasMaxLength(128);
        builder.Property(x => x.Direction).HasColumnName("direction").HasMaxLength(20).IsRequired()
            .HasConversion(v => DirectionToDb(v), v => DirectionFromDb(v));
        builder.Property(x => x.Type).HasColumnName("type").HasMaxLength(20).IsRequired()
            .HasConversion(v => TypeToDb(v), v => TypeFromDb(v));
        builder.Property(x => x.TextBody).HasColumnName("text_body").HasMaxLength(4096).IsRequired();
        builder.Property(x => x.MediaId).HasColumnName("media_id").HasMaxLength(128);
        builder.Property(x => x.MediaUrl).HasColumnName("media_url").HasMaxLength(2048);
        builder.Property(x => x.MediaMimeType).HasColumnName("media_mime_type").HasMaxLength(120);
        builder.Property(x => x.MediaFileName).HasColumnName("media_file_name").HasMaxLength(255);
        builder.Property(x => x.MediaFileSize).HasColumnName("media_file_size");
        builder.Property(x => x.MediaSha256).HasColumnName("media_sha256").HasMaxLength(128);
        builder.Property(x => x.AudioTranscription).HasColumnName("audio_transcription");
        builder.Property(x => x.AudioTranscriptionStatus).HasColumnName("audio_transcription_status").HasMaxLength(20);
        builder.Property(x => x.AudioTranscriptionAttempts).HasColumnName("audio_transcription_attempts").HasDefaultValue(0);
        builder.Property(x => x.AudioTranscriptionNextAt).HasColumnName("audio_transcription_next_at");
        builder.HasIndex(x => new { x.AudioTranscriptionNextAt, x.Id }, "ix_whatsapp_audio_transcription_due")
            .HasFilter("audio_transcription_status IN ('pending', 'processing') AND hidden_at IS NULL AND audio_transcription_next_at IS NOT NULL");
        builder.Property(x => x.Status).HasColumnName("status").HasMaxLength(20).IsRequired()
            .HasConversion(v => StatusToDb(v), v => StatusFromDb(v));
        builder.Property(x => x.SentByUserId).HasColumnName("sent_by_user_id");
        builder.Property(x => x.Timestamp).HasColumnName("timestamp").IsRequired();
        builder.Property(x => x.RawPayload).HasColumnName("raw_payload").HasColumnType("jsonb");
        builder.Property(x => x.HiddenAt).HasColumnName("hidden_at");
        builder.Property(x => x.HiddenByUserId).HasColumnName("hidden_by_user_id");
        builder.Property(x => x.CustomerReaction).HasColumnName("customer_reaction").HasMaxLength(32);
        builder.Property(x => x.CustomerReactionAt).HasColumnName("customer_reaction_at");
        builder.Property(x => x.BusinessReaction).HasColumnName("business_reaction").HasMaxLength(32);
        builder.Property(x => x.BusinessReactionAt).HasColumnName("business_reaction_at");
        builder.Property(x => x.AiProcessingStatus).HasColumnName("ai_processing_status").HasMaxLength(32).HasConversion(v => v.ToString().ToLowerInvariant(), v => Enum.Parse<WhatsAppAiProcessingStatus>(v, true)).HasDefaultValue(WhatsAppAiProcessingStatus.NotApplicable);
        builder.Property(x => x.AiProcessedAt).HasColumnName("ai_processed_at");
        builder.Property(x => x.AiProcessingAttempts).HasColumnName("ai_processing_attempts").HasDefaultValue(0);
        builder.Property(x => x.AiProcessingError).HasColumnName("ai_processing_error").HasMaxLength(1000);
        builder.Property(x => x.SentByAi).HasColumnName("sent_by_ai").HasDefaultValue(false);
        builder.Property(x => x.AiProcessingStartedAt).HasColumnName("ai_processing_started_at");
        builder.Property(x => x.AiNextRetryAt).HasColumnName("ai_next_retry_at");
        builder.Property(x => x.AiGeneratedResponse).HasColumnName("ai_generated_response").HasMaxLength(4096);
        builder.Property(x => x.AiResponseAttentionVersion).HasColumnName("ai_response_attention_version");
        builder.Property(x => x.AiResponseAttemptId).HasColumnName("ai_response_attempt_id").HasMaxLength(64);
        builder.Property(x => x.AiResponseWhatsAppMessageId).HasColumnName("ai_response_whatsapp_message_id").HasMaxLength(128);
        builder.Property(x => x.AgentDispatchKey).HasColumnName("agent_dispatch_key").HasMaxLength(180);
        builder.Property(x => x.Source).HasColumnName("source").HasMaxLength(32).HasDefaultValue("api");
        builder.Property(x => x.IsHistorical).HasColumnName("is_historical").HasDefaultValue(false);
        builder.HasIndex(x => new { x.TenantId, x.ConversationId, x.WhatsAppMessageId }).IsUnique()
            .HasFilter("whatsapp_message_id IS NOT NULL AND whatsapp_message_id <> ''").HasDatabaseName("ux_whatsapp_message_conversation_meta_id");
        builder.Property(x => x.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("NOW()")
            .ValueGeneratedOnAdd()
            .Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);
        builder.Property(x => x.UpdatedAt).HasColumnName("updated_at").HasDefaultValueSql("NOW()")
            .ValueGeneratedOnAddOrUpdate()
            .Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);

        builder.HasOne(x => x.Conversation)
            .WithMany(x => x.Messages)
            .HasForeignKey(x => x.ConversationId)
            .OnDelete(DeleteBehavior.Cascade);
        builder.HasOne(x => x.SentByUser)
            .WithMany()
            .HasForeignKey(x => x.SentByUserId)
            .OnDelete(DeleteBehavior.SetNull);

        builder.HasIndex(x => new { x.TenantId, x.ConversationId, x.Timestamp, x.Id }, "ix_whatsapp_message_history").IsDescending(false, false, true, true).HasDatabaseName("ix_whatsapp_message_history");
        builder.HasIndex(x => new { x.TenantId, x.ConversationId, x.Timestamp, x.Id }, "ix_whatsapp_message_transfer_reason").IsDescending(false, false, true, true)
            .HasFilter("ai_processing_status = 'transferredtohuman' AND ai_processing_error IS NOT NULL").HasDatabaseName("ix_whatsapp_message_transfer_reason");
        builder.HasIndex(x => x.ConversationId).HasDatabaseName("idx_whatsapp_message_conversation");
        builder.HasIndex(x => x.WhatsAppMessageId).HasDatabaseName("idx_whatsapp_message_whatsapp_id");
        builder.HasIndex(x => x.MediaId).HasDatabaseName("idx_whatsapp_message_media_id");
        builder.HasIndex(x => x.Timestamp).HasDatabaseName("idx_whatsapp_message_timestamp");
        builder.HasIndex(x => x.AiProcessingStatus).HasDatabaseName("idx_whatsapp_message_ai_processing_status");
        builder.HasIndex(x => new { x.TenantId, x.AgentDispatchKey }).IsUnique().HasFilter("agent_dispatch_key IS NOT NULL").HasDatabaseName("ux_whatsapp_message_agent_dispatch_key");
    }

    private static string DirectionToDb(WhatsAppMessageDirection direction) => direction switch
    {
        WhatsAppMessageDirection.Inbound => "inbound",
        WhatsAppMessageDirection.Outbound => "outbound",
        _ => throw new ArgumentOutOfRangeException(nameof(direction)),
    };

    private static WhatsAppMessageDirection DirectionFromDb(string value) => value?.ToLowerInvariant() switch
    {
        "inbound" => WhatsAppMessageDirection.Inbound,
        "outbound" => WhatsAppMessageDirection.Outbound,
        _ => throw new ArgumentOutOfRangeException(nameof(value)),
    };

    private static string TypeToDb(WhatsAppMessageType type) => type switch
    {
        WhatsAppMessageType.Text => "text",
        WhatsAppMessageType.Image => "image",
        WhatsAppMessageType.Audio => "audio",
        WhatsAppMessageType.Video => "video",
        WhatsAppMessageType.Document => "document",
        WhatsAppMessageType.Sticker => "sticker",
        _ => throw new ArgumentOutOfRangeException(nameof(type)),
    };

    private static WhatsAppMessageType TypeFromDb(string value) => value?.ToLowerInvariant() switch
    {
        "text" => WhatsAppMessageType.Text,
        "image" => WhatsAppMessageType.Image,
        "audio" => WhatsAppMessageType.Audio,
        "video" => WhatsAppMessageType.Video,
        "document" => WhatsAppMessageType.Document,
        "sticker" => WhatsAppMessageType.Sticker,
        _ => throw new ArgumentOutOfRangeException(nameof(value)),
    };

    private static string StatusToDb(WhatsAppMessageStatus status) => status switch
    {
        WhatsAppMessageStatus.Received => "received",
        WhatsAppMessageStatus.Sent => "sent",
        WhatsAppMessageStatus.Delivered => "delivered",
        WhatsAppMessageStatus.Read => "read",
        WhatsAppMessageStatus.Failed => "failed",
        _ => throw new ArgumentOutOfRangeException(nameof(status)),
    };

    private static WhatsAppMessageStatus StatusFromDb(string value) => value?.ToLowerInvariant() switch
    {
        "received" => WhatsAppMessageStatus.Received,
        "sent" => WhatsAppMessageStatus.Sent,
        "delivered" => WhatsAppMessageStatus.Delivered,
        "read" => WhatsAppMessageStatus.Read,
        "failed" => WhatsAppMessageStatus.Failed,
        _ => throw new ArgumentOutOfRangeException(nameof(value)),
    };
}
