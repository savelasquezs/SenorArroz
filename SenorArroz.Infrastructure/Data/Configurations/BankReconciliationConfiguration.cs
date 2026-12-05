using Microsoft.EntityFrameworkCore;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Entities.Common;
using System.Text.RegularExpressions;

namespace SenorArroz.Infrastructure.Data.Configurations;

internal static partial class BankReconciliationConfiguration
{
    public static void Apply(ModelBuilder model)
    {
        Map<BankTransferAlert>(model, "bank_transfer_alert");
        Map<BankPaymentReceipt>(model, "bank_payment_receipt");
        Map<BankReconciliationRun>(model, "bank_reconciliation_run");
        model.Entity<BankReconciliationRun>().HasIndex(x => new { x.TenantId, x.BranchId, x.BankId, x.PaymentDate }).IsUnique();
        Map<BankReconciliationMailbox>(model, "bank_reconciliation_mailbox");
        model.Entity<BankReconciliationMailbox>().Property(x => x.OAuthStateHash).HasColumnName("oauth_state_hash");
        model.Entity<BankReconciliationMailbox>().Property(x => x.OAuthExpiresAt).HasColumnName("oauth_expires_at");
        Map<BankReconciliationAudit>(model, "bank_reconciliation_audit");
    }

    private static void Map<TEntity>(ModelBuilder model, string table) where TEntity : TenantOwnedEntity
    {
        var entity = model.Entity<TEntity>();
        entity.ToTable(table);
        entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        foreach (var property in entity.Metadata.GetProperties())
            property.SetColumnName(Capital().Replace(property.Name, "_$1").ToLowerInvariant());
        entity.Property(x => x.CreatedAt).HasDefaultValueSql("now()");
        entity.Property(x => x.UpdatedAt).HasDefaultValueSql("now()");
    }

    [GeneratedRegex("(?<!^)([A-Z])")]
    private static partial Regex Capital();
}
