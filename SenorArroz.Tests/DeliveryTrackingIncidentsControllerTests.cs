using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Moq;
using Microsoft.Extensions.Configuration;
using SenorArroz.API.Services;
using SenorArroz.API.Controllers;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;
using SenorArroz.Infrastructure.Data;
using SenorArroz.Shared.Models;

namespace SenorArroz.Tests;

public class DeliveryTrackingIncidentsControllerTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private static readonly DateTime BaseTime =
        new(2026, 7, 20, 18, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task PendingListAndCounterExcludeRetractedCases()
    {
        await using var db = CreateDb();
        SeedNames(db);
        var retracted = Incident(2, 7, 11);
        retracted.ClassificationReason = SenorArroz.Application.Common.Helpers.DeliveryTrackingEvidencePolicy.RetractedStay;
        db.DeliveryTrackingIncidents.AddRange(Incident(1, 7, 11), retracted);
        await db.SaveChangesAsync();
        var controller = Controller(db, role: "admin", branchId: 7);
        var action = await controller.GetAll(reviewStatus: "pending");
        var response = Assert.IsType<ApiResponse<PagedResult<DeliveryTrackingIncidentListItemDto>>>(Assert.IsType<OkObjectResult>(action.Result).Value);
        Assert.Equal(1, Assert.Single(response.Data!.Items).Id);
        var count = Assert.IsType<OkObjectResult>(await controller.PendingCount(7, default));
        Assert.Equal(1, System.Text.Json.JsonSerializer.SerializeToElement(count.Value).GetProperty("count").GetInt32());
    }

    [Fact]
    public async Task GetAll_AdminOnlyReceivesOwnBranch()
    {
        await using var db = CreateDb();
        SeedNames(db);
        db.DeliveryTrackingIncidents.AddRange(
            Incident(1, branchId: 7, deliverymanId: 11),
            Incident(2, branchId: 8, deliverymanId: 12));
        await db.SaveChangesAsync();
        var controller = Controller(db, role: "admin", branchId: 7);

        var action = await controller.GetAll(cancellationToken: default);

        var ok = Assert.IsType<OkObjectResult>(action.Result);
        var response = Assert.IsType<ApiResponse<PagedResult<DeliveryTrackingIncidentListItemDto>>>(ok.Value);
        var item = Assert.Single(response.Data!.Items);
        Assert.Equal(1, item.Id);
        Assert.Equal("Domiciliario Uno", item.DeliverymanName);
        Assert.Equal("Centro", item.BranchName);
    }

    [Fact]
    public async Task GetAll_UsesLatestEvidenceAcrossSourcesWithStableTiesAndNulls()
    {
        await using var db = CreateDb();
        SeedNames(db);
        db.DeliveryTrackingIncidents.AddRange(
            Incident(1, branchId: 7, deliverymanId: 11),
            Incident(2, branchId: 7, deliverymanId: 11),
            Incident(3, branchId: 7, deliverymanId: 11),
            Incident(4, branchId: 8, deliverymanId: 12),
            Incident(5, branchId: 7, deliverymanId: 11));
        DeliveryIncidentLocationEvidence Location(long id, long incident, int minute, bool? gps, bool? internet)
        {
            var row = Evidence(incident, id + 1000, true, minute);
            row.Id = id;
            row.GpsEnabled = gps;
            row.InternetAvailable = internet;
            return row;
        }
        DeliveryIncidentDeviceEventEvidence Device(long id, long incident, int minute, bool? gps, bool? internet) => new()
        {
            Id = id,
            IncidentId = incident,
            SourceDeviceEventId = id + 2000,
            EventType = DeliveryDeviceEventType.GpsDisabled,
            RecordedAt = BaseTime.AddMinutes(minute),
            SyncedAt = BaseTime.AddMinutes(minute),
            GpsEnabled = gps,
            InternetAvailable = internet,
        };
        db.DeliveryIncidentLocationEvidence.AddRange(
            Location(10, 1, 1, true, true),
            Location(11, 1, 2, false, true),
            Location(12, 1, 2, true, false),
            Location(20, 2, 2, true, true),
            Location(40, 4, 10, true, true),
            Location(50, 5, 2, true, true));
        db.DeliveryIncidentDeviceEventEvidence.AddRange(
            Device(12, 1, 2, false, true), // exact cross-source tie: location wins
            Device(21, 2, 2, false, true), // same timestamp, larger ID wins
            Device(22, 2, 3, null, false), // latest timestamp wins; preserve null
            Device(41, 4, 10, false, false),
            Device(51, 5, 2, false, true)); // same timestamp, larger device ID wins
        await db.SaveChangesAsync();

        var action = await Controller(db, role: "admin", branchId: 7).GetAll(cancellationToken: default);
        var response = Assert.IsType<ApiResponse<PagedResult<DeliveryTrackingIncidentListItemDto>>>(
            Assert.IsType<OkObjectResult>(action.Result).Value);
        var items = response.Data!.Items.ToDictionary(x => x.Id);
        Assert.Equal(4, items.Count);
        Assert.True(items[1].GpsEnabled);
        Assert.False(items[1].InternetAvailable);
        Assert.Null(items[2].GpsEnabled);
        Assert.False(items[2].InternetAvailable);
        Assert.Null(items[3].GpsEnabled);
        Assert.Null(items[3].InternetAvailable);
        Assert.False(items[5].GpsEnabled);
        Assert.True(items[5].InternetAvailable);
        Assert.DoesNotContain(4L, items.Keys);
    }

    [Fact]
    public async Task Review_PreservesAutomaticFindingAndStoresHumanDecision()
    {
        await using var db = CreateDb();
        SeedNames(db);
        db.DeliveryTrackingIncidents.Add(Incident(1, branchId: 7, deliverymanId: 11));
        await db.SaveChangesAsync();
        var reviewedAt = BaseTime.AddHours(2);
        var controller = Controller(db, role: "admin", branchId: 7, userId: 21, now: reviewedAt);

        var action = await controller.Review(1, new ReviewDeliveryTrackingIncidentRequest
        {
            ReviewStatus = DeliveryIncidentReviewStatus.Justified,
            FinalClassification = DeliveryStayClassification.TrafficOrRoute,
            AdminNotes = "  Tráfico confirmado  ",
            DeliverymanExplanation = "  Había cierre vial  ",
        }, default);

        Assert.IsType<OkObjectResult>(action.Result);
        var saved = db.DeliveryTrackingIncidents.Single();
        Assert.Equal(DeliveryStayClassification.UnexpectedPlace, saved.StayClassification);
        Assert.Equal(DeliveryStayClassification.TrafficOrRoute, saved.FinalClassification);
        Assert.Equal(DeliveryIncidentReviewStatus.Justified, saved.ReviewStatus);
        Assert.Equal("Tráfico confirmado", saved.AdminNotes);
        Assert.Equal("Había cierre vial", saved.DeliverymanExplanation);
        Assert.Equal(21, saved.ReviewedByUserId);
        Assert.Equal(reviewedAt, saved.ReviewedAt);
    }

    [Fact]
    public async Task LocationDisabled_IsListedAsItsOwnPendingCaseAndDoesNotAcceptStayClassification()
    {
        await using var db = CreateDb();
        SeedNames(db);
        var incident = Incident(1, branchId: 7, deliverymanId: 11);
        incident.IncidentType = DeliveryTrackingIncidentType.LocationDisabled;
        incident.DeliveryStayId = null;
        incident.SourceDeviceEventId = 501;
        incident.StayClassification = null;
        incident.CenterLatitude = null;
        incident.CenterLongitude = null;
        incident.EvidenceComplete = false;
        db.DeliveryTrackingIncidents.Add(incident);
        db.DeliveryIncidentDeviceEventEvidence.Add(new DeliveryIncidentDeviceEventEvidence
        {
            IncidentId = 1,
            SourceDeviceEventId = 501,
            EventType = DeliveryDeviceEventType.GpsDisabled,
            GpsEnabled = false,
            RecordedAt = BaseTime,
            SyncedAt = BaseTime.AddSeconds(2),
        });
        await db.SaveChangesAsync();
        var controller = Controller(db, role: "admin", branchId: 7);

        var listAction = await controller.GetAll(cancellationToken: default);

        var ok = Assert.IsType<OkObjectResult>(listAction.Result);
        var response = Assert.IsType<ApiResponse<PagedResult<DeliveryTrackingIncidentListItemDto>>>(ok.Value);
        var item = Assert.Single(response.Data!.Items);
        Assert.Equal(DeliveryTrackingIncidentType.LocationDisabled, item.IncidentType);
        Assert.False(item.GpsEnabled);
        Assert.Equal(DeliveryIncidentReviewStatus.Pending, item.ReviewStatus);

        await controller.Review(1, new ReviewDeliveryTrackingIncidentRequest
        {
            ReviewStatus = DeliveryIncidentReviewStatus.NotJustified,
            FinalClassification = DeliveryStayClassification.UnexpectedPlace,
        }, default);

        Assert.Null(db.DeliveryTrackingIncidents.Single().FinalClassification);
    }

    [Fact]
    public async Task GetAll_FiltersByDeliverymanAndIncidentTypeBeforePaging()
    {
        await using var db = CreateDb();
        SeedNames(db);
        var stay = Incident(1, branchId: 7, deliverymanId: 11);
        var interruption = Incident(2, branchId: 7, deliverymanId: 11);
        interruption.IncidentType = DeliveryTrackingIncidentType.TrackingInterruption;
        interruption.DeliveryStayId = null;
        var otherDeliveryman = Incident(3, branchId: 7, deliverymanId: 12);
        otherDeliveryman.IncidentType = DeliveryTrackingIncidentType.TrackingInterruption;
        db.DeliveryTrackingIncidents.AddRange(stay, interruption, otherDeliveryman);
        await db.SaveChangesAsync();

        var action = await Controller(db, role: "admin", branchId: 7)
            .GetAll(deliverymanId: 11, incidentType: "tracking_interruption",
                page: 1, pageSize: 1, cancellationToken: default);

        var response = Assert.IsType<ApiResponse<PagedResult<DeliveryTrackingIncidentListItemDto>>>(
            Assert.IsType<OkObjectResult>(action.Result).Value);
        var item = Assert.Single(response.Data!.Items);
        Assert.Equal(2, item.Id);
        Assert.Equal(1, response.Data.TotalCount);
        Assert.Equal(DeliveryTrackingIncidentType.TrackingInterruption, item.IncidentType);
    }

    [Fact]
    public async Task GetFilterOptions_UsesBranchStatusAndDateAcrossAllCases()
    {
        await using var db = CreateDb();
        SeedNames(db);
        db.Users.Add(new User
        {
            Id = 13, BranchId = 7, Name = "Domiciliario Tres", Email = "d3@test.co",
            Phone = "4", PasswordHash = "x", Role = UserRole.Deliveryman
        });
        var stay = Incident(1, branchId: 7, deliverymanId: 11);
        var interruption = Incident(2, branchId: 7, deliverymanId: 13);
        interruption.IncidentType = DeliveryTrackingIncidentType.TrackingInterruption;
        var otherBranch = Incident(3, branchId: 8, deliverymanId: 12);
        otherBranch.IncidentType = DeliveryTrackingIncidentType.LocationDisabled;
        var reviewed = Incident(4, branchId: 7, deliverymanId: 11);
        reviewed.ReviewStatus = DeliveryIncidentReviewStatus.Justified;
        reviewed.IncidentType = DeliveryTrackingIncidentType.LocationDisabled;
        var older = Incident(5, branchId: 7, deliverymanId: 13);
        older.StartedAt = BaseTime.AddDays(-10);
        older.IncidentType = DeliveryTrackingIncidentType.Stay;
        db.DeliveryTrackingIncidents.AddRange(stay, interruption, otherBranch, reviewed, older);
        await db.SaveChangesAsync();

        var action = await Controller(db, role: "admin", branchId: 7).GetFilterOptions(
            branchId: 7, reviewStatus: "pending",
            from: BaseTime.AddMinutes(-1), to: BaseTime.AddMinutes(1),
            cancellationToken: default);

        var response = Assert.IsType<ApiResponse<DeliveryTrackingIncidentFilterOptionsDto>>(
            Assert.IsType<OkObjectResult>(action.Result).Value);
        Assert.Equal(new[] { 11, 13 }, response.Data!.Deliverymen.Select(x => x.Id).OrderBy(x => x));
        Assert.Equal(2, response.Data.TypesByDeliveryman.Count);
        Assert.Contains(response.Data.TypesByDeliveryman,
            x => x.DeliverymanId == 11 && x.IncidentType == DeliveryTrackingIncidentType.Stay);
        Assert.Contains(response.Data.TypesByDeliveryman,
            x => x.DeliverymanId == 13 && x.IncidentType == DeliveryTrackingIncidentType.TrackingInterruption);
    }

    [Theory]
    [InlineData(20, true)]
    [InlineData(450, true)]
    [InlineData(451, false)]
    [InlineData(2880, false)]
    public async Task GetById_CapsDurationToEvidenceAndExpiresStaleStay(int secondsSinceLastPoint, bool expectedActive)
    {
        await using var db = CreateDb();
        SeedNames(db);
        db.DeliveryTrackingIncidents.Add(Incident(1, branchId: 7, deliverymanId: 11));
        db.DeliveryWorkSessions.Add(new DeliveryWorkSession
        {
            Id = 30,
            DeliverymanId = 11,
            BranchId = 7,
            DeviceInstallationId = "device",
            DevicePlatform = "android",
            StartedAt = BaseTime,
            AutoCloseAt = BaseTime.AddHours(8),
            LastCommunicationAt = BaseTime.AddMinutes(12),
            Status = DeliveryWorkSessionStatus.Active,
        });
        db.DeliveryStays.Add(new DeliveryStay
        {
            Id = 101,
            DeliverymanId = 11,
            WorkSessionId = 30,
            FirstLocationId = 501,
            LastLocationId = 503,
            StartedAt = BaseTime,
            EndedAt = BaseTime.AddMinutes(12),
            DurationSeconds = 720,
            CenterLatitude = 4.609710m,
            CenterLongitude = -74.081750m,
            RadiusMeters = 20,
            AverageAccuracyMeters = 8,
            PointCount = 3,
        });
        db.DeliverymanLocations.Add(new DeliverymanLocation
        {
            Id = 503,
            DeliverymanId = 11,
            WorkSessionId = 30,
            Latitude = 4.609710m,
            Longitude = -74.081750m,
            RecordedAt = BaseTime.AddMinutes(12),
            SyncedAt = BaseTime.AddMinutes(12),
            TrackingMode = DeliveryTrackingMode.Light,
        });
        db.DeliveryIncidentLocationEvidence.AddRange(
            Evidence(1, 501, true, 0),
            Evidence(1, 502, true, 5),
            Evidence(1, 503, true, 12),
            Evidence(1, 504, false, 13));
        await db.SaveChangesAsync();

        var now = BaseTime.AddMinutes(12).AddSeconds(secondsSinceLastPoint);
        var action = await Controller(db, role: "admin", branchId: 7, now: now).GetById(1, default);
        var response = Assert.IsType<ApiResponse<DeliveryTrackingIncidentDetailDto>>(
            Assert.IsType<OkObjectResult>(action.Result).Value);

        Assert.Equal(expectedActive, response.Data!.IsActive);
        Assert.Equal(BaseTime.AddMinutes(12), response.Data.EndedAt);
        Assert.Equal(3, response.Data.PointCount);
        Assert.Equal(720, response.Data.DurationSeconds);
    }

    [Fact]
    public async Task Referral_IsPrivateExpiresExactlyOnceAndCanBeRevoked()
    {
        await using var db = CreateDb();
        SeedNames(db);
        db.DeliveryTrackingIncidents.Add(Incident(1, 7, 11));
        db.DeliveryWorkSessions.Add(new DeliveryWorkSession { Id = 30, DeliverymanId = 11, BranchId = 7,
            StartedAt = BaseTime.AddHours(-1), EndedAt = BaseTime.AddHours(1), AutoCloseAt = BaseTime.AddHours(1) });
        foreach (var seconds in new[] { -301, -300, 0, 720, 1020, 1021 })
            db.DeliverymanLocations.Add(new DeliverymanLocation { DeliverymanId = 11, WorkSessionId = 30,
                Latitude = 4m, Longitude = -74m, RecordedAt = BaseTime.AddSeconds(seconds) });
        await db.SaveChangesAsync();
        var decision = new ReviewDeliveryTrackingIncidentRequest { ReviewStatus = DeliveryIncidentReviewStatus.ReferredToDisciplinaryProcess };
        await Controller(db, "admin", 7).Review(1, decision, default);
        await Controller(db, "admin", 7, now: BaseTime.AddDays(6)).Review(1, decision, default);
        var row = Assert.Single(db.DeliveryCaseAccesses);
        Assert.Equal(BaseTime.AddHours(169), row.ExpiresAt);
        DeliveryCasesController As(int owner, DateTime now) => new(db, Mock.Of<ICurrentUser>(x => x.Id == owner && x.BranchId == 7),
            TestTenantContext.Default, new FakeClock(now), null!, new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider());
        Assert.IsType<NotFoundResult>(await As(12, BaseTime.AddDays(2)).Open(row.Id, default));
        var api = As(11, row.ExpiresAt.AddSeconds(-1));
        Assert.IsType<OkObjectResult>(await api.Summary(default));
        Assert.IsType<OkObjectResult>(await api.Inbox());
        var response = Assert.IsType<OkObjectResult>(await api.Open(row.Id, default));
        var json = System.Text.Json.JsonSerializer.SerializeToElement(response.Value);
        Assert.Equal(4, json.GetProperty("points").GetArrayLength());
        Assert.False(json.TryGetProperty("AdminNotes", out _));
        Assert.NotNull(row.ReadAt);
        Assert.IsType<NotFoundResult>(await As(11, row.ExpiresAt).Open(row.Id, default));
        await Controller(db, "admin", 7).Review(1, new() { ReviewStatus = DeliveryIncidentReviewStatus.Justified }, default);
        Assert.NotNull(row.RevokedAt);
        Assert.IsType<NotFoundResult>(await api.Open(row.Id, default));
    }

    [Fact]
    public async Task DeliveryCase_HotPathsMeasureSeparatelyAndKeepTheInboxLight()
    {
        await using var db = CreateDb();
        SeedNames(db);
        db.DeliveryWorkSessions.Add(new DeliveryWorkSession { Id = 30, DeliverymanId = 11, BranchId = 7,
            StartedAt = BaseTime.AddHours(-1), EndedAt = BaseTime.AddHours(1), AutoCloseAt = BaseTime.AddHours(1) });
        for (var i = 0; i < 25; i++)
        {
            var incident = Incident(i + 1, 7, 11);
            incident.ReviewStatus = DeliveryIncidentReviewStatus.ReferredToDisciplinaryProcess;
            db.DeliveryTrackingIncidents.Add(incident);
            db.DeliveryCaseAccesses.Add(new DeliveryCaseAccess { IncidentId = incident.Id, DeliverymanId = 11, BranchId = 7,
                ReferredAt = BaseTime.AddMinutes(i), ExpiresAt = BaseTime.AddDays(7), NextAttempt = BaseTime });
        }
        for (var i = -300; i <= 1020; i += 15)
            db.DeliverymanLocations.Add(new DeliverymanLocation { DeliverymanId = 11, WorkSessionId = 30,
                Latitude = 4m, Longitude = -74m, RecordedAt = BaseTime.AddSeconds(i) });
        await db.SaveChangesAsync();
        var id = db.DeliveryCaseAccesses.First().Id;
        var api = new DeliveryCasesController(db, Mock.Of<ICurrentUser>(x => x.Id == 11 && x.BranchId == 7),
            TestTenantContext.Default, new FakeClock(BaseTime.AddHours(2)), null!, null!);
        async Task Measure(string name, Func<Task<IActionResult>> query)
        {
            var result = Assert.IsType<OkObjectResult>(await query());
            var body = System.Text.Json.JsonSerializer.SerializeToElement(result.Value);
            if (name == "inbox")
            {
                Assert.Equal(20, body.GetProperty("items").GetArrayLength());
                Assert.True(body.GetProperty("hasMore").GetBoolean());
                Assert.DoesNotContain("Latitude", body.ToString());
            }
            if (name == "case") Assert.Equal(89, body.GetProperty("points").GetArrayLength());
            var samples = new List<double>();
            for (var i = 0; i < 30; i++)
            {
                db.ChangeTracker.Clear();
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var response = Assert.IsType<OkObjectResult>(await query());
                System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(response.Value);
                samples.Add(watch.Elapsed.TotalMilliseconds);
            }
            samples.Sort();
            output.WriteLine($"GPS {name} n=30 p50={samples[14]:F3}ms p95={samples[28]:F3}ms");
        }
        await Measure("summary", () => api.Summary(default));
        await Measure("inbox", () => api.Inbox());
        await Measure("case", () => api.Open(id, default));
    }

    [Fact]
    public async Task PrivateLink_RequiresRequestedOneUseCodeAndPreservesSettlement()
    {
        await using var db = CreateDb();
        SeedNames(db);
        db.Tenants.Add(new Tenant { Id = 1, Name = "Prueba", Slug = "prueba" });
        var owner = db.Users.Local.Single(x => x.Id == 11);
        owner.Phone = "3000000000";
        owner.DeliveryLoginBlockedAtUtc = BaseTime;
        db.WhatsAppBranchSettings.Add(new WhatsAppBranchSetting { BranchId = 7, PhoneNumberId = "sender",
            AccessToken = "fixture", IsVerified = true, IsActive = true });
        db.DeliveryTrackingIncidents.Add(Incident(1, 7, 11));
        db.DeliveryWorkSessions.Add(new DeliveryWorkSession { Id = 30, DeliverymanId = 11, BranchId = 7,
            StartedAt = BaseTime.AddHours(-1), EndedAt = BaseTime.AddHours(1), AutoCloseAt = BaseTime.AddHours(1) });
        await db.SaveChangesAsync();
        await Controller(db,"admin",7).Review(1,new() { ReviewStatus=DeliveryIncidentReviewStatus.ReferredToDisciplinaryProcess }, default);
        var row = Assert.Single(db.DeliveryCaseAccesses);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
        {
            ["DeliveryCases:LinkTemplate"] = "case_link",
            ["StaffMfa:Accounts:1:11"] = "+573000000000", ["StaffMfa:WhatsAppTemplate"] = "otp",
            ["StaffMfa:SenderBranchId"] = "7", ["StaffMfa:SenderNumberId"] = "sender",
            ["StaffMfa:SenderTokenSha256"] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("fixture"u8))
        }).Build();
        var cloud = new Mock<IWhatsAppCloudClient>();
        var otp = "";
        cloud.Setup(x => x.SendAuthenticationTemplateMessageAsync("sender","fixture","573000000000","otp","es_CO",
                It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback((string _, string _, string _, string _, string _, string value, CancellationToken _) => otp=value)
            .ReturnsAsync(new WhatsAppCloudSendResult(true,"test-message",null));
        cloud.Setup(x => x.SendPrivateLinkAsync("sender", "fixture", "573000000000", "case_link", "es_CO",
            row.Id.ToString("D"), It.IsAny<CancellationToken>())).ReturnsAsync(new WhatsAppCloudSendResult(true, "test-link", null));
        var messenger = new DeliveryCaseMessenger(db,config,cloud.Object);
        Assert.True((await messenger.SendAsync(row, null, default)).Success);
        var api = new DeliveryCasesController(db, Mock.Of<ICurrentUser>(), TestTenantContext.Default,
            new FakeClock(BaseTime.AddHours(2)), messenger,
            new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider());
        Assert.Empty(otp);
        Assert.IsType<NoContentResult>(await api.Code(new(row.Id,null), default));
        Assert.Equal(6,otp.Length);
        Assert.Equal(429, Assert.IsType<StatusCodeResult>(await api.Code(new(row.Id,null),default)).StatusCode);
        Assert.IsType<BadRequestResult>(await api.Verify(new(row.Id,"abcdef"),default));
        config["DeliveryCases:LinksEnabled"] = "false";
        Assert.IsType<NotFoundResult>(await api.Verify(new(row.Id,otp),default));
        config["DeliveryCases:LinksEnabled"] = "true";
        Assert.IsType<OkObjectResult>(await api.Verify(new(row.Id,otp),default));
        Assert.IsType<BadRequestResult>(await api.Verify(new(row.Id,otp),default));
        Assert.Null(owner.ActiveDeliverySessionId);
        Assert.Equal(BaseTime,owner.DeliveryLoginBlockedAtUtc);
        config["StaffMfa:Accounts:1:11"] = null;
        Assert.False(await messenger.ValidRecipientAsync(row, default));
        var self = new DeliveryCasesController(db, Mock.Of<ICurrentUser>(x=> x.Id == 11 && x.BranchId == 7 && x.TenantId == 1),
            TestTenantContext.Default, new FakeClock(BaseTime.AddHours(3)), messenger, new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider());
        row.State = "unverified";
        await db.SaveChangesAsync();
        Assert.IsType<NoContentResult>(await self.Contact(new(null), default));
        Assert.Equal(429, Assert.IsType<StatusCodeResult>(await self.Contact(new(null), default)).StatusCode);
        Assert.IsType<BadRequestResult>(await self.Contact(new("abcdef"), default));
        Assert.False(await messenger.ValidRecipientAsync(row,default));
        Assert.IsType<NoContentResult>(await self.Contact(new(otp), default));
        Assert.Equal("pending", row.State);
        Assert.True(await messenger.ValidRecipientAsync(row, default));
        Assert.IsType<ConflictResult>(await self.Contact(new(otp), default));
        var other = db.Users.Local.Single(x=>x.Id==12);
        other.Phone = owner.Phone;
        await db.SaveChangesAsync();
        Assert.False(await messenger.ValidRecipientAsync(row, default));
        Assert.IsType<ConflictResult>(await self.Contact(new(null), default));
        other.Phone = "3000000002";
        owner.Phone="3000000001";
        await db.SaveChangesAsync();
        Assert.IsType<NotFoundResult>(await api.Code(new(row.Id,null),default));
    }

    [Fact]
    public void Coverage_DoesNotJoinMissingMinutesAndRecoversAfterLateSamples()
    {
        var samples = Enumerable.Range(0, 21).Select(n => (BaseTime.AddSeconds(30 * n), (DeliveryTrackingMode?)DeliveryTrackingMode.ActiveDelivery)).ToArray();
        var partial = SenorArroz.Application.Common.Helpers.TrackingCoverage.Calculate(BaseTime, BaseTime.AddMinutes(10),
            samples.Where((_, i) => i <= 2 || i >= 10), 30, 300);
        Assert.Single(partial.Gaps);
        Assert.Equal(60, partial.Percent);
        Assert.Equal(100, SenorArroz.Application.Common.Helpers.TrackingCoverage.Calculate(BaseTime, BaseTime.AddMinutes(10), samples, 30, 300).Percent);
    }

    private static DeliveryTrackingIncident Incident(long id, int branchId, int deliverymanId) => new()
    {
        Id = id,
        BranchId = branchId,
        DeliverymanId = deliverymanId,
        WorkSessionId = 30,
        DeliveryStayId = id + 100,
        IncidentType = DeliveryTrackingIncidentType.Stay,
        StayClassification = DeliveryStayClassification.UnexpectedPlace,
        StartedAt = BaseTime,
        EndedAt = BaseTime.AddMinutes(12),
        DurationSeconds = 720,
        CenterLatitude = 4.609710m,
        CenterLongitude = -74.081750m,
        RadiusMeters = 20,
        AverageAccuracyMeters = 8,
        SourceUpdatedAt = BaseTime.AddMinutes(12),
        EvidenceCapturedAt = BaseTime.AddMinutes(13),
        EvidenceComplete = true,
        CreatedAt = BaseTime.AddMinutes(13),
        UpdatedAt = BaseTime.AddMinutes(13),
    };

    private static DeliveryIncidentLocationEvidence Evidence(long incidentId, long sourceId, bool core, int minute) => new()
    {
        IncidentId = incidentId,
        SourceLocationId = sourceId,
        IsCorePoint = core,
        Latitude = 4.609710m,
        Longitude = -74.081750m,
        RecordedAt = BaseTime.AddMinutes(minute),
    };

    private static void SeedNames(ApplicationDbContext db)
    {
        db.Branches.AddRange(
            new Branch { Id = 7, Name = "Centro", Address = "A", Phone1 = "1" },
            new Branch { Id = 8, Name = "Norte", Address = "B", Phone1 = "2" });
        db.Users.AddRange(
            new User { Id = 11, BranchId = 7, Name = "Domiciliario Uno", Email = "d1@test.co", Phone = "1", PasswordHash = "x", Role = UserRole.Deliveryman },
            new User { Id = 12, BranchId = 8, Name = "Domiciliario Dos", Email = "d2@test.co", Phone = "2", PasswordHash = "x", Role = UserRole.Deliveryman },
            new User { Id = 21, BranchId = 7, Name = "Administrador", Email = "a@test.co", Phone = "3", PasswordHash = "x", Role = UserRole.Admin });
    }

    private static DeliveryTrackingIncidentsController Controller(
        ApplicationDbContext db,
        string role,
        int branchId,
        int userId = 21,
        DateTime? now = null)
    {
        var current = new Mock<ICurrentUser>();
        current.SetupGet(x => x.Id).Returns(userId);
        current.SetupGet(x => x.Role).Returns(role);
        current.SetupGet(x => x.BranchId).Returns(branchId);
        current.SetupGet(x => x.IsAuthenticated).Returns(true);
        return new DeliveryTrackingIncidentsController(
            db,
            current.Object,
            new TestBranchContext(branchId),
            new FakeClock(now ?? BaseTime.AddHours(1)));
    }

    private static ApplicationDbContext CreateDb() => new(
        new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options,
        currentTenant: TestTenantContext.Default,
        tenantExecutionContext: TestTenantContext.Default);
}
