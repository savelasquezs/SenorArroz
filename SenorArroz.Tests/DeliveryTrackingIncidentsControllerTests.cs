using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Moq;
using SenorArroz.API.Controllers;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;
using SenorArroz.Infrastructure.Data;
using SenorArroz.Shared.Models;

namespace SenorArroz.Tests;

public class DeliveryTrackingIncidentsControllerTests
{
    private static readonly DateTime BaseTime =
        new(2026, 7, 20, 18, 0, 0, DateTimeKind.Utc);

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
