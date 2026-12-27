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
}

public sealed class DisciplinarySource : ITenantOwned
{
    public int TenantId { get; set; }
    public long IncidentId { get; set; }
    public Guid CaseId { get; set; }
    public string Snapshot { get; set; } = "";
}

public sealed record CaseFact(Guid Id, DateOnly? Day, string Story, long? IncidentId, string[] Articles, string? Observation = null);
public sealed record CaseAttachment(Guid Id, Guid FactId, string Name, string Mime, string Key, int Size, string Digest, int Author, DateTime At);
public sealed record CaseActivity(string Kind, int Actor, DateTime At, long Version, string? Text = null);
public sealed class CaseContent
{
    public string Branch { get; set; } = "";
    public string Employer { get; set; } = "";
    public string Regulation { get; set; } = "";
    public List<CaseFact> Facts { get; set; } = [];
    public List<CaseAttachment> Files { get; set; } = [];
    public List<CaseActivity> History { get; set; } = [];
}
