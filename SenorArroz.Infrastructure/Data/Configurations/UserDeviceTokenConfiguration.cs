using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using SenorArroz.Domain.Entities;

namespace SenorArroz.Infrastructure.Data.Configurations;

public class UserDeviceTokenConfiguration : IEntityTypeConfiguration<UserDeviceToken>
{
    public void Configure(EntityTypeBuilder<UserDeviceToken> builder)
    {
        builder.ToTable("user_device_token");

        builder.HasKey(t => t.Id);
        builder.Property(t => t.Id).HasColumnName("id");

        builder.Property(t => t.UserId).HasColumnName("user_id").IsRequired();
        builder.Property(t => t.TenantId).HasColumnName("tenant_id").IsRequired();
        builder.Property(t => t.Token).HasColumnName("token").HasMaxLength(512).IsRequired();
        builder.Property(t => t.Platform).HasColumnName("platform").HasMaxLength(20).HasDefaultValue("android");
        builder.Property(t => t.PhoneCheckHash).HasColumnName("phone_check_hash").HasMaxLength(64).IsConcurrencyToken();
        builder.Property(t => t.PhoneCheckDevice).HasColumnName("phone_check_device").HasMaxLength(64);
        builder.Property(t => t.PhoneCheckUntil).HasColumnName("phone_check_until");
        builder.Property(t => t.LastSeenAt).HasColumnName("last_seen_at").HasDefaultValueSql("NOW()");

        builder.Property(t => t.CreatedAt)
            .HasColumnName("created_at")
            .HasDefaultValueSql("NOW()")
            .ValueGeneratedOnAdd()
            .Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);

        builder.Property(t => t.UpdatedAt)
            .HasColumnName("updated_at")
            .HasDefaultValueSql("NOW()")
            .ValueGeneratedOnAddOrUpdate()
            .Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);

        builder.HasOne(t => t.User)
            .WithMany(u => u.DeviceTokens)
            .HasForeignKey(t => new { t.TenantId, t.UserId })
            .HasPrincipalKey(u => new { u.TenantId, u.Id })
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne(t => t.Tenant)
            .WithMany(tenant => tenant.UserDeviceTokens)
            .HasForeignKey(t => t.TenantId)
            .OnDelete(DeleteBehavior.Restrict);

        // Un usuario puede tener varios dispositivos pero no duplicar el mismo token
        builder.HasIndex(t => new { t.TenantId, t.Token }).IsUnique().HasDatabaseName("uq_user_device_token_token");
        builder.HasIndex(t => t.UserId).HasDatabaseName("idx_user_device_token_user");
        builder.HasIndex(t => new { t.TenantId, t.UserId }).HasDatabaseName("idx_user_device_token_tenant_user");
    }
}
