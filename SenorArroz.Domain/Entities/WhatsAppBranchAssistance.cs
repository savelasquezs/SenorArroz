using SenorArroz.Domain.Entities.Common;

namespace SenorArroz.Domain.Entities;

public sealed class WhatsAppBranchAssistance : TenantOwnedEntity
{
    public int SourceBranchId { get; set; }
    public int ReceivingBranchId { get; set; }
    public int BranchLineId { get; set; }
    public bool ReceiverDispatches { get; set; }
    public int DeliverySurcharge { get; set; }
    public string Status { get; set; } = "pending";
    public int RequestedById { get; set; }
    public int? DecidedById { get; set; }
    public DateTime? DecidedAt { get; set; }
    public int? EndedById { get; set; }
    public DateTime? EndedAt { get; set; }
}
