using SenorArroz.Domain.Entities.Common;

namespace SenorArroz.Domain.Entities;

public sealed class StaffMfaAccount : TenantOwnedEntity
{
    public int UserId { get; set; }
    public string StateJson { get; set; } = "{}";
    public string? SessionPasswordMarker { get; set; }
    public Guid? WebSessionId { get; set; }
    public DateTime? WebStartedAt { get; set; }
    public DateTime? WebSeenAt { get; set; }
    public Guid? DeliverySessionId { get; set; }
    public DateTime? DeliveryStartedAt { get; set; }
    public DateTime? DeliverySeenAt { get; set; }
}
