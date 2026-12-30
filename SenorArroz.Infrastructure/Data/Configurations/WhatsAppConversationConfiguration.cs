using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;
using SenorArroz.Domain.Helpers;

namespace SenorArroz.Infrastructure.Data.Configurations;

public class WhatsAppConversationConfiguration : IEntityTypeConfiguration<WhatsAppConversation>
{
    public void Configure(EntityTypeBuilder<WhatsAppConversation> builder)
    {
        builder.ToTable("whatsapp_conversation");

        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasColumnName("id");
        builder.Property(x => x.TenantId).HasColumnName("tenant_id").IsRequired().HasDefaultValue(1);
        builder.Property(x => x.ChannelSettingId).HasColumnName("channel_setting_id");
        builder.Property(x => x.BranchLineId).HasColumnName("branch_line_id");
        builder.Property(x => x.BranchId).HasColumnName("branch_id").IsRequired();
        builder.Property(x => x.OperationalBranchId).HasColumnName("operational_branch_id");
        builder.Property(x => x.CustomerId).HasColumnName("customer_id");
        builder.Property(x => x.PhoneNumber).HasColumnName("phone_number").HasMaxLength(32);
        builder.Property(x => x.WhatsAppUserId).HasColumnName("whatsapp_user_id").HasMaxLength(256);
        builder.Property(x => x.WhatsAppUsername).HasColumnName("whatsapp_username").HasMaxLength(64);
        builder.Property(x => x.ContactName).HasColumnName("contact_name").HasMaxLength(150);
        builder.Property(x => x.Status).HasColumnName("status").HasMaxLength(20).IsRequired()
            .HasConversion(v => StatusToDb(v), v => StatusFromDb(v));
        builder.Property(x => x.LastMessageAt).HasColumnName("last_message_at");
        builder.Property(x => x.IsPinned).HasColumnName("is_pinned").HasDefaultValue(false);
        builder.Property(x => x.LastMessagePreview).HasColumnName("last_message_preview").HasMaxLength(WhatsAppMessagePreview.MaxLength);
        builder.Property(x => x.UnreadCount).HasColumnName("unread_count").HasDefaultValue(0);
        builder.Property(x => x.LastCustomerMessageAt).HasColumnName("last_customer_message_at");
        builder.Property(x => x.IsSupplier).HasColumnName("is_supplier");
        builder.Property(x => x.PendingOrderMarkedAt).HasColumnName("pending_order_marked_at");
        builder.Property(x => x.IsPaymentPending).HasColumnName("is_payment_pending");
        builder.Property(x => x.NeedsHumanResponse).HasColumnName("needs_human_response").HasDefaultValue(false);
        builder.Property(x => x.AttentionRevision).HasColumnName("attention_revision").HasDefaultValue(0L).IsConcurrencyToken();
        builder.Property(x => x.AttentionMode).HasColumnName("attention_mode").HasMaxLength(32).HasConversion(v => v.ToString().ToLowerInvariant(), v => Enum.Parse<WhatsAppAttentionMode>(v, true)).HasDefaultValue(WhatsAppAttentionMode.Ai);
        builder.Property(x => x.AssignedUserId).HasColumnName("assigned_user_id");
        builder.Property(x => x.AiPausedAt).HasColumnName("ai_paused_at");
        builder.Property(x => x.HumanAssignedAt).HasColumnName("human_assigned_at");
        builder.Property(x => x.ClosedAt).HasColumnName("closed_at");
        builder.Property(x => x.AttentionModeUpdatedAt).HasColumnName("attention_mode_updated_at").HasDefaultValueSql("NOW()");
        builder.Property(x => x.AttentionModeUpdatedByUserId).HasColumnName("attention_mode_updated_by_user_id");
        builder.Property(x => x.AiOrderState).HasColumnName("ai_order_state").HasColumnType("jsonb");
        builder.Property(x => x.AiOrderStateUpdatedAt).HasColumnName("ai_order_state_updated_at");
        builder.Property(x => x.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("NOW()")
            .ValueGeneratedOnAdd()
            .Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);
        builder.Property(x => x.UpdatedAt).HasColumnName("updated_at").HasDefaultValueSql("NOW()")
            .ValueGeneratedOnAddOrUpdate()
            .Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);

        builder.HasOne(x => x.Branch)
            .WithMany(b => b.WhatsAppConversations)
            .HasForeignKey(x => x.BranchId)
            .OnDelete(DeleteBehavior.Cascade);
        builder.HasOne(x => x.OperationalBranch).WithMany().HasForeignKey(x => x.OperationalBranchId).OnDelete(DeleteBehavior.SetNull);
        builder.HasOne(x => x.ChannelSetting).WithMany().HasForeignKey(x => x.ChannelSettingId).OnDelete(DeleteBehavior.SetNull);
        builder.HasOne(x => x.BranchLine).WithMany().HasForeignKey(x => x.BranchLineId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne(x => x.Customer)
            .WithMany()
            .HasForeignKey(x => x.CustomerId)
            .OnDelete(DeleteBehavior.SetNull);
        builder.HasOne(x => x.AssignedUser).WithMany().HasForeignKey(x => x.AssignedUserId).OnDelete(DeleteBehavior.SetNull);
        builder.HasOne(x => x.AttentionModeUpdatedByUser).WithMany().HasForeignKey(x => x.AttentionModeUpdatedByUserId).OnDelete(DeleteBehavior.SetNull);

        builder.HasIndex(x => x.BranchId).HasDatabaseName("idx_whatsapp_conversation_branch");
        builder.HasIndex(x => new { x.TenantId, x.AssignedUserId, x.AttentionMode, x.LastMessageAt, x.Id })
            .IsDescending(false, false, false, true, true).HasDatabaseName("ix_whatsapp_conversation_inbox");
        builder.HasIndex(x => new { x.TenantId, x.ChannelSettingId }).HasDatabaseName("ix_whatsapp_conversation_tenant_channel");
        builder.HasIndex(x => x.OperationalBranchId).HasDatabaseName("ix_whatsapp_conversation_operational_branch");
        builder.HasIndex(x => new { x.BranchId, x.PhoneNumber })
            .IsUnique()
            .HasFilter("channel_setting_id IS NULL AND branch_line_id IS NULL AND phone_number IS NOT NULL AND phone_number <> ''")
            .HasDatabaseName("idx_whatsapp_conversation_branch_phone");
        builder.HasIndex(x => new { x.BranchId, x.WhatsAppUserId })
            .IsUnique()
            .HasFilter("channel_setting_id IS NULL AND branch_line_id IS NULL AND whatsapp_user_id IS NOT NULL AND whatsapp_user_id <> ''")
            .HasDatabaseName("uq_whatsapp_conversation_branch_user_id");
        builder.HasIndex(x => new { x.BranchLineId, x.PhoneNumber }).IsUnique()
            .HasFilter("branch_line_id IS NOT NULL AND phone_number IS NOT NULL AND phone_number <> ''")
            .HasDatabaseName("ux_whatsapp_conversation_branch_line_phone");
        builder.HasIndex(x => new { x.BranchLineId, x.WhatsAppUserId }).IsUnique()
            .HasFilter("branch_line_id IS NOT NULL AND whatsapp_user_id IS NOT NULL AND whatsapp_user_id <> ''")
            .HasDatabaseName("ux_whatsapp_conversation_branch_line_user");
        builder.HasIndex(x => new { x.ChannelSettingId, x.PhoneNumber }).IsUnique()
            .HasFilter("channel_setting_id IS NOT NULL AND phone_number IS NOT NULL AND phone_number <> ''")
            .HasDatabaseName("uq_whatsapp_conversation_channel_phone");
        builder.HasIndex(x => new { x.ChannelSettingId, x.WhatsAppUserId }).IsUnique()
            .HasFilter("channel_setting_id IS NOT NULL AND whatsapp_user_id IS NOT NULL AND whatsapp_user_id <> ''")
            .HasDatabaseName("uq_whatsapp_conversation_channel_user_id");
        builder.HasIndex(x => new { x.BranchId, x.WhatsAppUsername })
            .HasDatabaseName("idx_whatsapp_conversation_branch_username");
        builder.HasIndex(x => x.LastMessageAt).HasDatabaseName("idx_whatsapp_conversation_last_message_at");
        builder.HasIndex(x => x.AssignedUserId).HasDatabaseName("idx_whatsapp_conversation_assigned_user");
        builder.HasIndex(x => x.AttentionModeUpdatedByUserId).HasDatabaseName("idx_whatsapp_conversation_attention_updated_by");
    }

    private static string StatusToDb(WhatsAppConversationStatus status) => status switch
    {
        WhatsAppConversationStatus.Open => "open",
        WhatsAppConversationStatus.Pending => "pending",
        WhatsAppConversationStatus.Closed => "closed",
        WhatsAppConversationStatus.Archived => "archived",
        _ => throw new ArgumentOutOfRangeException(nameof(status)),
    };

    private static WhatsAppConversationStatus StatusFromDb(string value) => value?.ToLowerInvariant() switch
    {
        "open" => WhatsAppConversationStatus.Open,
        "pending" => WhatsAppConversationStatus.Pending,
        "closed" => WhatsAppConversationStatus.Closed,
        "archived" => WhatsAppConversationStatus.Archived,
        _ => throw new ArgumentOutOfRangeException(nameof(value)),
    };
}
