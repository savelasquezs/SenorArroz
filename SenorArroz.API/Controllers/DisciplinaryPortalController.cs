using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using SenorArroz.API.Services;
using SenorArroz.Application.Common.Helpers;
using SenorArroz.Domain.Interfaces.Services;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Features.Discipline;
using SenorArroz.Application.Features.EmployeeLeaves;
using SenorArroz.Domain.Entities;
using SenorArroz.Infrastructure.Helpers;
using SenorArroz.Infrastructure.Storage;

namespace SenorArroz.API.Controllers;

[ApiController,Route("api/disciplinary-portal"),AllowAnonymous]
[ResponseCache(NoStore=true,Location=ResponseCacheLocation.None)]
public sealed class DisciplinaryPortalController(IApplicationDbContext db, ITenantExecutionContext execution,
    IConfiguration config,IClock clock,IDataProtectionProvider protection,DeliveryCaseMessenger messenger,
    DisciplinaryStorage storage,IStaffMfaEmailSender? emailSender=null) : ControllerBase
{
    public record Access(Guid Id,string? Code=null,string? Session=null,Guid? FileId=null,long? Source=null,bool Email=false);
    private IDataProtector Protector(Guid id,string purpose)=>protection.CreateProtector("Discipline.v1",id.ToString("N"),purpose);

    [HttpPost("code"),EnableRateLimiting("auth-sensitive")]
    public Task<IActionResult> Code(Access input,CancellationToken ct)=>WithNotice(input,false,async (entry,row,data,recipient)=>
    {
        var now=clock.UtcNow;
        if(entry.SentAt>now.AddSeconds(-45))return StatusCode(429);
        if(entry.SentAt<=now.AddHours(-1))entry.Sends=0;
        if(entry.Sends>=5||await db.DisciplinaryNotices.CountAsync(n=>n.PhoneTag==entry.PhoneTag&&n.Id!=entry.Id&&n.SentAt>now.AddMinutes(-1),ct)>=2)
            return StatusCode(429);
        var value=RandomNumberGenerator.GetInt32(1000000).ToString("D6");
        entry.Challenge=Protector(entry.Id,input.Email?"mail-otp":"otp").Protect(value);
        entry.CodeUntil=now.AddMinutes(5);
        entry.SentAt=now;
        entry.Attempts=0;
        entry.Sends++;
        entry.Revision=Guid.NewGuid();
        await db.SaveChangesAsync(ct);
        if(input.Email)
            return emailSender!=null && await emailSender.SendCodeAsync(recipient,value,Guid.NewGuid(),ct) ? NoContent() : StatusCode(503);
        var sent=await messenger.SendEnrollmentAsync(entry.TenantId,recipient,value,ct);
        return sent.Success&&!sent.OutcomeUncertain?NoContent():StatusCode(503);
    },ct);

    [HttpPost("verify"),EnableRateLimiting("auth-sensitive")]
    public Task<IActionResult> Verify(Access input,CancellationToken ct)=>WithNotice(input,false,async(entry,row,data,phone)=>
    {
        var now=clock.UtcNow;
        if(input.Code is not {Length:6}||entry.Challenge==null||entry.Attempts>=5||entry.CodeUntil<=now)return BadRequest();
        var expected=Protector(entry.Id,input.Email?"mail-otp":"otp").Unprotect(entry.Challenge);
        entry.Revision=Guid.NewGuid();entry.Attempts++;
        if(!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected),Encoding.UTF8.GetBytes(input.Code)))
        {
            await db.SaveChangesAsync(ct);
            return BadRequest();
        }
        entry.Challenge=null;entry.AccessedAt??=now;
        await db.SaveChangesAsync(ct);
        var expiry=now.AddMinutes(20)<entry.ExpiresAt?now.AddMinutes(20):entry.ExpiresAt;
        var token=(input.Email?"m-":"")+Protector(entry.Id,input.Email?"mail-session":"session").Protect(expiry.Ticks.ToString());
        return Ok(new {session=token,expiresAt=expiry,serverTime=now,record=PublicView(entry,row,data)});
    },ct);

    private static bool Matches(CasePublication publication,Guid id)=>
        publication.Id==id || publication.Delivery?.CopyId==id || publication.ClosureId==id;

    private static bool Current(DisciplinaryNotice entry,CaseContent data)=>
        data.Publications.Single(p=>Matches(p,entry.DocumentId)).Version>=
        data.Publications.Last(p=>p.Kind is "warn" or "approve" or "decide" or "resolve").Version;

    private static List<CasePublication> Visible(DisciplinaryNotice entry,CaseContent data)
    {
        var release=data.Publications.Single(p=>Matches(p,entry.DocumentId));
        var later=data.Publications.FirstOrDefault(p=>p.Version>release.Version && p.Kind is "warn" or "approve" or "decide" or "resolve");
        return data.Publications.Where(p=>later==null||p.Version<later.Version).ToList();
    }
    private static object PublicView(DisciplinaryNotice entry,DisciplinaryCase row,CaseContent data)
    {
        var docs=Visible(entry,data);
        var opening=docs.Last(x=>x.Kind is "approve" or "warn");
        var current=Current(entry,data);
        return new {row.Employee,row.Version,guidance=opening.Kind=="warn"?opening.Text:null,data.Branch,data.Employer,data.Regulation,data.DefenseDays,
            receiptFor=current && row.State=="approved" && opening.DeliveredAt==null && opening.Id==entry.DocumentId ? (Guid?)opening.Id : null,
            facts=data.Facts.Select(f=>new{f.Day,f.Story,f.Id,f.IncidentId,f.Observation,f.StayContext,f.Articles}),
            docs=docs.Select(p=>new{p.Id,p.Kind,p.Version,p.At,deliveredAt=p.Delivery==null?null:p.DeliveredAt}),
            closure=current?CaseProcedure.Closure(row,data):null,
            files=data.Files.Where(f=>opening.Files.Contains(f.Id)).Select(f=>new{f.Id,f.FactId,f.Name}),
            responses=data.Responses.Where(f=>f.Author==entry.UserId).Select(f=>new{f.Id,f.Name}),
            status=current?row.State:"previous",deadline=current?data.Deadline:null,reviewUntil=current?data.ReviewUntil:null};
    }

    [HttpPost("receipt")]
    public Task<IActionResult> Receipt(Access input,CancellationToken ct)=>WithNotice(input,true,async(entry,row,data,_)=>
    {
        var opening=data.Publications.LastOrDefault(p=>p.Kind is "approve" or "warn");
        if(opening==null || input.FileId!=opening.Id || entry.DocumentId!=opening.Id ||
            entry.AccessedAt==null || !Current(entry,data))return Conflict();
        if((row.State=="waiting" || row.State=="closed" && opening.Kind=="warn") && opening.DeliveredAt!=null)return Ok(PublicView(entry,row,data));
        if(row.State!="approved" || opening.DeliveredAt!=null || data.Deadline!=null)return Conflict();

        var sources=opening.Sources;
        var pdfSize=await db.DisciplinaryDocuments.AsNoTracking().Where(d=>d.CaseId==row.Id && d.Id==opening.Id)
            .Select(d=>d.Pdf.Length).SingleOrDefaultAsync(ct);
        if(pdfSize==0 ||
            sources.Length>0 && await DisciplinaryEvidence.AvailableSources(db,row,sources)
                .CountAsync(i=>db.DisciplinarySources.Any(s=>s.CaseId==row.Id && s.IncidentId==i.Id && s.Snapshot!="{}"),ct)!=sources.Length)
            return Conflict(new {reason="evidence"});
        var files=data.Files.Where(f=>opening.Files.Contains(f.Id)).ToList();
        if(files.Count!=opening.Files.Length)return Conflict(new {reason="evidence"});
        foreach(var file in files)await storage.VerifyAvailable(file,ct);

        var now=clock.UtcNow;
        if(now>=entry.ExpiresAt)return NotFound();
        DateTime? until=opening.Kind=="warn"?null:CaseProcedure.DefenseDeadline(now,data.DefenseDays,opening.VacationUntil);
        var channel=input.Session!.StartsWith("m-",StringComparison.Ordinal)?"correo":"WhatsApp";
        var title=opening.Kind=="warn"?"Llamado de atención":"Apertura";
        var receipt=$"{title} v{opening.Version} en el portal con código por {channel}. PDF, {sources.Length} registros GPS y {files.Count} anexos disponibles.";
        var delivered=CaseProcedure.Apply(row,data,new(row.Version,"deliver",receipt,now,until,Confirmed:true),
            now,"Registro automático del portal",null,digital:true)!;
        var origin=DisciplinaryDispatcher.PortalOrigin(config,row.TenantId);
        var link=origin==null ? null : $"{origin}/mi-caso#d-{entry.Id:D}";
        db.DisciplinaryDocuments.Add(new DisciplinaryDocument {TenantId=row.TenantId,CaseId=row.Id,Id=delivered.PrintId(),
            Pdf=DisciplinaryPdf.Render(row,data,delivered,link)});
        if(until is {} deadline && entry.ExpiresAt<deadline.AddDays(1))entry.ExpiresAt=deadline.AddDays(1);
        row.DueAt=until;
        await SaveActivity(entry,row,data,"deliver",now,ct,receipt);
        return Ok(PublicView(entry,row,data));
    },ct);

    private async Task SaveActivity(DisciplinaryNotice entry,DisciplinaryCase row,CaseContent data,string action,
        DateTime now,CancellationToken ct,string? text=null)
    {
        row.Version++;
        row.UpdatedAt=now;
        data.History.Add(new(action,row.UserId,now,row.Version,text));
        row.Content=JsonSerializer.Serialize(data);
        entry.Revision=Guid.NewGuid();
        await db.SaveChangesAsync(ct);
    }

    [HttpPost("download")]
    public Task<IActionResult> Download(Access input,CancellationToken ct)=>WithNotice(input,true,async(entry,row,data,phone)=>
    {
        var docs=Visible(entry,data);
        var opening=docs.Last(x=>x.Kind is "approve" or "warn");
        if(input.Source is long source && opening.Sources.Contains(source))
        {
            var snapshot=await db.DisciplinarySources.AsNoTracking().Where(x=>x.CaseId==row.Id&&x.IncidentId==source)
                .Select(x=>x.Snapshot).SingleOrDefaultAsync(ct);
            if(snapshot!=null)return File(Encoding.UTF8.GetBytes(snapshot),"application/json","seguimiento.json");
        }
        var publication=docs.SingleOrDefault(d=>d.Id==input.FileId);
        if(publication!=null)
        {
            var copy=publication.PrintId();
            var pdf=await db.DisciplinaryDocuments.AsNoTracking().Where(x=>x.CaseId==row.Id&&x.Id==copy)
                .Select(x=>x.Pdf).SingleOrDefaultAsync(ct);
            if(pdf!=null)return File(pdf,"application/pdf","documento.pdf");
        }
        var item=data.Files.Where(f=>opening.Files.Contains(f.Id)).Concat(data.Responses.Where(x=>x.Author==entry.UserId))
            .FirstOrDefault(f=>f.Id==input.FileId);
        if(item==null)return NotFound();
        return await storage.DownloadEvidence(item,ct);
    },ct);

    public record ResponseInput(Guid Id,string Session,long Version,string Action,string Text);
    [HttpPost("respond"),RequestSizeLimit(27*1024*1024)]
    public Task<IActionResult> Respond([FromForm]ResponseInput input,[FromForm]List<IFormFile>? files,CancellationToken ct)=>
        WithNotice(new(input.Id,Session:input.Session),true,async(entry,row,data,phone)=>
    {
        if(input.Action is not ("response" or "requestVerbal" or "appeal") || files?.Count>5 || files?.Any(f=>f.Length is <=0 or > EmployeeLeaveFiles.MaxBytes)==true)return BadRequest();
        if(row.Version!=input.Version || !Current(entry,data))return Conflict();
        if(data.Responses.Count+(files?.Count??0)>20)return BadRequest(new{message="Se alcanzó el límite de soportes. Puedes enviar el texto y presentar los demás en la sede."});
        var doc=CaseProcedure.Apply(row,data,new CaseStep(input.Version,input.Action,input.Text),clock.UtcNow,row.Employee,null,viaPortal:true)!;
        var added=new List<CaseAttachment>();
        var saving=false;
        try
        {
            foreach(var file in files??[])
            {
                var item=await DisciplinaryEvidence.Store(storage,row.Id,Guid.Empty,file,row.UserId,clock.UtcNow,ct);
                added.Add(item);
            }
            data.Responses.AddRange(added);
            db.DisciplinaryDocuments.Add(new DisciplinaryDocument {TenantId=row.TenantId,CaseId=row.Id,Id=doc.Id,
                Pdf=DisciplinaryPdf.Render(row,data,doc)});
            saving=true;
            await SaveActivity(entry,row,data,input.Action,clock.UtcNow,ct);
            return Ok(PublicView(entry,row,data));
        }
        catch(Exception error) when(!saving || error is DbUpdateConcurrencyException)
        {
            foreach(var file in added)await storage.DeleteAsync(file.Key,CancellationToken.None);
            throw;
        }
    },ct);

    private async Task<IActionResult> WithNotice(Access input,bool requireSession,
        Func<DisciplinaryNotice,DisciplinaryCase,CaseContent,string,Task<IActionResult>> action,CancellationToken ct)
    {
        int tenant;
        using(execution.BeginSystemScope())
            tenant=await db.DisciplinaryNotices.IgnoreQueryFilters().Where(x=>x.Id==input.Id).Select(x=>x.TenantId).SingleOrDefaultAsync(ct);
        if(tenant<=0 || !DisciplinaryDispatcher.Active(config,tenant))return NotFound();
        using var scope=execution.BeginTenantScope(tenant);
        var entry=await db.DisciplinaryNotices.SingleOrDefaultAsync(x=>x.TenantId==tenant&&x.Id==input.Id,ct);
        if(entry==null||!entry.Available(clock.UtcNow,true))return NotFound();
        try
        {
            var email=requireSession ? input.Session?.StartsWith("m-",StringComparison.Ordinal)==true : input.Email;
            if(requireSession && (string.IsNullOrEmpty(input.Session) ||
                !long.TryParse(Protector(entry.Id,email?"mail-session":"session").Unprotect(email?input.Session[2..]:input.Session),out var expiry)
                || clock.UtcNow.Ticks>=expiry))return Unauthorized();
            var row=await db.DisciplinaryCases.SingleOrDefaultAsync(x=>x.Id==entry.CaseId && x.UserId==entry.UserId && x.TenantId==tenant,ct);
            if(row==null)return NotFound();
            var data=JsonSerializer.Deserialize<CaseContent>(row.Content)!;
            if(!data.Publications.Any(x=>Matches(x,entry.DocumentId)))return NotFound();
            var recipients=await DisciplinaryNotifications.For(db,entry).Select(m=>m.ToEmailsJson).SingleOrDefaultAsync(ct);
            if(!entry.Available(clock.UtcNow,recipients!=null))return NotFound();
            if(email)
            {
                var address=await DisciplinaryNotifications.Address(db,row,ct);
                if(!DisciplinaryNotifications.Matches(recipients,address))return NotFound();
                return await action(entry,row,data,address!);
            }
            var (phone,verified)=await messenger.DisciplineContactAsync(tenant,entry.UserId,row.BranchId,ct);
            if(recipients!=null)
            {
                if(phone==null || DeliveryCaseMessenger.PhoneTag(phone)!=entry.PhoneTag ||
                    await WhatsAppBranchLineQuery.IsOperationalRecipientAsync(db,tenant,phone,ct))return NotFound();
                return await action(entry,row,data,phone);
            }
            if(!verified && entry.Status=="pdf" && phone!=null && DeliveryCaseMessenger.PhoneTag(phone)==entry.PhoneTag)
                return requireSession ? Unauthorized() : Conflict(new {reason="confirm_phone"});
            if(phone==null||!verified||DeliveryCaseMessenger.PhoneTag(phone)!=entry.PhoneTag)
            {
                entry.RevokedAt=clock.UtcNow;
                entry.Challenge=null;
                entry.Revision=Guid.NewGuid();
                await db.SaveChangesAsync(ct);
                return NotFound();
            }
            return await action(entry,row,data,phone);
        }
        catch(CryptographicException){return Unauthorized();}
        catch(DbUpdateConcurrencyException){return Conflict();}
    }
}
