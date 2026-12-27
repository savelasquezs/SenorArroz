using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Moq;
using SenorArroz.API.Controllers;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Common.Models;
using SenorArroz.Application.Features.Discipline;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;
using SenorArroz.Infrastructure.Data;
using SenorArroz.Infrastructure.Storage;

namespace SenorArroz.Tests;

public sealed class DisciplinaryCaseTests : IDisposable
{
    readonly FakeClock clock = new(new DateTime(2026,12,2,14,0,0,DateTimeKind.Utc));
    readonly ApplicationDbContext db;
    readonly IConfiguration config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?> {
        ["Discipline:1:Enabled"]="true",["Discipline:1:Signers:9"]="true",["Discipline:1:Preparers:8"]="true",
        ["Discipline:1:EffectiveFrom"]="2026-08-01",["Discipline:1:Employer"]="Restaurante de prueba",
        ["Discipline:1:Signatures:9"]="Responsable de prueba"
    }).Build();
    readonly Guid id=Guid.NewGuid();
    readonly CaseFact fact = new(Guid.NewGuid(),new DateOnly(2026,12,1),"Se informó un retraso de 18 minutos.",null,["117.1","124.1"]);
    ICurrentUser Actor(int actor)=>Mock.Of<ICurrentUser>(x=>x.Id==actor && x.BranchId==1 && x.TenantId==1 && x.Role=="admin");
    DisciplinaryCasesController Api(int actor=9)=>new(db,Actor(actor),new TestBranchContext(1),clock,config,new DisciplinaryStorage(config,TestTenantContext.Default));
    public DisciplinaryCaseTests()
    {
        db=new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options,
            currentTenant:TestTenantContext.Default,tenantExecutionContext:TestTenantContext.Default);
        db.Tenants.Add(new Tenant {Id=1,Name="Prueba"});
        db.Branches.Add(new Branch{Id=1,Name="Demo"});
        foreach(var i in new[]{2,3,4,8,9})
            db.Users.Add(new User{Id=i,Name="Empleado "+i,BranchId=i==3?2:1,AccountType=i==4?EmployeeAccountType.Terminal:EmployeeAccountType.Personal});
        for(int i=1;i<=2;i++)db.DeliveryTrackingIncidents.Add(new DeliveryTrackingIncident{Id=i,BranchId=1,
            DeliverymanId=2,StartedAt=clock.UtcNow.AddHours(-1),EndedAt=clock.UtcNow,EvidenceComplete=true});
        db.SaveChanges();
    }
    public void Dispose()=>db.Dispose();
    Task<IActionResult> Create()=>Api().Save(id,new(0,2,1,[fact]),default);

    [Fact]
    public async Task DraftsKeepGpsPrivateAndUnique()
    {
        var gps = fact with {IncidentId=1,Articles=[]};
        var draft=new DisciplinaryCasesController.Draft(0,2,1,[gps,gps with{Id=Guid.NewGuid(),IncidentId=2}]);
        Assert.IsType<OkObjectResult>(await Api().Save(id,draft,default));
        Assert.IsType<ConflictObjectResult>(await Api().Save(Guid.NewGuid(),draft,default));
        for(int i=0;i<3;i++)Assert.IsType<OkObjectResult>(await Api().Save(Guid.NewGuid(),new(0,2,1,[fact]),default));
        Assert.Equal(4,db.DisciplinaryCases.Count());
        Assert.Equal(2,db.DisciplinarySources.Count());
        Assert.Empty(db.DeliveryCaseAccesses);
        Assert.All(db.DeliveryTrackingIncidents,x=>Assert.Equal(DeliveryIncidentReviewStatus.Pending,x.ReviewStatus));
        Assert.IsType<ConflictObjectResult>((await new DeliveryTrackingIncidentsController(db,Actor(9),new TestBranchContext(1),clock,null,config)
            .Review(1,new(){ReviewStatus=DeliveryIncidentReviewStatus.ReferredToDisciplinaryProcess},default)).Result);
        var pdf=Assert.IsType<FileContentResult>(await Api().Pdf(id,default));
        Assert.True(pdf.FileContents.AsSpan().StartsWith("%PDF"u8));
    }

    [Fact]
    public async Task InvalidAccountRoleVersionAndRulesAreDenied()
    {
        foreach(var target in new[]{3,4}) Assert.IsType<NotFoundResult>(await Api().Save(id,new(0,target,1,[fact]),default));
        Assert.IsType<ForbidResult>(await Api(2).Save(id,new(0,2,1,[fact]),default));
        Assert.IsType<BadRequestObjectResult>(await Api().Save(id,new(0,2,1,[fact with{Articles=["124.28"]}]),default));
        Assert.IsType<OkObjectResult>(await Create());
        Assert.IsType<ConflictObjectResult>(await Create());
        Assert.IsType<NotFoundResult>(await Api(4).Detail(id,default));
        Assert.IsType<NotFoundResult>(await Api(2).Detail(id,default));
        Assert.IsType<OkObjectResult>(await Api(8).Save(id,new(1,2,1,[fact]),default));
    }

    [Fact]
    public async Task FullHearingWithAppealAndFrozenRecords()
    {
        var draft=fact with {IncidentId=1};
        await Api().Save(id,new(0,2,1,[draft]),default);
        var row=await db.DisciplinaryCases.SingleAsync();
        async Task Apply(string action,string text="Registro de prueba",DateTime? at=null,DateTime? until=null)
        {
            var input=new CaseStep(row.Version,action,text,at,until,["Respuesta y pruebas valoradas"],"Por escrito ante el representante",true);
            Assert.IsType<OkObjectResult>(await Api().Advance(id,input,default));
        }
        Task Fails(string action)=>Assert.ThrowsAsync<SenorArroz.Domain.Exceptions.BusinessException>(()=>Apply(action));
        Assert.IsType<ForbidResult>(await Api(8).Advance(id,new(row.Version,"approve"),default));
        await Apply("approve");
        var frozen=(await db.DisciplinaryDocuments.SingleAsync()).Pdf.ToArray();
        Assert.Empty(db.DeliveryCaseAccesses);
        Assert.Equal("approved",row.State);
        await Fails("decide");
        await Assert.ThrowsAsync<SenorArroz.Domain.Exceptions.BusinessException>(()=>Apply("deliver",at:clock.UtcNow,until:clock.UtcNow.AddDays(3)));
        await Apply("deliver",at:clock.UtcNow);
        await Fails("decide");
        await Apply("deadline",until:clock.UtcNow.AddDays(9));
        await Apply("requestVerbal");
        await Apply("response");
        await Fails("decide");
        clock.UtcNow=clock.UtcNow.AddDays(10);
        await Fails("decide");
        await Apply("verbal");
        await Apply("decide");
        await Apply("deliver",at:clock.UtcNow,until:clock.UtcNow.AddDays(3));
        await Apply("appeal");
        clock.UtcNow=clock.UtcNow.AddDays(4);
        await Fails("close");
        await Apply("resolve");
        await Apply("deliver",at:clock.UtcNow);
        Assert.Equal("closed",row.State);
        Assert.Contains(db.DisciplinaryDocuments,x=>x.Pdf.SequenceEqual(frozen));
    }

    [Fact]
    public async Task RetractedGpsCannotBeIssued()
    {
        await Api().Save(id,new(0,2,1,[fact with {IncidentId=1}]),default);
        (await db.DeliveryTrackingIncidents.FirstAsync()).ClassificationReason="recomputed_insufficient_evidence";
        await db.SaveChangesAsync();
        Assert.IsType<ConflictObjectResult>(await Api().Advance(id,new(1,"approve",Confirmed:true),default));
        Assert.Empty(db.DisciplinaryDocuments);
    }

    [Fact]
    public async Task SuggestionsAreGroundedAndPrivate()
    {
        Assert.Equal(122,Regulation.Catalog.Count);
        Assert.Empty((await Regulation.Review("Permanencia GPS 15 minutos",null,null,null,default)).Items);
        Assert.DoesNotContain((await Regulation.Review("Llegó tarde 35 minutos",null,null,null,default)).Items,x=>x.Code=="124.1");
        var provider=new Mock<IAiChatProvider>();
        string? sent=null;
        provider.Setup(x=>x.GenerateAsync(It.IsAny<AiChatRequest>(),It.IsAny<CancellationToken>()))
            .Callback<AiChatRequest,CancellationToken>((request,_)=>sent=JsonSerializer.Serialize(request.Messages))
            .ReturnsAsync(new AiChatResponse("[{\"code\":\"124.28\",\"reason\":\"inexistente\",\"question\":\"x\"}]",[],"test",null,null,null));
        var result=await Regulation.Review("PruebaZeta llegó tarde 18 minutos, 3000000000",provider.Object,"test","test",default);
        Assert.Equal("local",result.Mode);
        Assert.Contains(result.Items,x=>x.Code=="124.1");
        Assert.DoesNotContain("PruebaZeta",sent);
        Assert.DoesNotContain("3000000000",sent);
    }
}
