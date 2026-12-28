using System.Text.Json;
using Google.Cloud.Storage.V1;
using SenorArroz.Domain.Exceptions;
using Microsoft.Extensions.DependencyInjection;
using SenorArroz.API.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Moq;
using PdfSharp.Pdf.IO;
using SenorArroz.API.Controllers;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Common.Helpers;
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
    DisciplinaryCasesController Api(int actor=9)=>new(db,Actor(actor),new TestBranchContext(1),clock,config,new DisciplinaryStorage(config,TestTenantContext.Default),
        new DeliveryCaseMessenger(db,config,Mock.Of<IWhatsAppCloudClient>()));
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PrivateVideoCanAccompanyWrittenGuidanceWithoutStartingProceedings(bool mov)
    {
        static byte[] Box(string tag,byte[] content) =>
            [..BitConverter.GetBytes(System.Net.IPAddress.HostToNetworkOrder(content.Length+8)),..System.Text.Encoding.ASCII.GetBytes(tag),..content];
        byte[] video=[..Box("ftyp",mov?"qt  0000"u8.ToArray():"isom0000"u8.ToArray()),
            ..Box("moov",Box("trak",Box("mdia",Box("hdlr","00000000vide"u8.ToArray())))),..Box("mdat",new byte[6*1024*1024])];
        var mime=mov?"video/quicktime":"video/mp4";
        var name=mov?"Soporte.mov":"Soporte.mp4";
        Microsoft.AspNetCore.Http.FormFile FileOf(byte[] bytes)=>new(new MemoryStream(bytes),0,bytes.Length,"file",name)
            {Headers=new Microsoft.AspNetCore.Http.HeaderDictionary(),ContentType=mime};
        var client=new Mock<StorageClient>(MockBehavior.Strict);
        using var stored=new MemoryStream();
        var saved=new Google.Apis.Storage.v1.Data.Object {Generation=22,Size=(ulong)video.Length,ContentType=mime};
        client.Setup(c=>c.GetBucketAsync("private",null,default)).ReturnsAsync(new Google.Apis.Storage.v1.Data.Bucket{
            IamConfiguration=new(){PublicAccessPrevention="enforced"}});
        client.Setup(c=>c.UploadObjectAsync("private",It.IsAny<string>(),mime,It.IsAny<Stream>(),
            It.Is<UploadObjectOptions>(o=>o.IfGenerationMatch==0),default,null))
            .Callback((string _,string key,string _,Stream stream,UploadObjectOptions _,CancellationToken _,IProgress<Google.Apis.Upload.IUploadProgress> _)=>{
                Assert.Equal(0,stream.Position);
                Assert.Equal(video.Length,stream.Length);
                stream.CopyTo(stored);
                saved.Name=key;
            }).ReturnsAsync(saved);
        client.Setup(c=>c.GetObjectAsync("private",It.Is<string>(k=>k==saved.Name),null,default)).ReturnsAsync(saved);
        client.Setup(c=>c.DownloadObjectAsync("private",It.Is<string>(k=>k==saved.Name),It.IsAny<Stream>(),
            It.Is<DownloadObjectOptions>(o=>o.IfGenerationMatch==22),default,null))
            .Callback((string _,string _,Stream stream,DownloadObjectOptions _,CancellationToken _,IProgress<Google.Apis.Download.IDownloadProgress> _)=>{stored.Position=0;stored.CopyTo(stream);})
            .ReturnsAsync(saved);
        config["EmployeeLeaves:PrivateBucket"]="private";
        var api=new DisciplinaryCasesController(db,Actor(9),new TestBranchContext(1),clock,config,
            new DisciplinaryStorage(config,TestTenantContext.Default,client.Object),
            new DeliveryCaseMessenger(db,config,Mock.Of<IWhatsAppCloudClient>()));
        var phone=fact with {Story="Durante la jornada se observó un uso personal ocasional del celular. La atención y los domicilios continuaron sin interrupción.",Articles=["124.3"]};
        const string guidance="Reserve el uso personal del celular para los descansos. Si necesita atender una urgencia, avise a la persona encargada.";
        await api.Save(id,new(0,2,1,[phone],"warn",guidance),default);
        await Assert.ThrowsAsync<BusinessException>(()=>api.Attach(id,fact.Id,1,FileOf("%PDF-000"u8.ToArray()),default));
        await Assert.ThrowsAsync<BusinessException>(()=>api.Attach(id,fact.Id,1,FileOf(video[..56]),default));
        Assert.IsType<OkObjectResult>(await api.Attach(id,fact.Id,1,FileOf(video),default));
        var row=await db.DisciplinaryCases.SingleAsync();
        var file=JsonSerializer.Deserialize<CaseContent>(row.Content)!.Files.Single();
        Assert.StartsWith("tenants/1/disciplinary-cases/",file.Key);
        Assert.Equal(22,file.Generation);
        var attachment=Assert.IsType<FileStreamResult>(await api.Download(id,file.Id,default));
        await using(var download=attachment.FileStream)
            Assert.Equal(System.Security.Cryptography.SHA256.HashData(video),await System.Security.Cryptography.SHA256.HashDataAsync(download));
        var preview=Assert.IsType<FileContentResult>(await api.Pdf(id,default));
        Assert.Equal("llamado-borrador-v2.pdf",preview.FileDownloadName);
        saved.Generation++;
        await Assert.ThrowsAsync<BusinessException>(()=>api.Advance(id,new(2,"warn",Confirmed:true),default));
        saved.Generation--;
        await Assert.ThrowsAsync<BusinessException>(()=>api.Advance(id,new(2,"approve",Confirmed:true),default));
        Assert.IsType<OkObjectResult>(await api.Advance(id,new(2,"warn",Confirmed:true),default));
        Assert.Empty(db.DisciplinaryNotices);
        Assert.Empty(db.EmailOutboxMessages);
        await Assert.ThrowsAsync<BusinessException>(()=>api.Advance(id,new(3,"amend","Otra prueba"),default));
        await Assert.ThrowsAsync<BusinessException>(()=>api.Advance(id,new(3,"deliver","Entrega",clock.UtcNow,clock.UtcNow.AddDays(10),Confirmed:true),default));
        Assert.IsType<OkObjectResult>(await api.Advance(id,new(3,"deliver","Entrega en sede",clock.UtcNow,Confirmed:true),default));
        var content=JsonSerializer.Deserialize<CaseContent>(row.Content)!;
        Assert.Equal("closed",row.State);
        Assert.Null(row.DueAt);
        Assert.Null(content.Deadline);
        Assert.Equal(guidance,content.Publications.Single().Text);
        Assert.Null(content.Publications.Single().Outcome);
        Assert.Contains("Sin sanción",CaseProcedure.Closure(row,content));
        var copy=Assert.IsType<FileContentResult>(await api.Pdf(id,default));
        using var pdf=PdfReader.Open(new MemoryStream(copy.FileContents),PdfDocumentOpenMode.Import);
        Assert.Equal("Llamado de atención escrito",pdf.Info.Title);
        Assert.Equal(1,pdf.PageCount);
        var second=Guid.NewGuid();
        await api.Save(second,new(0,2,1,[phone]),default);
        var history=Assert.IsType<OkObjectResult>(await api.Precedents(second,default));
        Assert.Single(JsonSerializer.SerializeToElement(history.Value).EnumerateArray());
    }

    [Fact]
    public void WrittenGuidanceRequiresAnApplicableRuleForEachFact()
    {
        var row=new DisciplinaryCase();
        var data=new CaseContent{DraftKind="warn",Guidance="Orientación",Facts=[fact with {Articles=["124.3","124.16"]}]};
        var error=Assert.Throws<BusinessException>(()=>CaseProcedure.Apply(row,data,new(0,"warn",Confirmed:true),clock.UtcNow,"Responsable",null));
        Assert.Contains("escala",error.Message);
        Assert.Equal("draft",row.State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(false,true)]
    [InlineData(false,true,true)]
    public async Task PairedNoticesKeepChangesPrivateAndRequireIndependentVerification(bool appeal,bool automatic=false,bool warning=false)
    {
        config["Discipline:1:Portal"]="true";
        config["Discipline:1:NotifyBoth"]="true";
        config["Discipline:1:Template"]="case_private";
        config["Discipline:Dispatch"]="true";
        config["StaffMfa:WhatsAppTemplate"]="otp";
        config["StaffMfa:SenderBranchId"]="1";
        config["StaffMfa:SenderNumberId"]="sender";
        config["StaffMfa:SenderTokenSha256"]=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("fixture"u8));
        var owner=db.Users.Local.Single(x=>x.Id==2);
        owner.Phone="3000000000";
        owner.Email="demo@example.org";
        db.WhatsAppBranchSettings.Add(new WhatsAppBranchSetting{BranchId=1,PhoneNumberId="sender",
            AccessToken="fixture",IsActive=true,IsVerified=true});
        await db.SaveChangesAsync();
        var cloud=new Mock<IWhatsAppCloudClient>(MockBehavior.Strict);
        var email=new Mock<SenorArroz.Domain.Interfaces.Services.IStaffMfaEmailSender>(MockBehavior.Strict);
        var otp="";
        email.Setup(x=>x.SendCodeAsync("demo@example.org",It.IsAny<string>(),It.IsAny<Guid>(),It.IsAny<CancellationToken>()))
            .Callback((string _,string code,Guid _,CancellationToken _)=>otp=code).ReturnsAsync(true);
        var messenger=new DeliveryCaseMessenger(db,config,cloud.Object);
        using var services=new ServiceCollection().AddSingleton<IApplicationDbContext>(db)
            .AddSingleton<ITenantExecutionContext>(TestTenantContext.Default).AddSingleton<IClock>(clock)
            .AddSingleton(config).AddSingleton(messenger).BuildServiceProvider();
        var portal=new DisciplinaryPortalController(db,TestTenantContext.Default,config,clock,
            new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(),messenger,
            new DisciplinaryStorage(config,TestTenantContext.Default),email.Object);
        await Api().Save(id,new(0,2,1,[fact with {IncidentId=1}],warning?"warn":null,warning?"Respete el horario.":null),default);
        Assert.Empty(db.EmailOutboxMessages);
        Assert.Empty(db.DisciplinaryNotices);
        var row=await db.DisciplinaryCases.SingleAsync();
        async Task<JsonElement> Channel()=>JsonSerializer.SerializeToElement(
            Assert.IsType<OkObjectResult>(await Api().Notices(id,messenger,default)).Value,JsonSerializerOptions.Web);
        var other=db.Users.Local.Single(x=>x.Id==3);
        other.Email="DEMO@example.org";
        await db.SaveChangesAsync();
        Assert.Equal(JsonValueKind.Null,(await Channel()).GetProperty("pair").ValueKind);
        other.Email="";
        await db.SaveChangesAsync();

        async Task<DisciplinaryNotice> Publish(CaseStep step,bool fail=false)
        {
            var pair=(await Channel()).GetProperty("pair");
            Assert.DoesNotContain(owner.Email,pair.GetRawText());
            var input=step with {Confirmed=true,NotifyContact=pair.GetProperty("key").GetString()};
            Assert.IsType<OkObjectResult>(await Api().Advance(id,input,default));
            Assert.IsType<ConflictObjectResult>(await Api().Advance(id,input,default));
            var doc=JsonSerializer.Deserialize<CaseContent>(row.Content)!.Publications.Last().PrintId();
            var notice=await db.DisciplinaryNotices.SingleAsync(n=>n.DocumentId==doc);
            var mail=await DisciplinaryNotifications.For(db,notice).SingleAsync();
            Assert.True(await DisciplinaryNotifications.CanDeliver(db,mail,clock.UtcNow,default));
            Assert.Contains($"/mi-caso#d-{notice.Id:D}/correo",mail.Body);
            Assert.DoesNotContain("sanción",mail.Body+mail.Subject,StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(owner.Name,mail.Body);
            Assert.DoesNotContain(fact.Story,mail.Body);
            Assert.Equal("pending",mail.Status);
            Assert.Equal("pending",notice.Status);
            cloud.Setup(x=>x.SendPrivateLinkAsync("sender","fixture","573000000000","case_private","es_CO",
                "d-"+notice.Id.ToString("D"),It.IsAny<CancellationToken>())).ReturnsAsync(new WhatsAppCloudSendResult(!fail,fail?null:"test-link",null));
            Assert.True(await DisciplinaryDispatcher.Dispatch(services,default));
            Assert.False(await DisciplinaryDispatcher.Dispatch(services,default));
            Assert.Equal(fail?"failed":"accepted",notice.Status);
            clock.UtcNow=clock.UtcNow.AddMinutes(1);
            return notice;
        }

        async Task<JsonElement> View(DisciplinaryNotice notice)
        {
            Assert.IsType<NoContentResult>(await portal.Code(new(notice.Id,Email:true),default));
            Assert.IsType<UnauthorizedResult>(await portal.Verify(new(notice.Id,otp),default));
            var verified=Assert.IsType<OkObjectResult>(await portal.Verify(new(notice.Id,otp,Email:true),default));
            Assert.IsType<BadRequestResult>(await portal.Verify(new(notice.Id,otp,Email:true),default));
            return JsonSerializer.SerializeToElement(verified.Value,JsonSerializerOptions.Web);
        }

        var first=await Publish(new(row.Version,warning?"warn":"approve"),true);
        var access=await View(first);
        Assert.Equal("approved",row.State);
        Assert.Null(JsonSerializer.Deserialize<CaseContent>(row.Content)!.Deadline);
        var session=access.GetProperty("session").GetString();
        Assert.IsType<FileContentResult>(await portal.Download(new(first.Id,Session:session,FileId:first.DocumentId),default));
        owner.Email="changed@example.org";
        await db.SaveChangesAsync();
        Assert.IsType<NotFoundResult>(await portal.Download(new(first.Id,Session:session,FileId:first.DocumentId),default));
        Assert.False(await DisciplinaryNotifications.CanDeliver(db,db.EmailOutboxMessages.Single(),clock.UtcNow,default));
        owner.Email="demo@example.org";
        await db.SaveChangesAsync();
        if(automatic)
        {
            var input=new DisciplinaryPortalController.Access(first.Id,Session:session,FileId:first.DocumentId);
            Assert.IsType<OkObjectResult>(await portal.Receipt(input,default));
            if(warning)
            {
                Assert.Equal("closed",row.State);
                Assert.Null(row.DueAt);
                Assert.Equal("Respete el horario.",access.GetProperty("record").GetProperty("guidance").GetString());
                var version=row.Version;
                Assert.IsType<OkObjectResult>(await portal.Receipt(input,default));
                Assert.Equal(version,row.Version);
                Assert.IsType<FileContentResult>(await portal.Download(input,default));
                return;
            }
            Assert.Equal("waiting",row.State);
            Assert.Equal(new DateTime(2026,12,11,4,59,59,999,DateTimeKind.Utc),row.DueAt);
            Assert.True(first.ExpiresAt>=row.DueAt.Value.AddDays(1));
            Assert.Contains("correo",JsonSerializer.Deserialize<CaseContent>(row.Content)!.Publications[0].Receipt);
        }
        else await Publish(new(row.Version,"deliverDigital","Recepción verificada",clock.UtcNow,clock.UtcNow.AddDays(9)));
        var deadline=await Publish(new(row.Version,"deadline","Ampliación",Until:clock.UtcNow.AddDays(14)));
        Assert.True(first.ExpiresAt>clock.UtcNow.AddDays(14));
        var updated=await View(deadline);
        Assert.Equal("waiting",updated.GetProperty("record").GetProperty("status").GetString());
        var reply=new DisciplinaryPortalController.ResponseInput(deadline.Id,updated.GetProperty("session").GetString()!,
            row.Version,"response","Respuesta privada");
        Assert.IsType<OkObjectResult>(await portal.Respond(reply,null,default));
        clock.UtcNow=clock.UtcNow.AddDays(15);
        var decision=await Publish(new(row.Version,"decide","Sanción",Findings:["Valoración"],Review:"Por escrito",Outcome:"sanction"));
        Assert.Equal("decided",(await View(decision)).GetProperty("record").GetProperty("status").GetString());
        await Publish(new(row.Version,"deliver","Constancia",clock.UtcNow,clock.UtcNow.AddDays(2)));
        if(appeal)Assert.IsType<OkObjectResult>(await Api().Advance(id,new(row.Version,"appeal","Revisar"),default));
        clock.UtcNow=clock.UtcNow.AddDays(3);
        if(appeal)await Publish(new(row.Version,"resolve","Revocada",Outcome:"archive"));
        var closure=await Publish(appeal?new(row.Version,"deliver","Constancia",clock.UtcNow):new(row.Version,"close","Plazo vencido"));
        var closed=(await View(closure)).GetProperty("record");
        Assert.Equal("closed",closed.GetProperty("status").GetString());
        Assert.False(string.IsNullOrEmpty(closed.GetProperty("closure").GetString()));
        Assert.Equal(automatic?5:appeal?7:6,db.EmailOutboxMessages.Count());
        Assert.Equal(db.DisciplinaryNotices.Count(),db.EmailOutboxMessages.Count());
        Assert.IsType<OkObjectResult>(await Api().Revoke(id,closure.Id,new(row.Version,"Retiro"),default));
        Assert.False(await DisciplinaryNotifications.CanDeliver(db,await DisciplinaryNotifications.For(db,closure).SingleAsync(),clock.UtcNow,default));
        Assert.IsType<NotFoundResult>(await portal.Code(new(closure.Id,Email:true),default));
    }

    [Fact]
    public async Task DraftsKeepGpsPrivateAndUnique()
    {
        var gps = fact with {IncidentId=1,Articles=[]};
        var draft=new DisciplinaryCasesController.Draft(0,2,1,[gps,gps with{Id=Guid.NewGuid(),IncidentId=2}]);
        Assert.IsType<OkObjectResult>(await Api().Save(id,draft,default));
        Assert.IsType<ConflictObjectResult>(await Api().Save(Guid.NewGuid(),draft,default));
        for(int i=0;i<3;i++)Assert.IsType<OkObjectResult>(await Api().Save(Guid.NewGuid(),new(0,2,1,[fact]),default));
        Assert.Equal(4,db.DisciplinaryCases.Count());
        var inbox=Assert.IsType<OkObjectResult>(await Api().List(1,2,"drafts",1,default));
        var items=JsonSerializer.SerializeToElement(inbox.Value,JsonSerializerOptions.Web).GetProperty("items");
        Assert.Equal(4,items.GetArrayLength());
        Assert.False(items[0].TryGetProperty("content",out _));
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
    public async Task StayIsRecheckedBeforeApprovalAndFrozenAfterwards()
    {
        var source=db.DeliveryTrackingIncidents.Single(i=>i.Id==1);
        source.DurationSeconds=1200;
        source.DeliveryRouteId=20;
        var order=new Order {Id=23,Type=OrderType.Delivery,DeliveryManId=2,BranchId=1,DeliveryRouteId=20,
            Address=new Address{AddressText="Calle 50 # 65-12"}};
        order.AddStatusTime(SenorArroz.Domain.Enums.OrderStatus.Delivered,source.StartedAt.AddMinutes(-2));
        db.Orders.Add(order);
        await db.SaveChangesAsync();
        var forged=new DeliveryStayReview(source.StartedAt,source.EndedAt,null,null,0,[],"Falso","Falso","Falso");
        await Api().Save(id,new(0,2,1,[fact with {IncidentId=1,StayContext=forged}]),default);
        var row=db.DisciplinaryCases.Single();
        DeliveryStayReview Review()=>JsonSerializer.Deserialize<CaseContent>(row.Content)!.Facts.Single().StayContext!;
        Assert.DoesNotContain("Falso",row.Content);
        Assert.Contains("07:58:00",Assert.Single(Review().Orders).Label);
        db.EmployeeLunches.Add(new EmployeeLunch {UserId=2,BranchId=1,StartedAt=source.StartedAt,EndedAt=source.EndedAt});
        await db.SaveChangesAsync();
        Assert.IsType<ConflictObjectResult>(await Api().Advance(id,new(row.Version,"approve",Confirmed:true),default));
        Assert.Contains("Toda la permanencia",Review().Assessment);
        Assert.Equal("draft",row.State);
        Assert.Empty(db.DisciplinaryDocuments);
        Assert.IsType<OkObjectResult>(await Api().Advance(id,new(row.Version,"approve",Confirmed:true),default));
        using(var preview=PdfReader.Open(new MemoryStream(db.DisciplinaryDocuments.Single().Pdf),PdfDocumentOpenMode.Import))
            Assert.Equal(0,preview.Pages[0].Annotations.Count);
        order.Address.AddressText="Otra dirección";
        order.AddStatusTime(SenorArroz.Domain.Enums.OrderStatus.Delivered,source.StartedAt.AddMinutes(30));
        await db.SaveChangesAsync();
        Assert.Contains("07:58:00",Assert.Single(Review().Orders).Label);
        Assert.Equal("Calle 50 # 65-12",Assert.Single(Review().Orders).Address);
    }

    [Fact]
    public async Task FullHearingWithAppealAndFrozenRecords()
    {
        var draft=fact with {IncidentId=1};
        await Api().Save(id,new(0,2,1,[draft]),default);
        var row=await db.DisciplinaryCases.SingleAsync();
        async Task Apply(string action,string text="Registro de prueba",DateTime? at=null,DateTime? until=null)
        {
            var input=new CaseStep(row.Version,action,text,at,until,["Respuesta y pruebas valoradas"],"Por escrito ante el representante",true,
                action switch {"resolve"=>"archive","decide"=>"sanction",_=>null});
            Assert.IsType<OkObjectResult>(await Api().Advance(id,input,default));
        }
        Task Fails(string action)=>Assert.ThrowsAsync<SenorArroz.Domain.Exceptions.BusinessException>(()=>Apply(action));
        Assert.IsType<ForbidResult>(await Api(8).Advance(id,new(row.Version,"approve"),default));
        await Apply("approve");
        var frozen=(await db.DisciplinaryDocuments.SingleAsync()).Pdf.ToArray();
        using (var pdf=PdfReader.Open(new MemoryStream(frozen),PdfDocumentOpenMode.Import))
        {
            Assert.Equal(1,pdf.PageCount);
            var resources=pdf.Pages[0].Elements.GetDictionary("/Resources");
            Assert.NotNull(resources?.Elements.GetDictionary("/XObject"));
        }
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
        await Assert.ThrowsAsync<SenorArroz.Domain.Exceptions.BusinessException>(()=>Apply("verbal","Pregunta: ¿Qué pasó?\nRespuesta: "));
        await Apply("verbal","Pregunta: ¿Qué pasó?\nRespuesta: Me cambiaron el turno.");
        await Apply("decide");
        await Apply("deliver",at:clock.UtcNow,until:clock.UtcNow.AddDays(3));
        await Apply("appeal");
        clock.UtcNow=clock.UtcNow.AddDays(4);
        await Fails("close");
        await Apply("resolve");
        await Apply("deliver",at:clock.UtcNow);
        Assert.Equal("closed",row.State);
        Assert.Contains(db.DisciplinaryDocuments,x=>x.Pdf.SequenceEqual(frozen));
        var data=JsonSerializer.Deserialize<CaseContent>(row.Content)!;
        Assert.Equal(8,data.Publications.Count);
        Assert.DoesNotContain(data.Publications,p=>p.Kind=="receipt");
        Assert.Equal(3,data.Publications.Count(p=>p.Delivery!=null));
        Assert.Contains("no genera antecedente",CaseProcedure.Closure(row,data));
        var opening=data.Publications[0];
        Assert.Null(opening.Delivery!.Until);
        Assert.Equal(frozen,Assert.IsType<FileContentResult>(await Api().Document(id,opening.Id,default,original:true)).FileContents);
        var copy=Assert.IsType<FileContentResult>(await Api().Document(id,opening.Id,default));
        Assert.NotEqual(frozen,copy.FileContents);
        Assert.Equal(db.DisciplinaryDocuments.Single(d=>d.Id==opening.PrintId()).Pdf,copy.FileContents);
        Assert.Equal("archive",data.Publications.Last().Outcome);
        Assert.Equal(clock.UtcNow,data.Publications.Last().ClosedAt);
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
    public async Task NewOpeningsUseConfiguredDaysAndRespectColombianHolidays()
    {
        Assert.Equal(5,JsonSerializer.Deserialize<CaseContent>("{}")!.DefenseDays);
        config["Discipline:1:DefenseBusinessDays"]="3";
        await Api().Save(id,new(0,2,1,[fact with {IncidentId=1}]),default);
        var row=await db.DisciplinaryCases.SingleAsync();
        Assert.IsType<OkObjectResult>(await Api().Advance(id,new(row.Version,"approve",Confirmed:true),default));
        Assert.Equal(3,JsonSerializer.Deserialize<CaseContent>(row.Content)!.DefenseDays);
        config["Discipline:1:DefenseBusinessDays"]="5";
        var delivery=new CaseStep(row.Version,"deliver","Recibido",clock.UtcNow,clock.UtcNow.AddDays(2),Confirmed:true);
        await Assert.ThrowsAsync<SenorArroz.Domain.Exceptions.BusinessException>(()=>Api().Advance(id,delivery,default));
        var until=clock.UtcNow.AddDays(5);
        Assert.IsType<OkObjectResult>(await Api().Advance(id,delivery with {Until=until},default));
        Assert.Equal(until,row.DueAt);
        Assert.IsType<ConflictObjectResult>(await Api().Advance(id,new(row.Version,"correctTerm","Cambio",Confirmed:true),default));
        Assert.Equal(new DateOnly(2026,12,10),CaseProcedure.Earliest(clock.UtcNow,5));
        Assert.Equal(new DateOnly(2027,1,5),CaseProcedure.Earliest(new DateTime(2026,12,30,19,0,0,DateTimeKind.Utc),3));
    }

    [Fact]
    public async Task LaterDefenseDeadlineExtendsActiveEvidencePastVacation()
    {
        config["Discipline:1:Portal"]="true";
        config["Discipline:1:DefenseBusinessDays"]="3";
        db.Users.Local.Single(x=>x.Id==2).Phone="3000000000";
        await db.SaveChangesAsync();
        clock.UtcNow=new DateTime(2026,12,31,18,0,0,DateTimeKind.Utc);
        await Api().Save(id,new(0,2,1,[fact with {IncidentId=1}]),default);
        var row=await db.DisciplinaryCases.SingleAsync();
        await Api().Advance(id,new(row.Version,"approve",Confirmed:true),default);
        var access=Assert.Single(db.DisciplinaryNotices);
        var until=new DateTime(2027,1,22,22,0,0,DateTimeKind.Utc);
        Assert.IsType<OkObjectResult>(await Api().Advance(id,new(row.Version,"deliver","Recibido, con anexos.",
            clock.UtcNow,until,Confirmed:true),default));
        Assert.Equal(until,row.DueAt);
        Assert.Equal(until.AddDays(1),access.ExpiresAt);
        var extension=until.AddDays(3);
        Assert.IsType<OkObjectResult>(await Api().Advance(id,new(row.Version,"deadline","Ampliación",Until:extension,Confirmed:true),default));
        Assert.Equal(extension,row.DueAt);
        Assert.Equal(extension.AddDays(1),access.ExpiresAt);
    }

    [Fact]
    public async Task CorrectionKeepsOriginalAndInvalidatesOnlyUnusedAccess()
    {
        config["Discipline:1:Portal"]="true";
        db.Users.Local.Single(x=>x.Id==2).Phone="3000000000";
        await db.SaveChangesAsync();
        await Api().Save(id,new(0,2,1,[fact with {IncidentId=1}]),default);
        var row=await db.DisciplinaryCases.SingleAsync();
        await Api().Advance(id,new(row.Version,"approve",Confirmed:true),default);
        var original=Assert.Single(db.DisciplinaryDocuments);
        var bytes=original.Pdf.ToArray();
        var notice=Assert.Single(db.DisciplinaryNotices);
        var change=new CaseStep(row.Version,"correctTerm","No entregada. Aplicar el plazo del RIT.",Confirmed:true);
        Assert.IsType<ConflictObjectResult>(await Api().Advance(id,change,default));
        config["Discipline:1:DefenseBusinessDays"]="3";
        Assert.Equal(5,JsonSerializer.Deserialize<CaseContent>(row.Content)!.DefenseDays);
        Assert.IsType<ForbidResult>(await Api(8).Advance(id,change,default));
        await Assert.ThrowsAsync<SenorArroz.Domain.Exceptions.BusinessException>(()=>Api().Advance(id,change with {Confirmed=false},default));
        notice.AccessedAt=clock.UtcNow;
        await db.SaveChangesAsync();
        Assert.IsType<ConflictObjectResult>(await Api().Advance(id,change,default));
        notice.AccessedAt=null;
        notice.Status="accepted";
        await db.SaveChangesAsync();
        Assert.IsType<ConflictObjectResult>(await Api().Advance(id,change,default));
        notice.Status="pdf";
        notice.SentAt=clock.UtcNow;
        await db.SaveChangesAsync();
        Assert.IsType<ConflictObjectResult>(await Api().Advance(id,change,default));
        notice.SentAt=null;
        await db.SaveChangesAsync();
        Assert.Null(notice.RevokedAt);
        Assert.IsType<OkObjectResult>(await Api().Advance(id,change,default));
        Assert.IsType<ConflictObjectResult>(await Api().Advance(id,change,default));
        Assert.Equal("draft",row.State);
        var data=JsonSerializer.Deserialize<CaseContent>(row.Content)!;
        Assert.Equal(3,data.DefenseDays);
        Assert.Equal(original.Id,Assert.Single(data.ReplacedOpenings).Id);
        Assert.Empty(data.Publications);
        Assert.Null(data.Deadline);
        Assert.NotNull(notice.RevokedAt);
        var version=row.Version;
        var preview=Assert.IsType<FileContentResult>(await Api().Pdf(id,default));
        Assert.Equal($"apertura-borrador-v{version}.pdf",preview.FileDownloadName);
        using(var pdf=PdfReader.Open(new MemoryStream(preview.FileContents),PdfDocumentOpenMode.Import))
        {
            Assert.Equal("Borrador de apertura",pdf.Info.Title);
            Assert.Equal(0,pdf.Pages[0].Annotations.Count);
        }
        Assert.Equal(version,row.Version);
        Assert.Equal("draft",row.State);
        Assert.Empty(db.EmailOutboxMessages);
        Assert.Single(db.DisciplinaryNotices);
        Assert.Single(db.DisciplinaryDocuments);
        Assert.Equal(bytes,Assert.IsType<FileContentResult>(await Api().Document(id,original.Id,default)).FileContents);
        Assert.IsType<OkObjectResult>(await Api().Advance(id,new(row.Version,"approve",Confirmed:true),default));
        Assert.Equal(2,db.DisciplinaryDocuments.Count());
        Assert.NotEqual(notice.Id,db.DisciplinaryNotices.Single(n=>n.RevokedAt==null).Id);
    }

    [Fact]
    public async Task PrintedEvidenceRequiresVerifiedContactAndOtpWithoutDispatch()
    {
        config["Discipline:1:Portal"]="true";
        var employee=db.Users.Local.Single(x=>x.Id==2);
        employee.Phone="3000000000";
        await db.SaveChangesAsync();
        await Api().Save(id,new(0,2,1,[fact with {IncidentId=1}]),default);
        var row=await db.DisciplinaryCases.SingleAsync();
        Assert.IsType<OkObjectResult>(await Api().Advance(id,new(row.Version,"approve",Confirmed:true),default));
        var doc=Assert.Single(db.DisciplinaryDocuments);
        var access=Assert.Single(db.DisciplinaryNotices);
        Assert.Equal("pdf",access.Status);
        Assert.Equal(doc.Id,access.DocumentId);
        Assert.Null(access.MessageId);
        Assert.Null(access.SentAt);
        Assert.False(access.Available(access.ExpiresAt));
        using var pdf=PdfReader.Open(new MemoryStream(doc.Pdf),PdfDocumentOpenMode.Import);
        Assert.Equal(2,pdf.Pages[0].Annotations.Count);
        Assert.EndsWith($"#d-{access.Id:D}/evidencia/1",pdf.Pages[0].Annotations[0].Elements.GetDictionary("/A")!.Elements.GetString("/URI"));
        var cloud=new Mock<IWhatsAppCloudClient>(MockBehavior.Strict);
        var messenger=new DeliveryCaseMessenger(db,config,cloud.Object);
        var portal=new DisciplinaryPortalController(db,TestTenantContext.Default,config,clock,
            new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(),messenger,
            new DisciplinaryStorage(config,TestTenantContext.Default));
        Assert.IsType<ConflictObjectResult>(await portal.Code(new(access.Id),default));
        Assert.IsType<UnauthorizedResult>(await portal.Download(new(access.Id,FileId:doc.Id),default));
        Assert.Null(access.RevokedAt);
        Assert.Null(access.Challenge);
        config["StaffMfa:Accounts:1:2"]=employee.Phone;
        Assert.IsType<BadRequestResult>(await portal.Verify(new(access.Id,"000000"),default));
        Assert.IsType<UnauthorizedResult>(await portal.Download(new(access.Id,FileId:doc.Id),default));
        employee.Phone="3000000001";
        await db.SaveChangesAsync();
        Assert.IsType<NotFoundResult>(await portal.Code(new(access.Id),default));
        Assert.NotNull(access.RevokedAt);
        cloud.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(true,true,false)]
    [InlineData(false,true,true)]
    public async Task PortalDeliveryAndAuthenticatedReceipt(bool send,bool automatic=false,bool vacation=false)
    {
        if(automatic)
        {
            clock.UtcNow=new DateTime(2026,12,31,19,0,0,DateTimeKind.Utc);
            config["Discipline:1:DefenseBusinessDays"]="3";
        }
        config["Discipline:1:Portal"]="true";
        config["Discipline:1:Send"]=send.ToString();
        config["Discipline:1:Template"]="case_private";
        config["Discipline:Dispatch"]="true";
        config["StaffMfa:Accounts:1:2"]="+573000000000";
        config["StaffMfa:WhatsAppTemplate"]="otp";
        config["StaffMfa:SenderBranchId"]="1";
        config["StaffMfa:SenderNumberId"]="sender";
        config["StaffMfa:SenderTokenSha256"]=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("fixture"u8));
        var owner=db.Users.Local.Single(x=>x.Id==2);
        owner.Phone="3000000000";
        db.WhatsAppBranchSettings.Add(new WhatsAppBranchSetting{BranchId=1,PhoneNumberId="sender",
            AccessToken="fixture",IsActive=true,IsVerified=true});
        await db.SaveChangesAsync();
        var cloud=new Mock<IWhatsAppCloudClient>(MockBehavior.Strict);
        var otp="";
        cloud.Setup(x=>x.SendAuthenticationTemplateMessageAsync("sender","fixture","573000000000","otp","es_CO",
                It.IsAny<string>(),It.IsAny<CancellationToken>()))
            .Callback((string _,string _,string _,string _,string _,string value,CancellationToken _)=>otp=value)
            .ReturnsAsync(new WhatsAppCloudSendResult(true,"test-code",null));
        var messenger=new DeliveryCaseMessenger(db,config,cloud.Object);
        var other=db.Users.Local.Single(x=>x.Id==3);
        other.Phone="+57 300 000-0000";
        await db.SaveChangesAsync();
        Assert.False((await messenger.DisciplineContactAsync(1,2,1,default)).Verified);
        other.Phone="";
        await db.SaveChangesAsync();
        using var services=new ServiceCollection().AddSingleton<IApplicationDbContext>(db)
            .AddSingleton<ITenantExecutionContext>(TestTenantContext.Default).AddSingleton<IClock>(clock)
            .AddSingleton(config).AddSingleton(messenger).BuildServiceProvider();
        await Api().Save(id,new(0,2,1,[fact with {IncidentId=1}]),default);
        var row=await db.DisciplinaryCases.SingleAsync();
        await Api().Advance(id,new(row.Version,"approve",Confirmed:true,
            VacationUntil:vacation?new DateOnly(2027,1,19):null),default);
        var document=await db.DisciplinaryDocuments.SingleAsync();
        async Task<IActionResult> Notify()=>await Api().Send(id,new(row.Version,document.Id,"0000",true),messenger,default);
        if(send)
        {
            Assert.IsType<OkObjectResult>(await Notify());
            Assert.IsType<ConflictObjectResult>(await Notify());
        }
        else Assert.IsType<ForbidResult>(await Notify());
        var entry=Assert.Single(db.DisciplinaryNotices);
        var opening=JsonSerializer.Deserialize<CaseContent>(row.Content)!.Publications.Single();
        if(send)Assert.Equal(opening.EvidenceNoticeId,entry.Id);
        else Assert.Null(opening.EvidenceNoticeId);
        using(var preview=PdfReader.Open(new MemoryStream(document.Pdf),PdfDocumentOpenMode.Import))
        {
            var links=preview.Pages[0].Annotations;
            Assert.Equal(2,links.Count);
            var uri=links[0].Elements.GetDictionary("/A")!.Elements.GetString("/URI");
            Assert.Equal($"https://senorarroz.up.railway.app/mi-caso#d-{entry.Id:D}/evidencia/1",uri);
            Assert.Equal(uri,links[1].Elements.GetDictionary("/A")!.Elements.GetString("/URI"));
        }
        cloud.Setup(x=>x.SendPrivateLinkAsync("sender","fixture","573000000000","case_private","es_CO",
            "d-"+entry.Id.ToString("D"),It.IsAny<CancellationToken>())).ReturnsAsync(new WhatsAppCloudSendResult(true,"test-link",null));
        Assert.Equal(send,await DisciplinaryDispatcher.Dispatch(services,default));
        Assert.False(await DisciplinaryDispatcher.Dispatch(services,default));
        Assert.Equal(send?"accepted":"pdf",entry.Status);
        var portal=new DisciplinaryPortalController(db,TestTenantContext.Default,config,clock,
            new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(),messenger,
            new DisciplinaryStorage(config,TestTenantContext.Default));
        Assert.IsType<UnauthorizedResult>(await portal.Download(new(entry.Id,FileId:document.Id),default));
        Assert.IsType<NoContentResult>(await portal.Code(new(entry.Id),default));
        Assert.Equal(429,Assert.IsType<StatusCodeResult>(await portal.Code(new(entry.Id),default)).StatusCode);
        var result=Assert.IsType<OkObjectResult>(await portal.Verify(new(entry.Id,otp),default));
        Assert.IsType<BadRequestResult>(await portal.Verify(new(entry.Id,otp),default));
        var json=JsonSerializer.SerializeToElement(result.Value,JsonSerializerOptions.Web);
        Assert.False(json.GetProperty("record").TryGetProperty("history",out _));
        Assert.Equal("Sin registro",json.GetProperty("record").GetProperty("facts")[0].GetProperty("stayContext").GetProperty("lunch").GetString());
        var token=json.GetProperty("session").GetString()!;
        Assert.Equal(document.Pdf,Assert.IsType<FileContentResult>(await portal.Download(new(entry.Id,Session:token,FileId:document.Id),default)).FileContents);
        Assert.IsType<FileContentResult>(await portal.Download(new(entry.Id,Session:token,Source:1),default));
        Assert.IsType<NotFoundResult>(await portal.Download(new(entry.Id,Session:token,Source:2),default));
        if(automatic)
        {
            Assert.Equal(document.Id,json.GetProperty("record").GetProperty("receiptFor").GetGuid());
            Assert.Null(row.DueAt);
            var version=row.Version;
            var receipt=new DisciplinaryPortalController.Access(entry.Id,Session:token,FileId:document.Id);
            Assert.IsType<UnauthorizedResult>(await portal.Receipt(receipt with {Session=null},default));
            Assert.IsType<ConflictResult>(await portal.Receipt(receipt with {FileId=Guid.NewGuid()},default));
            var pdfBytes=document.Pdf;
            document.Pdf=[];
            await db.SaveChangesAsync();
            Assert.IsType<ConflictObjectResult>(await portal.Receipt(receipt,default));
            Assert.Null(row.DueAt);
            document.Pdf=pdfBytes;
            var incident=await db.DeliveryTrackingIncidents.SingleAsync(i=>i.Id==1);
            incident.EvidenceComplete=false;
            await db.SaveChangesAsync();
            Assert.IsType<ConflictObjectResult>(await portal.Receipt(receipt,default));
            Assert.Equal(version,row.Version);
            Assert.Null(row.DueAt);
            incident.EvidenceComplete=true;
            await db.SaveChangesAsync();
            var expected=new DateTime(2027,1,vacation?23:7,4,59,59,999,DateTimeKind.Utc);
            if(vacation)Assert.True(entry.ExpiresAt>expected);
            var received=clock.UtcNow=clock.UtcNow.AddMinutes(1);
            var resultView=Assert.IsType<OkObjectResult>(await portal.Receipt(receipt,default));
            var view=JsonSerializer.SerializeToElement(resultView.Value,JsonSerializerOptions.Web);
            Assert.Equal(expected,view.GetProperty("deadline").GetDateTime());
            Assert.Equal(received,view.GetProperty("docs")[0].GetProperty("deliveredAt").GetDateTime());
            Assert.Equal("waiting",view.GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.Null,view.GetProperty("receiptFor").ValueKind);
            var saved=JsonSerializer.Deserialize<CaseContent>(row.Content)!;
            Assert.Equal(row.UserId,saved.History.Last().Actor);
            Assert.Equal(expected,saved.Publications.Single().Delivery!.Until);
            Assert.Equal(received,saved.Publications.Single().DeliveredAt);
            Assert.Equal(expected,row.DueAt);
            Assert.True(entry.ExpiresAt>expected);
            clock.UtcNow=clock.UtcNow.AddMinutes(2);
            Assert.IsType<OkObjectResult>(await portal.Receipt(receipt,default));
            Assert.Equal(version+1,row.Version);
            Assert.Equal(2,db.DisciplinaryDocuments.Count());
            Assert.Equal(document.Pdf,Assert.IsType<FileContentResult>(await Api().Document(id,document.Id,default,true)).FileContents);
            var copy=Assert.IsType<FileContentResult>(await portal.Download(receipt,default));
            using(var pdf=PdfReader.Open(new MemoryStream(copy.FileContents),PdfDocumentOpenMode.Import))
                Assert.Equal(2,pdf.Pages[0].Annotations.Count);
            Assert.IsType<OkObjectResult>(await portal.Respond(new(entry.Id,token,row.Version,"response","Mi versión"),null,default));
            var extension=new CaseStep(row.Version,"deadline",Confirmed:true,VacationUntil:new DateOnly(2027,1,26));
            Assert.IsType<OkObjectResult>(await Api().Advance(id,extension,default));
            Assert.Equal(new DateTime(2027,1,30,4,59,59,999,DateTimeKind.Utc),row.DueAt);
            Assert.Equal(row.DueAt.Value.AddDays(1),entry.ExpiresAt);
            Assert.IsType<OkObjectResult>(await portal.Receipt(receipt,default));
            Assert.Equal(row.DueAt.Value.AddDays(1),entry.ExpiresAt);
            await Assert.ThrowsAsync<SenorArroz.Domain.Exceptions.BusinessException>(()=>
                Api().Advance(id,extension with {Version=row.Version,VacationUntil=new DateOnly(2027,1,19)},default));
            clock.UtcNow=clock.UtcNow.AddMinutes(21);
            Assert.IsType<UnauthorizedResult>(await portal.Receipt(receipt,default));
            return;
        }
        var reply=new DisciplinaryPortalController.ResponseInput(entry.Id,token,row.Version,"response","Solicité permiso.");
        Assert.IsType<OkObjectResult>(await portal.Respond(reply,null,default));
        Assert.IsType<ConflictResult>(await portal.Respond(reply,null,default));
        Assert.Equal("approved",row.State);
        Assert.IsType<OkObjectResult>(await Api().Advance(id,new(row.Version,"deliverDigital","Recepción verificada",At:clock.UtcNow,Confirmed:true),default));
        var content=JsonSerializer.Deserialize<CaseContent>(row.Content)!;
        Assert.Equal("waiting",row.State);
        Assert.Null(content.Deadline);
        Assert.Equal(clock.UtcNow,content.Publications[0].DeliveredAt);
        Assert.Null(content.Publications[1].DeliveredAt);
        Assert.DoesNotContain("Recepción verificada",content.Publications.Last().Text);
        Assert.Equal("Portal privado",content.Publications[0].Delivery!.Channel);
        Assert.Equal(2,content.Publications.Count);
        var delivered=Assert.IsType<FileContentResult>(await portal.Download(new(entry.Id,Session:token,FileId:document.Id),default));
        var copyId=content.Publications[0].PrintId();
        Assert.Equal(db.DisciplinaryDocuments.Single(d=>d.Id==copyId).Pdf,delivered.FileContents);
        using(var copy=PdfReader.Open(new MemoryStream(delivered.FileContents),PdfDocumentOpenMode.Import))
            Assert.Equal(2,copy.Pages[0].Annotations.Count);
        Assert.IsType<NotFoundResult>(await portal.Download(new(entry.Id,Session:token,FileId:copyId),default));
        owner.Phone="3000000001";
        await db.SaveChangesAsync();
        Assert.IsType<NotFoundResult>(await portal.Download(new(entry.Id,Session:token,FileId:document.Id),default));
        Assert.NotNull(entry.RevokedAt);
        if(!send)return;
        owner.Phone="3000000000";
        await db.SaveChangesAsync();
        Assert.IsType<OkObjectResult>(await Notify());
        Assert.NotEqual(entry.Id,db.DisciplinaryNotices.Single(x=>x.RevokedAt==null).Id);
        Assert.IsType<NotFoundResult>(await portal.Download(new(entry.Id,Session:token,FileId:document.Id),default));
    }

    [Fact]
    public void EarlyAppealStillRequiresDeliveryAndResolution()
    {
        var row=new DisciplinaryCase{State="decided",Version=4};
        var now=clock.UtcNow;
        var data=new CaseContent{Publications=[new CasePublication(Guid.NewGuid(),"decide",4,now,"Demo","Decisión",[],null,[],[])]};
        var appeal=new CaseStep(4,"appeal","Solicito revisión.");
        Assert.Throws<SenorArroz.Domain.Exceptions.BusinessException>(()=>CaseProcedure.Apply(row,data,appeal,now,"Demo",null));
        CaseProcedure.Apply(row,data,appeal,now,"Demo",null,viaPortal:true);
        Assert.Equal("decided",row.State);
        row.Version++;
        CaseProcedure.Apply(row,data,new(5,"deliver","Constancia",now,now.AddDays(2),Confirmed:true),now,"Demo",null);
        Assert.Equal("appealed",row.State);
        Assert.Equal(now,data.Publications[0].DeliveredAt);
        Assert.Null(data.Publications[1].DeliveredAt);
    }

    [Theory]
    [InlineData("archive","sin sanción")]
    [InlineData("sanction","con antecedente")]
    [InlineData("sanctionNoRecord","sin antecedente")]
    public async Task UncontestedDecisionKeepsTheSelectedOutcomeAndFreezesCopies(string outcome,string result)
    {
        await Api().Save(id,new(0,2,1,[fact with {IncidentId=1}]),default);
        var row=await db.DisciplinaryCases.SingleAsync();
        async Task Step(CaseStep step)=>Assert.IsType<OkObjectResult>(await Api().Advance(id,step,default));
        await Step(new(row.Version,"approve",Confirmed:true));
        await Step(new(row.Version,"deliver","Interno",clock.UtcNow,clock.UtcNow.AddDays(9),Confirmed:true));
        clock.UtcNow=clock.UtcNow.AddDays(10);
        var decision=new CaseStep(row.Version,"decide","Conclusión",Findings:["Valoración"],Review:"Por escrito",Confirmed:true);
        await Assert.ThrowsAsync<SenorArroz.Domain.Exceptions.BusinessException>(()=>Step(decision));
        Assert.Equal("waiting",row.State);
        await Step(decision with {Outcome=outcome});
        await Step(new(row.Version,"deliver","Recibido",clock.UtcNow,clock.UtcNow.AddDays(2),Confirmed:true));
        var prior=JsonSerializer.Deserialize<CaseContent>(row.Content)!;
        Assert.Null(CaseProcedure.Closure(row,prior));
        clock.UtcNow=clock.UtcNow.AddDays(3);
        await Step(new(row.Version,"close","Sin recurso",Confirmed:true,Outcome:"otro"));
        var final=JsonSerializer.Deserialize<CaseContent>(row.Content)!;
        var last=final.Publications.Last();
        Assert.Equal("closed",row.State);
        Assert.Contains(result,CaseProcedure.Closure(row,final));
        Assert.Equal(outcome,last.Outcome);
        Assert.NotEqual(last.PrintId(),prior.Publications.Last().PrintId());
        Assert.Equal(5,db.DisciplinaryDocuments.Count());
        Assert.Equal(db.DisciplinaryDocuments.Single(d=>d.Id==last.PrintId()).Pdf,
            Assert.IsType<FileContentResult>(await Api().Pdf(id,default)).FileContents);
    }

    [Fact]
    public async Task SuggestionsUseCurrentStayEvidenceWithoutSharingEmployeeData()
    {
        var source=db.DeliveryTrackingIncidents.Single(i=>i.Id==1);
        source.DurationSeconds=1200;
        source.EndedAt=source.StartedAt.AddSeconds(source.DurationSeconds);
        source.DeliveryRouteId=87654;
        source.AverageAccuracyMeters=8;
        var lunch=new EmployeeLunch {UserId=2,BranchId=1,StartedAt=source.StartedAt.AddMinutes(-30),EndedAt=source.StartedAt};
        var leave=new EmployeeLeaveRequest {UserId=2,BranchId=1,Status="approved",StartsAt=source.EndedAt,EndsAt=source.EndedAt.AddHours(1)};
        db.EmployeeLunches.Add(lunch);
        db.EmployeeLeaveRequests.Add(leave);
        await db.SaveChangesAsync();
        config["Discipline:1:Provider"]="fixture";
        config["Discipline:1:Model"]="test";
        var provider=new Mock<IAiChatProvider>();
        string? sent=null;
        provider.Setup(x=>x.GenerateAsync(It.IsAny<AiChatRequest>(),It.IsAny<CancellationToken>()))
            .Callback<AiChatRequest,CancellationToken>((request,_)=>sent=JsonSerializer.Serialize(request.Messages))
            .ReturnsAsync(new AiChatResponse("""[{"code":"118.22","reason":"Solo ante una diligencia personal.","question":"¿Qué motivó la parada?"}]""",[],"test",null,null,null));
        var providers=Mock.Of<IAiChatProviderResolver>(x=>x.Resolve("fixture")==provider.Object);
        var keys=Mock.Of<IAiApiKeyProvider>(x=>x.GetApiKey("fixture")=="key");
        const string story="El GPS registró una permanencia de 08:00:00 a 08:20:00. Ruta #87654. NombreSecreto.";
        async Task<Assessment> Suggest()=>Assert.IsType<Assessment>(Assert.IsType<OkObjectResult>(
            await Api().Suggest(new(story,1),providers,keys,default)).Value);
        var result=await Suggest();
        Assert.Equal("ai",result.Mode);
        Assert.Equal("118.22",Assert.Single(result.Items).Code);
        Assert.Contains("no coincide",result.Message);
        Assert.Contains("fuera de los horarios",sent);
        Assert.DoesNotContain("NombreSecreto",sent);
        Assert.DoesNotContain("87654",sent);
        Assert.DoesNotContain("08:20:00",sent);
        Assert.IsType<NotFoundResult>(await Api().Suggest(new(story,99),providers,keys,default));
        Assert.IsType<ForbidResult>(await Api(2).Suggest(new(story,1),providers,keys,default));

        lunch.EndedAt=null;
        await db.SaveChangesAsync();
        Assert.Contains("Falta la hora", (await Suggest()).Message);
        lunch.EndedAt=source.StartedAt.AddMinutes(1);
        await db.SaveChangesAsync();
        Assert.Contains("Solo una parte", (await Suggest()).Message);
        lunch.EndedAt=source.StartedAt;
        leave.StartsAt=source.StartedAt;
        leave.Status="pending";
        await db.SaveChangesAsync();
        Assert.Contains("sin aprobar", (await Suggest()).Message);
        leave.Status="approved";
        await db.SaveChangesAsync();
        Assert.Contains("Toda la permanencia", (await Suggest()).Message);
        leave.StartsAt=source.EndedAt;
        source.AverageAccuracyMeters=80;
        await db.SaveChangesAsync();
        Assert.Contains("impreciso", (await Suggest()).Message);
        source.AverageAccuracyMeters=8;
        var order=new Order {Id=23,Type=OrderType.Delivery,DeliveryManId=2,BranchId=1,DeliveryRouteId=source.DeliveryRouteId};
        order.AddStatusTime(OrderStatus.Delivered,source.StartedAt.AddMinutes(3));
        db.Orders.Add(order);
        await db.SaveChangesAsync();
        Assert.Contains("entrega", (await Suggest()).Message);
        provider.Verify(x=>x.GenerateAsync(It.IsAny<AiChatRequest>(),It.IsAny<CancellationToken>()),Times.Once);
    }

    [Theory]
    [InlineData("Ruta","¿Tenía permiso aprobado?")]
    [InlineData("Posible apagado de la ubicación.","¿Qué ocurrió?")]
    public async Task ReviewedStayRejectsRepeatedChecksAndUnsupportedGpsClaims(string reason,string question)
    {
        var provider=new Mock<IAiChatProvider>();
        provider.Setup(x=>x.GenerateAsync(It.IsAny<AiChatRequest>(),It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiChatResponse(JsonSerializer.Serialize(new[]{new {code="124.20",reason,question}}),[],"test",null,null,null));
        var result=await Regulation.Review("Permanencia GPS",provider.Object,"test","key",default,true);
        Assert.Equal("local",result.Mode);
        Assert.Equal(new[]{"118.22","124.20"},result.Items.Select(i=>i.Code));
        Assert.All(result.Items,i=>Assert.NotEqual(question,i.Question));
    }

    [Fact]
    public async Task SuggestionsAreGroundedAndPrivate()
    {
        Assert.Equal(122,Regulation.Catalog.Count);
        Assert.Equal(27,Regulation.Catalog["117.1"].Page);
        Assert.Equal(37,Regulation.Catalog["124.1"].Page);
        Assert.Equal(41,Regulation.Catalog["124.37"].Page);
        Assert.Contains((await Regulation.Review("Llegó 18 minutos después",null,null,null,default)).Items,x=>x.Code=="124.1");
        Assert.Empty((await Regulation.Review("Permanencia GPS 15 minutos",null,null,null,default)).Items);
        Assert.DoesNotContain((await Regulation.Review("Llegó tarde 35 minutos",null,null,null,default)).Items,x=>x.Code=="124.1");
        var provider=new Mock<IAiChatProvider>();
        string? sent=null;
        provider.Setup(x=>x.GenerateAsync(It.IsAny<AiChatRequest>(),It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiChatResponse(null,[],"test",null,null,null,Error:"Sin servicio"));
        var fallback=await Regulation.Review("Tardanza de 18 minutos",provider.Object,"test","test",default);
        Assert.Equal("local",fallback.Mode);
        Assert.Contains(fallback.Items,x=>x.Code=="124.1");
        provider.Setup(x=>x.GenerateAsync(It.IsAny<AiChatRequest>(),It.IsAny<CancellationToken>()))
            .Callback<AiChatRequest,CancellationToken>((request,_)=>sent=JsonSerializer.Serialize(request.Messages))
            .ReturnsAsync(new AiChatResponse("[{\"code\":\"124.28\",\"reason\":\"inexistente\",\"question\":\"x\"}]",[],"test",null,null,null));
        var result=await Regulation.Review("PruebaZeta llegó tarde 18 minutos, 3000000000",provider.Object,"test","test",default);
        Assert.Equal("local",result.Mode);
        Assert.Contains(result.Items,x=>x.Code=="124.1");
        Assert.DoesNotContain("PruebaZeta",sent);
        Assert.DoesNotContain("3000000000",sent);
        provider.Setup(x=>x.GenerateAsync(It.IsAny<AiChatRequest>(),It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiChatResponse("[{\"code\":\"117.1\",\"reason\":\"Se reporta una tardanza.\",\"question\":\"¿Cambió el horario?\"}]",[],"test",null,null,null));
        var valid=await Regulation.Review("Tardanza de 18 minutos",provider.Object,"test","test",default);
        Assert.Equal("ai",valid.Mode);
        Assert.Equal("117.1",Assert.Single(valid.Items).Code);
    }
}
