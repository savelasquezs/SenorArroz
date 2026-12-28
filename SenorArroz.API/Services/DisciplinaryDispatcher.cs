using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using SenorArroz.API.Hubs;
using SenorArroz.Application.Common.Helpers;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Domain.Entities;

namespace SenorArroz.API.Services;

public sealed class DisciplinaryDispatcher(IServiceScopeFactory scopes,ILogger<DisciplinaryDispatcher> logger):BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while(!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope=scopes.CreateScope();
                if(await Dispatch(scope.ServiceProvider,stoppingToken))continue;
            }
            catch(OperationCanceledException) when(stoppingToken.IsCancellationRequested){break;}
            catch(Exception ex){logger.LogWarning("Disciplinary dispatch interrupted ({Type})",ex.GetType().Name);}
            await Task.Delay(TimeSpan.FromSeconds(10),stoppingToken);
        }
    }

    public static string? PortalOrigin(IConfiguration config,int tenant)
    {
        var url=config[$"Discipline:{tenant}:WebBaseUrl"] ?? config["Discipline:WebBaseUrl"] ?? "https://senorarroz.up.railway.app";
        return Uri.TryCreate(url,UriKind.Absolute,out var origin) &&
            (origin.Scheme==Uri.UriSchemeHttps || origin.IsLoopback && origin.Scheme==Uri.UriSchemeHttp)
            ? origin.GetLeftPart(UriPartial.Authority) : null;
    }

    internal static bool IsStaff(IConfiguration? config, ICurrentUser user)
    {
        var policy = $"Discipline:{user.TenantId}";
        return user.TenantId > 0 && config?.GetValue<bool>($"{policy}:Enabled") == true &&
            (config.GetValue<bool>($"{policy}:Signers:{user.Id}") || config.GetValue<bool>($"{policy}:Preparers:{user.Id}"));
    }

    public static bool Active(IConfiguration settings,int tenant)=> settings.GetValue<bool>($"Discipline:{tenant}:Enabled") &&
        settings.GetValue<bool>($"Discipline:{tenant}:Portal");

    public static async Task<bool> Dispatch(IServiceProvider services,CancellationToken ct)
    {
        var db=services.GetRequiredService<IApplicationDbContext>();
        var execution=services.GetRequiredService<ITenantExecutionContext>();
        var clock=services.GetRequiredService<IClock>();
        var config=services.GetRequiredService<IConfiguration>();
        var now=clock.UtcNow;
        Guid id;
        int tenant;
        using(execution.BeginSystemScope())
        {
            var candidate=await db.DisciplinaryNotices.IgnoreQueryFilters().AsNoTracking()
                .Where(n=>n.RevokedAt==null && n.NextAttempt<=now && (n.Status=="pending"||n.Status=="sending"))
                .OrderBy(n=>n.NextAttempt).Select(n=>new{n.TenantId,n.Id}).FirstOrDefaultAsync(ct);
            if(candidate==null)return false;
            id=candidate.Id;tenant=candidate.TenantId;
        }
        using var context=execution.BeginTenantScope(tenant);
        var entry=await db.DisciplinaryNotices.SingleOrDefaultAsync(n=>n.Id==id&&n.TenantId==tenant&&n.RevokedAt==null&&
            n.NextAttempt<=now&&(n.Status=="pending"||n.Status=="sending"),ct);
        if(entry==null)return false;
        entry.Revision=Guid.NewGuid();
        if(entry.Status=="sending")
        {
            entry.Status="uncertain";
            await db.SaveChangesAsync(ct);
            return true;
        }
        var row=await db.DisciplinaryCases.SingleAsync(x=>x.Id==entry.CaseId&&x.UserId==entry.UserId,ct);
        var sender=services.GetRequiredService<DeliveryCaseMessenger>();
        var (phone,verified)=await sender.DisciplineContactAsync(tenant,entry.UserId,row.BranchId,ct);
        var paired=await DisciplinaryNotifications.For(db,entry).AnyAsync(ct);
        var enabled=paired ? config.GetValue<bool>($"Discipline:{tenant}:NotifyBoth") :
            verified && config.GetValue<bool>($"Discipline:{tenant}:Send") && row.State!="closed";
        if(!Active(config,tenant) || !enabled || entry.ExpiresAt<=now || row.State=="amending" || await DisciplinaryNotifications.Retracted(db,row.Id,ct))
        {
            entry.Status="revoked";entry.RevokedAt=now;
            await db.SaveChangesAsync(ct);
            return true;
        }
        if(phone==null || DeliveryCaseMessenger.PhoneTag(phone)!=entry.PhoneTag || entry.CreatedAt<now.AddMinutes(-5))
        {
            entry.Status=paired?"failed":"revoked";
            if(!paired)entry.RevokedAt=now;
            await db.SaveChangesAsync(ct);
            return true;
        }
        entry.Status="sending";entry.NextAttempt=now.AddMinutes(3);
        try{await db.SaveChangesAsync(ct);}
        catch(DbUpdateConcurrencyException){return false;}
        var outcome=await sender.SendNoticeAsync(tenant,phone,id,ct);
        entry.MessageId=outcome.WhatsAppMessageId;
        entry.Status=outcome.OutcomeUncertain?"uncertain":outcome.Success?"accepted":"failed";
        entry.Revision=Guid.NewGuid();
        await db.SaveChangesAsync(ct);
        if(entry.Status=="accepted" && services.GetService<IHubContext<OrderHub>>() is {} hub)
            await hub.Clients.Group(EmployeeLeaveRealtime.UserGroup(tenant,entry.UserId)).SendAsync("DeliveryInboxChanged",new{},ct);
        return true;
    }
}
