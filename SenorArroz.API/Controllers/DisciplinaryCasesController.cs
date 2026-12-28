using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SenorArroz.API.Services;
using SenorArroz.Application.Common.Helpers;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Features.Discipline;
using SenorArroz.Application.Features.EmployeeLeaves;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;
using SenorArroz.Domain.Exceptions;
using SenorArroz.Infrastructure.Helpers;
using SenorArroz.Infrastructure.Storage;
using SenorArroz.Shared.Models;

namespace SenorArroz.API.Controllers;

[ApiController, Route("api/disciplinary-cases"), Authorize(Roles = "Superadmin, Admin")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed partial class DisciplinaryCasesController(IApplicationDbContext db, ICurrentUser user, IBranchContext branches,
    IClock clock, IConfiguration config, DisciplinaryStorage storage, DeliveryCaseMessenger contacts,
    IBackgroundWorkSignal<EmailOutboxWork>? mailSignal=null) : ControllerBase
{
    private string Policy => $"Discipline:{user.TenantId}";
    private bool Enabled => user.TenantId > 0 && config.GetValue<bool>($"{Policy}:Enabled");
    private bool Signer => Enabled && config.GetValue<bool>($"{Policy}:Signers:{user.Id}");
    private bool Staff => DisciplinaryDispatcher.IsStaff(config,user);
    private int ConfiguredDays => config[$"{Policy}:DefenseBusinessDays"]=="3" ? 3 : 5;
    private CaseContent Read(DisciplinaryCase row)
    {
        var data=JsonSerializer.Deserialize<CaseContent>(row.Content)!;
        if(row.State=="draft")data.DefenseDays=ConfiguredDays;
        return data;
    }
    private static DateOnly LocalDay(DateTime time)=>DateOnly.FromDateTime(time.AddHours(-5));
    private static object FileInfo(CaseAttachment x) => new { x.Id,x.FactId,x.Name,x.Size,x.Mime,x.At };
    private object Display(DisciplinaryCase row,CaseContent data) => new {
        row.Id,row.State,row.Version,row.Employee,row.UserId,row.BranchId,row.UpdatedAt,
        data.Branch,data.Employer,data.DraftKind,data.Guidance,data.Facts,data.Regulation,data.History, files=data.Files.Select(FileInfo),
        data.DefenseDays,replacedOpenings=data.ReplacedOpenings.Select(p=>new{p.Id,p.Version,p.At}),
        data.Deadline,data.ReviewUntil,closure=CaseProcedure.Closure(row,data),data.Publications,responses=data.Responses.Select(FileInfo)
    };
    private async Task<DisciplinaryCase?> Find(Guid id,CancellationToken ct)
    {
        if (!Staff) return null;
        var row = await db.DisciplinaryCases.SingleOrDefaultAsync(x=>x.Id==id && x.TenantId==user.TenantId && x.UserId!=user.Id,ct);
        if(row!=null) branches.EnsureAccess(row.BranchId);
        return row;
    }

    [HttpGet("access")]
    public IActionResult Access()=> Ok(new { enabled=Enabled,staff=Staff,signer=Signer });

    public record Alert(Guid CaseId,string Employee,string EventKey,string Kind,DateTime EventAt,int Total);

    [HttpGet("alerts")]
    public async Task<IActionResult> Alerts(int? branchId,int page=1,CancellationToken ct=default)
    {
        if(!Staff)return Forbid();
        var branch=branches.RequireBranch(branchId);
        page=Math.Clamp(page,1,50000);
        const int size=30;
        var items=await db.Database.SqlQuery<Alert>($"""
            SELECT a.case_id AS "CaseId",a.employee AS "Employee",a.event_key AS "EventKey",
                   a.kind AS "Kind",a.event_at AS "EventAt",count(*) OVER()::integer AS "Total"
            FROM disciplinary_alert a
            WHERE a.tenant_id={user.TenantId} AND a.branch_id={branch} AND a.user_id<>{user.Id}
              AND NOT EXISTS (SELECT FROM disciplinary_read r WHERE r.tenant_id=a.tenant_id
                  AND r.reader_id={user.Id} AND r.case_id=a.case_id AND r.event_key=a.event_key)
            ORDER BY a.event_at DESC,a.case_id,a.event_key LIMIT {size} OFFSET {(page-1)*size}
            """).ToListAsync(ct);
        var total=items.FirstOrDefault()?.Total??0;
        return Ok(new PagedResult<Alert>{Items=items,Page=page,PageSize=size,TotalCount=total,TotalPages=(total+size-1)/size});
    }

    public record AlertRead(string EventKey);
    [HttpPost("{id:guid}/alerts/read")]
    public async Task<IActionResult> MarkAlertRead(Guid id,[FromBody] AlertRead input,CancellationToken ct)
    {
        var row=await Find(id,ct);
        if(row==null)return NotFound();
        var saved=await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO disciplinary_read(tenant_id,case_id,reader_id,event_key)
            SELECT tenant_id,case_id,{user.Id},event_key FROM disciplinary_alert
            WHERE tenant_id={user.TenantId} AND branch_id={row.BranchId} AND case_id={id}
              AND user_id<>{user.Id} AND event_key={input.EventKey}
            ON CONFLICT DO NOTHING
            """,ct);
        return Ok(new {saved});
    }

    [HttpGet("context")]
    public async Task<IActionResult> Context(int? branchId,CancellationToken ct)
    {
        if (!Staff) return Forbid();
        var branch = branches.RequireBranch(branchId);
        var people=await db.Users.AsNoTracking().Where(x=>x.BranchId==branch && x.Active && x.Id!=user.Id
            && x.AccountType==EmployeeAccountType.Personal).OrderBy(x=>x.Name).Select(x=>new{x.Id,x.Name}).ToListAsync(ct);
        return Ok(new {people,branchId=branch,signer=Signer,regulation=Regulation.Version,rules=Regulation.Catalog.Values.Select(r=>new {r.Code,r.Page,r.Text,writtenFirst=Regulation.WrittenFirst(r.Code)})});
    }

    public record InboxRow(Guid Id,string Employee,int UserId,string State,DateTime UpdatedAt,long Version,
        string? Summary,DateTime? DueAt,bool CheckDelivery);
    [HttpGet]
    public async Task<IActionResult> List(int? branchId,int? userId,string? state,int page=1,CancellationToken ct=default)
    {
        if (!Staff) return Forbid();
        var branch=branches.RequireBranch(branchId);
        var query=db.DisciplinaryCases.AsNoTracking().Where(x=>x.BranchId==branch && x.UserId!=user.Id);
        if(userId.HasValue) query=query.Where(x=>x.UserId==userId);
        var now=clock.UtcNow;
        query=state switch
        {
            "drafts"=>query.Where(x=>x.State=="draft" || x.State=="amending"),
            "waitingResponse"=>query.Where(x=>(x.State=="waiting" || x.State=="review") && (x.DueAt==null || x.DueAt>now)),
            "todo"=>query.Where(x=>x.State=="approved" || x.State=="decided" || x.State=="appealed" || x.State=="resolved"
                || (x.State=="waiting" || x.State=="review") && x.DueAt<=now),
            null or ""=>query,
            _=>query.Where(x=>x.State==state)
        };
        page=Math.Clamp(page,1,50000);
        var total=await query.CountAsync(ct);
        var rows=await query.OrderByDescending(x=>x.UpdatedAt).ThenBy(x=>x.Id).Skip((page-1)*20)
            .Take(20).Select(x=>new InboxRow(x.Id,x.Employee,x.UserId,x.State,x.UpdatedAt,x.Version,x.Summary,x.DueAt,
                x.State!="closed" && db.DisciplinaryNotices.Any(n=>n.CaseId==x.Id && n.RevokedAt==null &&
                (n.Status=="uncertain" || n.Status=="failed")))).ToListAsync(ct);
        return Ok(new PagedResult<InboxRow>{Items=rows,Page=page,PageSize=20,TotalCount=total,TotalPages=(total+19)/20});
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Detail(Guid id,CancellationToken ct)
    {
        var row=await Find(id,ct);
        return row==null?NotFound():Ok(Display(row,Read(row)));
    }

    private async Task<DeliveryTrackingIncident?> FindIncident(long id,CancellationToken ct)
    {
        var source=await db.DeliveryTrackingIncidents.AsNoTracking().SingleOrDefaultAsync(x=>
            x.Id==id && x.TenantId==user.TenantId && x.DeliverymanId!=user.Id,ct);
        if(source!=null)branches.EnsureAccess(source.BranchId);
        return source;
    }

    [HttpGet("incident/{incidentId:long}")]
    public async Task<IActionResult> Incident(long incidentId,CancellationToken ct)
    {
        if (!Staff) return Forbid();
        var source=await FindIncident(incidentId,ct);
        if(source==null) return NotFound();
        var existing=await db.DisciplinarySources.Where(x=>x.IncidentId==incidentId).Select(x=>(Guid?)x.CaseId).SingleOrDefaultAsync(ct);
        var day=LocalDay(source.StartedAt);
        if(source.IncidentType==DeliveryTrackingIncidentType.Stay)
        {
            var stay=await DeliveryStayContext.LoadAsync(db,source,ct);
            var start=ColombiaTimeHelper.GetNowInColombiaFromUtc(source.StartedAt);
            var end=ColombiaTimeHelper.GetNowInColombiaFromUtc(DeliveryStayContext.Through(source));
            var until=end.ToString(start.Date==end.Date?"HH:mm:ss":"dd/MM/yyyy HH:mm:ss");
            return Ok(new {existing,userId=source.DeliverymanId,source.BranchId,day,
                story=$"El GPS registró una permanencia de {start:HH:mm:ss} a {until} (hora de Colombia)."+
                    (source.DeliveryRouteId is int routeId?$" Ruta #{routeId}.":""),
                stayContext=stay,context=""});
        }
        var lunch=await db.EmployeeLunches.AnyAsync(x=>x.UserId==source.DeliverymanId && x.StartedAt<source.EndedAt &&
            (x.EndedAt==null || x.EndedAt>source.StartedAt),ct);
        var leave=await db.EmployeeLeaveRequests.AnyAsync(x=>x.UserId==source.DeliverymanId && x.Status=="approved"
            && x.StartsAt<source.EndedAt && x.EndsAt>source.StartedAt,ct);
        return Ok(new {existing,userId=source.DeliverymanId,source.BranchId,day,
            story=$"Se registró una interrupción del seguimiento entre las {source.StartedAt.AddHours(-5):HH:mm:ss} y las {source.EndedAt.AddHours(-5):HH:mm:ss}."+
                (source.DeliveryRouteId is int route?$" Ruta {route}.":"")+(source.OrderId is int order?$" Pedido {order}.":""),
            context=lunch||leave?"Coincide con un registro de almuerzo o permiso. Verifica el intervalo.":"Verifica descansos y autorizaciones antes de valorar el hecho."});
    }

    [HttpGet("{id:guid}/precedents")]
    public async Task<IActionResult> Precedents(Guid id,CancellationToken ct)
    {
        var row=await Find(id,ct);
        if(row==null)return NotFound();
        var records=await db.DisciplinaryCases.AsNoTracking().Where(x=>x.TenantId==row.TenantId &&
            x.BranchId==row.BranchId && x.UserId==row.UserId && x.State=="closed" && x.Id!=id)
            .Select(x=>x.Content).ToListAsync(ct);
        var items=from json in records
                  let data=JsonSerializer.Deserialize<CaseContent>(json)!
                  let final=data.Publications.LastOrDefault(p=>p.ClosedAt.HasValue)
                  where final?.DeliveredAt!=null && (final.Kind=="warn" || final.Outcome=="sanction")
                  from fact in data.Facts
                  where fact.Day.HasValue
                  orderby fact.Day descending
                  select new {fact.Day,fact.Articles,final.DeliveredAt,warning=final.Kind=="warn"};
        return Ok(items.ToArray());
    }

    public record Draft(long Version,int UserId,int BranchId,List<CaseFact> Facts,string? DraftKind=null,string? Guidance=null);
    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Save(Guid id,Draft input,CancellationToken ct)
    {
        if(!Staff || input.UserId==user.Id) return Forbid();
        branches.EnsureAccess(input.BranchId);
        if(input.DraftKind is not (null or "warn" or "approve") || input.Guidance?.Length>600 || id==Guid.Empty || input.Facts is not {Count:>=1 and <=20} ||
           input.Facts.Any(f=>f==null || f.Id==Guid.Empty || f.Story==null || f.Story.Length>3000 ||
             f.Day>LocalDay(clock.UtcNow) || f.Articles is not {Length:<=8} || f.Articles.Any(c=>c==null || !Regulation.Allowed(c,f.Story))) ||
           input.Facts.Select(f=>f.Id).Distinct().Count()!=input.Facts.Count)
            return BadRequest(new {message="Revisa fecha, relato y referencias al reglamento."});
        var row=await Find(id,ct);
        CaseContent data;
        if(row==null)
        {
            if(input.Version!=0) return ConflictVersion();
            var profile=await (from u in db.Users join b in db.Branches on u.BranchId equals b.Id
                join t in db.Tenants on u.TenantId equals t.Id
                where u.Id==input.UserId && u.BranchId==input.BranchId && u.AccountType==EmployeeAccountType.Personal && u.Active
                select new {u.Name,Branch=b.Name,t.LegalName,t.TaxId,b.BusinessName,b.Nit}).SingleOrDefaultAsync(ct);
            if(profile==null) return NotFound();
            data=new CaseContent {Branch=profile.Branch,Regulation=Regulation.Version,DefenseDays=ConfiguredDays,
                Employer=config[$"{Policy}:Employer"] ?? $"{profile.LegalName??profile.BusinessName} {profile.TaxId??profile.Nit}".Trim()};
            row=new DisciplinaryCase {Id=id,TenantId=user.TenantId,UserId=input.UserId,BranchId=input.BranchId,Employee=profile.Name};

        }
        else
        {
            if(row.UserId!=input.UserId || row.BranchId!=input.BranchId || row.State!="draft" || row.Version!=input.Version) return ConflictVersion();
            data=Read(row);
        }
        if(data.Facts.Any(old=>(old.IncidentId!=null || data.Files.Any(file=>file.FactId==old.Id)) &&
            !input.Facts.Any(f=>f.Id==old.Id && f.IncidentId==old.IncidentId))) return ConflictVersion();
        var additions=new List<DisciplinarySource>();
        var facts=new List<CaseFact>();
        foreach(var fact in input.Facts)
        {
            var clean=fact with {Observation=null,StayContext=null,Articles=fact.Articles.Distinct().ToArray()};
            if(fact.IncidentId is long sourceId)
            {
                var old=data.Facts.Find(x=>x.Id==fact.Id && x.IncidentId==sourceId);
                if(old!=null) clean=clean with {Day=old.Day,Observation=old.Observation,StayContext=old.StayContext};
                else
                {
                    if(facts.Any(x=>x.IncidentId==sourceId)) return ConflictVersion();
                    var source=await db.DeliveryTrackingIncidents.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==sourceId &&
                        x.BranchId==row.BranchId && x.DeliverymanId==row.UserId,ct);
                    if(source==null || source.ClassificationReason==DeliveryTrackingEvidencePolicy.RetractedStay ||
                       source.ReviewStatus==DeliveryIncidentReviewStatus.ReferredToDisciplinaryProcess ||
                       await db.DisciplinarySources.AnyAsync(x=>x.IncidentId==sourceId,ct))
                        return Conflict(new {message="El incidente ya fue vinculado, remitido o retirado."});
                    var stay=source.IncidentType==DeliveryTrackingIncidentType.Stay
                        ? await DeliveryStayContext.LoadAsync(db,source,ct) : null;
                    var through=stay==null?source.EndedAt:DeliveryStayContext.Through(source);
                    var points=await db.DeliveryIncidentLocationEvidence.AsNoTracking().Where(x=>x.IncidentId==sourceId &&
                        x.RecordedAt>=source.StartedAt && x.RecordedAt<=through).OrderBy(x=>x.RecordedAt)
                        .Select(x=>new{x.RecordedAt,x.Latitude,x.Longitude,x.AccuracyMeters,x.GpsEnabled,x.InternetAvailable}).ToListAsync(ct);
                    var events=await db.DeliveryIncidentDeviceEventEvidence.AsNoTracking().Where(x=>x.IncidentId==sourceId)
                        .Select(x=>new{x.RecordedAt,x.EventType,x.GpsEnabled,x.LocationPermissionGranted}).ToListAsync(ct);
                    additions.Add(new DisciplinarySource{TenantId=row.TenantId,CaseId=row.Id,IncidentId=sourceId,
                        Snapshot=JsonSerializer.Serialize(new {source.Id,source.StartedAt,EndedAt=through,source.DurationSeconds,
                         source.DeliveryRouteId,source.OrderId,source.EvidenceComplete,source.AverageAccuracyMeters,points,events})});
                    var duration=source.DurationSeconds;
                    var elapsed=duration<60 ? $"{duration} s" : $"{duration/60} min"+(duration%60==0?"":$" {duration%60} s");
                    clean=clean with {Day=LocalDay(source.StartedAt),StayContext=stay,
                        Observation=$"GPS · {elapsed} · {points.Count} puntos. Evidencia {(source.EvidenceComplete?"completa":"incompleta")}."};
                }
            }
            facts.Add(clean);
        }
        if(input.Version==0) db.DisciplinaryCases.Add(row);
        db.DisciplinarySources.AddRange(additions);
        data.Facts=facts;
        data.DraftKind=input.DraftKind;
        data.Guidance=input.DraftKind=="warn" ? input.Guidance : null;
        return await Commit(row,data,input.Version==0?"created":"edited",ct);
    }

    private ConflictObjectResult ConflictVersion()=>Conflict(new {message="El expediente cambió. Conserva tu texto y vuelve a abrirlo."});
    private async Task<IActionResult> Commit(DisciplinaryCase row,CaseContent data,string action,CancellationToken ct,string? text=null)
    {
        row.Version++;
        row.UpdatedAt=clock.UtcNow;
        row.DueAt=row.State switch {"waiting"=>data.Deadline,"review" or "appealed"=>data.ReviewUntil,_=>null};
        data.History.Add(new(action,user.Id,row.UpdatedAt,row.Version,text));
        row.Content=JsonSerializer.Serialize(data);
        try {await db.SaveChangesAsync(ct);}
        catch(DbUpdateConcurrencyException){return ConflictVersion();}
        catch(DbUpdateException ex) when(ex.InnerException is Npgsql.PostgresException {SqlState:"23505"}){return ConflictVersion();}
        return Ok(Display(row,data));
    }

    public record ReviewRequest(string Story,long? IncidentId=null);
    [HttpPost("suggest")]
    public async Task<IActionResult> Suggest(ReviewRequest input,[FromServices] IAiChatProviderResolver providers,
        [FromServices] IAiApiKeyProvider keys,CancellationToken ct)
    {
        if(!Staff) return Forbid();
        if(input.Story is not {Length: >0 and <=3000})return BadRequest();
        var reviewRoute=false;
        if(input.IncidentId is long incidentId)
        {
            var source=await FindIncident(incidentId,ct);
            if(source==null)return NotFound();
            if(source.IncidentType==DeliveryTrackingIncidentType.Stay)
            {
                var (_,issue)=await DeliveryStayContext.EvaluateAsync(db,source,ct);
                if(issue!=null)return Ok(new Assessment("context",[],issue));
                reviewRoute=true;
            }
        }
        var provider=config[$"{Policy}:Provider"];
        return Ok(await Regulation.Review(input.Story,provider==null?null:providers.Resolve(provider),
            config[$"{Policy}:Model"],provider==null?null:keys.GetApiKey(provider),ct,reviewRoute));
    }

    [HttpPost("{id:guid}/files"),RequestSizeLimit(DisciplinaryStorage.MaxVideoBytes + 1024*1024)]
    public async Task<IActionResult> Attach(Guid id,[FromForm] Guid factId,[FromForm] long version,IFormFile file,CancellationToken ct)
    {
        var row=await Find(id,ct);
        if(row==null) return NotFound();
        if(row.State is not ("draft" or "amending")||row.Version!=version)return ConflictVersion();
        var data=Read(row);
        if(!data.Facts.Any(x=>x.Id==factId)||data.Files.Count(x=>x.FactId==factId)>=EmployeeLeaveFiles.MaxFiles)return BadRequest();
        if(data.Files.Where(x=>x.FactId==factId).Sum(x=>(long)x.Size)+file.Length>150L*1024*1024)
            return BadRequest(new {message="Los soportes del hecho superan 150 MiB."});
        var item=await StoreFile(row.Id,factId,file,user.Id,ct);
        data.Files.Add(item);
        var result=await Commit(row,data,"uploaded",ct,item.Name);
        if(result is ConflictObjectResult)await storage.DeleteAsync(item.Key,CancellationToken.None);
        return result;
    }

    private Task<CaseAttachment> StoreFile(Guid id,Guid factId,IFormFile file,int author,CancellationToken ct) =>
        Services.DisciplinaryEvidence.Store(storage,id,factId,file,author,clock.UtcNow,ct);

    [HttpDelete("{id:guid}/files/{fileId:guid}")]
    public async Task<IActionResult> Remove(Guid id,Guid fileId,long version,CancellationToken ct)
    {
        var row=await Find(id,ct);
        if(row==null)return NotFound();
        if(row.State!="draft"||row.Version!=version)return ConflictVersion();
        var data=Read(row);
        var file=data.Files.Find(x=>x.Id==fileId);
        if(file==null)return NotFound();
        if(data.ReplacedOpenings.Any(p=>p.Files.Contains(fileId)))return Conflict(new{message="El soporte forma parte de una apertura anterior y debe conservarse."});
        data.Files.Remove(file);
        var result=await Commit(row,data,"removed",ct,file.Name);
        if(result is OkObjectResult)await storage.DeleteAsync(file.Key,CancellationToken.None);
        return result;
    }

    [HttpGet("{id:guid}/files/{fileId:guid}")]
    public async Task<IActionResult> Download(Guid id,Guid fileId,CancellationToken ct)
    {
        var row=await Find(id,ct);
        if(row==null)return NotFound();
        var data=Read(row);
        var file=data.Files.Concat(data.Responses).FirstOrDefault(x=>x.Id==fileId);
        return file==null?NotFound():await storage.DownloadEvidence(file,ct);
    }

    [HttpGet("{id:guid}/sources/{incidentId:long}")]
    public async Task<IActionResult> Source(Guid id,long incidentId,CancellationToken ct)
    {
        if(await Find(id,ct)==null)return NotFound();
        var source=await db.DisciplinarySources.SingleOrDefaultAsync(x=>x.CaseId==id && x.IncidentId==incidentId,ct);
        return source==null?NotFound():File(System.Text.Encoding.UTF8.GetBytes(source.Snapshot),"application/json","seguimiento.json");
    }

    [HttpGet("{id:guid}/pdf")]
    public async Task<IActionResult> Pdf(Guid id,CancellationToken ct)
    {
        var row=await Find(id,ct);
        if(row==null)return NotFound();
        var data=Read(row);
        if(row.State is not ("draft" or "amending") && data.Publications.Count>0)
            return await StoredDocument(id,(data.Publications.LastOrDefault(p=>p.ClosedAt.HasValue) ?? data.Publications[^1]).PrintId(),ct);
        var name=row.State=="draft" && data.DraftKind=="warn" ? $"llamado-borrador-v{row.Version}.pdf" : row.State is "draft" or "amending" ? $"apertura-borrador-v{row.Version}.pdf" : "expediente.pdf";
        return File(DisciplinaryPdf.Render(row,data),"application/pdf",name);
    }
}
