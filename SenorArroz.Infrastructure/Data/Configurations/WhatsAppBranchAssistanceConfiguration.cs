using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using SenorArroz.Domain.Entities;

namespace SenorArroz.Infrastructure.Data.Configurations;

public sealed class WhatsAppBranchAssistanceConfiguration : IEntityTypeConfiguration<WhatsAppBranchAssistance>
{
    public void Configure(EntityTypeBuilder<WhatsAppBranchAssistance> builder)
    {
        builder.ToTable("whatsapp_branch_assistance", table =>
        {
            table.HasCheckConstraint("ck_whatsapp_assistance_branches", "source_branch_id <> receiving_branch_id");
            table.HasCheckConstraint("ck_whatsapp_assistance_delivery", "delivery_surcharge BETWEEN 0 AND 1000000");
            table.HasCheckConstraint("ck_whatsapp_assistance_status", "status IN ('pending', 'active', 'rejected', 'ended', 'cancelled')");
        });
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasColumnName("id");
        builder.Property(x => x.TenantId).HasColumnName("tenant_id");
        builder.Property(x => x.SourceBranchId).HasColumnName("source_branch_id");
        builder.Property(x => x.ReceivingBranchId).HasColumnName("receiving_branch_id");
        builder.Property(x => x.BranchLineId).HasColumnName("branch_line_id");
        builder.Property(x => x.ReceiverDispatches).HasColumnName("receiver_dispatches");
        builder.Property(x => x.DeliverySurcharge).HasColumnName("delivery_surcharge");
        builder.Property(x => x.Status).HasColumnName("status").HasMaxLength(16).IsConcurrencyToken();
        builder.Property(x => x.RequestedById).HasColumnName("requested_by_id");
        builder.Property(x => x.DecidedById).HasColumnName("decided_by_id");
        builder.Property(x => x.DecidedAt).HasColumnName("decided_at");
        builder.Property(x => x.EndedById).HasColumnName("ended_by_id");
        builder.Property(x => x.EndedAt).HasColumnName("ended_at");
        builder.Property(x => x.CreatedAt).HasColumnName("created_at");
        builder.Property(x => x.UpdatedAt).HasColumnName("updated_at");
        builder.HasIndex(x => new { x.TenantId, x.SourceBranchId }).IsUnique()
            .HasFilter("status IN ('pending', 'active')").HasDatabaseName("ux_whatsapp_assistance_open_source");
        builder.HasIndex(x => new { x.TenantId, x.ReceivingBranchId, x.Status })
            .HasDatabaseName("ix_whatsapp_assistance_receiver");
        builder.HasOne<WhatsAppBranchSetting>().WithMany().HasForeignKey(x => x.BranchLineId).OnDelete(DeleteBehavior.Restrict);
    }
}
