using SenorArroz.Domain.Entities.Common;

namespace SenorArroz.Domain.Entities;

public sealed class DeliveryCaseAccess : ITenantOwned
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public int TenantId { get; set; }
    public long IncidentId { get; set; }
    public int BranchId { get; set; }
    public int DeliverymanId { get; set; }
    public DateTime ReferredAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public DateTime? RevokedAt { get; set; }
    public DateTime? ReadAt { get; set; }
    public DateTime? LastAccessAt { get; set; }
    public int Views { get; set; }
    public string? PhoneTag { get; set; }
    public string? Challenge { get; set; }
    public DateTime? CodeUntil { get; set; }
    public DateTime? SentAt { get; set; }
    public int Attempts { get; set; }
    public int Sends { get; set; }
    public string State { get; set; } = "pending";
    public int Retries { get; set; }
    public DateTime NextAttempt { get; set; }
    public string? MessageId { get; set; }
    public Guid Revision { get; set; } = Guid.NewGuid();
    public DeliveryTrackingIncident Incident { get; set; } = null!;
    public void Revoke(DateTime now)
    {
        RevokedAt = now;
        Challenge = null;
        State = "revoked";
        Revision = Guid.NewGuid();
    }

    public bool Available(DateTime now) => RevokedAt == null && now >= ReferredAt && now < ExpiresAt;
}

public sealed class DeliveryCaseContact : ITenantOwned
{
    public int TenantId { get; set; }
    public int UserId { get; set; }
    public string PhoneTag { get; set; } = "";
    public DateTime? VerifiedAt { get; set; }
    public string? Challenge { get; set; }
    public DateTime SentAt { get; set; }
    public int Attempts { get; set; }
    public int Sends { get; set; }
    public Guid Revision { get; set; } = Guid.NewGuid();
}
