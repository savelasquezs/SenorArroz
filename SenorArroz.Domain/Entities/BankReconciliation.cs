using SenorArroz.Domain.Entities.Common;

namespace SenorArroz.Domain.Entities;

public sealed class BankTransferAlert : TenantOwnedEntity
{
    public string MessageKey { get; set; } = "";
    public string Format { get; set; } = "";
    public string Account { get; set; } = "";
    public decimal Amount { get; set; }
    public DateOnly OperationDate { get; set; }
    public short Minute { get; set; }
    public string Payer { get; set; } = "";
    public string? Reference { get; set; }
    public string? SourceAccountHash { get; set; }
    public string? DestinationCode { get; set; }
}

public sealed class BankPaymentReceipt : TenantOwnedEntity
{
    public int BankPaymentId { get; set; }
    public int? MessageId { get; set; }
    public int? ConversationId { get; set; }
    public string? ImageHash { get; set; }
    public string? ReadingJson { get; set; }
    public int ReadingAttempts { get; set; }
    public int? AlertId { get; set; }
    public string Status { get; set; } = "pending";
    public string? Rule { get; set; }
    public DateTime NextCheckAt { get; set; }
    public bool AutoBlocked { get; set; }
    public bool RequiresManualConfirmation { get; set; }
    public bool IsInferred { get; set; }
    public int? ReceiptDeliverymanId { get; set; }
}

public sealed class BankReconciliationRun : TenantOwnedEntity
{
    public int BranchId { get; set; }
    public int BankId { get; set; }
    public DateOnly PaymentDate { get; set; }
    public int AfterPaymentId { get; set; }
    public int LastPaymentId { get; set; }
    public int[] ReviewPaymentIds { get; set; } = [];
    public DateTime RequestedAt { get; set; }
    public DateTime? ScannedAt { get; set; }
    public int? ConfirmRequestedById { get; set; }
    public bool ReprocessExact { get; set; }
    public bool ConfirmAmountGroups { get; set; }
    public short CompletedStages { get; set; }
}

public sealed class BankReconciliationMailbox : TenantOwnedEntity
{
    public string? ProtectedRefreshToken { get; set; }
    public string? SourceKey { get; set; }
    public string? MailboxObjectId { get; set; }
    public bool IsCaughtUp { get; set; }
    public string? OAuthStateHash { get; set; }
    public string? ProtectedVerifier { get; set; }
    public DateTime? OAuthExpiresAt { get; set; }
    public string? SubscriptionId { get; set; }
    public DateTime? SubscriptionExpiresAt { get; set; }
    public string? DeltaLink { get; set; }
    public DateTime NextSyncAt { get; set; }
}

public sealed class BankReconciliationAudit : TenantOwnedEntity
{
    public int BankPaymentId { get; set; }
    public int? MessageId { get; set; }
    public int? AlertId { get; set; }
    public int? UserId { get; set; }
    public string Action { get; set; } = "";
}
