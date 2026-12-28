using SenorArroz.Domain.Entities.Common;

namespace SenorArroz.Domain.Entities;

public sealed class DisciplinaryCase : ITenantOwned
{
    public Guid Id { get; set; }
    public int TenantId { get; set; }
    public int BranchId { get; set; }
    public int UserId { get; set; }
    public string Employee { get; set; } = "";
    public string State { get; set; } = "draft";
    public long Version { get; set; }
    public DateTime UpdatedAt { get; set; }
    public string Content { get; set; } = "{}";
    public string? Summary { get; private set; }
    public DateTime? DueAt { get; set; }
}

public sealed class DisciplinarySource : ITenantOwned
{
    public int TenantId { get; set; }
    public long IncidentId { get; set; }
    public Guid CaseId { get; set; }
    public string Snapshot { get; set; } = "";
}

public sealed record CaseFact(Guid Id, DateOnly? Day, string Story, long? IncidentId, string[] Articles, string? Observation = null, DeliveryStayReview? StayContext = null);
public sealed record DeliveryStayReview(DateTime StartedAt, DateTime EndedAt, decimal? CenterLatitude, decimal? CenterLongitude,
    double RadiusMeters, DeliveryStayOrder[] Orders, string Lunch, string Leave, string Assessment);
public sealed record DeliveryStayOrder(int OrderId, string Role, string Label, decimal? Latitude, decimal? Longitude, string? Address = null);
public sealed record CaseAttachment(Guid Id, Guid FactId, string Name, string Mime, string Key, int Size, string Digest, int Author, DateTime At, long? Generation = null);
public sealed record CaseActivity(string Kind, int Actor, DateTime At, long Version, string? Text = null);
public sealed class DisciplinaryNotice : ITenantOwned
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public int TenantId { get; set; }
    public Guid CaseId { get; set; }
    public Guid DocumentId { get; set; }
    public int UserId { get; set; }
    public string PhoneTag { get; set; } = "";
    public string Status { get; set; } = "pending";
    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public DateTime NextAttempt { get; set; }
    public DateTime? RevokedAt { get; set; }
    public DateTime? AccessedAt { get; set; }
    public string? MessageId { get; set; }
    public string? Challenge { get; set; }
    public DateTime? SentAt { get; set; }
    public DateTime? CodeUntil { get; set; }
    public int Attempts { get; set; }
    public int Sends { get; set; }
    public Guid Revision { get; set; } = Guid.NewGuid();

    public bool Available(DateTime now,bool paired=false) => RevokedAt==null && ExpiresAt>now &&
        (Status is "pdf" or "accepted" or "delivered" or "uncertain" || paired && Status is "failed" or "pending" or "sending");
}

public sealed class DisciplinaryDocument : ITenantOwned
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public int TenantId { get; set; }
    public Guid CaseId { get; set; }
    public byte[] Pdf { get; set; } = [];
}

public sealed record CasePublication(Guid Id, string Kind, long Version, DateTime At, string Signer, string Text,
    string[] Findings, string? Review, Guid[] Files, long[] Sources, DateTime? DeliveredAt = null, string? Receipt = null,
    string? Outcome = null, CaseDelivery? Delivery = null, DateTime? ClosedAt = null, Guid? ClosureId = null, Guid? EvidenceNoticeId = null,
    DateOnly? VacationUntil = null)
{
    public Guid PrintId() => ClosureId ?? Delivery?.CopyId ?? Id;
}

public sealed record CaseDelivery(Guid CopyId, string Channel, DateTime? Until, string ConfirmedBy);
public sealed class CaseContent
{
    public string Branch { get; set; } = "";
    public string Employer { get; set; } = "";
    public string Regulation { get; set; } = "";
    public List<CaseFact> Facts { get; set; } = [];
    public List<CaseAttachment> Files { get; set; } = [];
    public string? DraftKind { get; set; }
    public string? Guidance { get; set; }
    public int DefenseDays { get; set; } = 5;
    public List<CasePublication> ReplacedOpenings { get; set; } = [];
    public DateTime? Deadline { get; set; }
    public DateTime? ReviewUntil { get; set; }
    public List<CasePublication> Publications { get; set; } = [];
    public List<CaseAttachment> Responses { get; set; } = [];
    public List<CaseActivity> History { get; set; } = [];
}
