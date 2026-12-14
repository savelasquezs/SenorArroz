using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SenorArroz.Application.Common.Helpers;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Common.Services;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;
using SenorArroz.Infrastructure.Data;

namespace SenorArroz.Tests;

public class DeliveryTrackingAlertTests
{
    private static readonly DateTime BaseTime =
        new(2026, 7, 20, 18, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Process_PreservesGpsAlertAndAddsRecoveryDurationAndLocations()
    {
        await using var db = CreateDb();
        db.Branches.Add(new Branch
        {
            Id = 7,
            Name = "Centro",
            Address = "A",
            Phone1 = "1",
            DeliveryTrackingLightIntervalSeconds = 300,
            DeliveryTrackingActiveIntervalSeconds = 30,
        });
        db.DeliveryWorkSessions.Add(new DeliveryWorkSession
        {
            Id = 10,
            DeliverymanId = 1,
            BranchId = 7,
            DeviceInstallationId = "device",
            DevicePlatform = "android",
            StartedAt = BaseTime,
            AutoCloseAt = BaseTime.AddHours(8),
            LastCommunicationAt = BaseTime,
            Status = DeliveryWorkSessionStatus.Active,
        });
        db.DeliverymanLocations.Add(new DeliverymanLocation
        {
            Id = 100,
            DeliverymanId = 1,
            WorkSessionId = 10,
            Latitude = 4.6m,
            Longitude = -74.08m,
            TrackingMode = DeliveryTrackingMode.Light,
            RecordedAt = BaseTime,
        });
        db.DeliverymanLocations.Add(new DeliverymanLocation
        {
            Id = 101,
            DeliverymanId = 1,
            WorkSessionId = 10,
            Latitude = 4.61m,
            Longitude = -74.09m,
            TrackingMode = DeliveryTrackingMode.Light,
            RecordedAt = BaseTime.AddMinutes(2).AddSeconds(5),
        });
        db.DeliveryDeviceEvents.AddRange(
            DeviceEvent(201, DeliveryDeviceEventType.GpsDisabled, 1),
            DeviceEvent(202, DeliveryDeviceEventType.GpsEnabled, 2),
            DeviceEvent(203, DeliveryDeviceEventType.LocationPermissionRevoked, 3),
            DeviceEvent(204, DeliveryDeviceEventType.InternetRecovered, 4, "queued_location_count=4"),
            DeviceEvent(205, DeliveryDeviceEventType.AppStopped, 10, "detected_on_next_launch"));
        db.UserDeviceTokens.AddRange(
            new UserDeviceToken { Id = 1, UserId = 1, Token = "deliveryman-token" },
            new UserDeviceToken { Id = 2, UserId = 2, Token = "other-token" });
        db.DeliveryTrackingIncidents.Add(new DeliveryTrackingIncident
        {
            Id = 300,
            BranchId = 7,
            DeliverymanId = 1,
            WorkSessionId = 10,
            IncidentType = DeliveryTrackingIncidentType.Stay,
            StayClassification = DeliveryStayClassification.UnexpectedPlace,
            StartedAt = BaseTime.AddMinutes(4),
            EndedAt = BaseTime.AddMinutes(15),
            DurationSeconds = 660,
            CenterLatitude = 4.6m,
            CenterLongitude = -74.08m,
            RadiusMeters = 10,
            AverageAccuracyMeters = 8,
            SourceUpdatedAt = BaseTime.AddMinutes(15),
            EvidenceCapturedAt = BaseTime.AddMinutes(16),
            EvidenceComplete = true,
            UpdatedAt = BaseTime.AddMinutes(16),
        });
        await db.SaveChangesAsync();
        var clock = new FakeClock(BaseTime.AddMinutes(16));
        var fcm = new FakeFcmPushService();
        var service = CreateService(db, clock, fcm);

        await service.ProcessAsync();

        Assert.Equal(4, db.DeliveryTrackingAlerts.Count());
        var gpsAlert = db.DeliveryTrackingAlerts.Single(x => x.AlertType == DeliveryTrackingAlertType.GpsDisabled);
        Assert.Equal(DeliveryTrackingAlertStatus.Active, gpsAlert.Status);
        Assert.Equal(BaseTime.AddMinutes(2), gpsAlert.RecoveredAt);
        Assert.Equal(60, gpsAlert.DurationSeconds);
        Assert.Equal(4.6m, gpsAlert.StartLatitude);
        Assert.Equal(-74.08m, gpsAlert.StartLongitude);
        Assert.Equal(4.61m, gpsAlert.EndLatitude);
        Assert.Equal(-74.09m, gpsAlert.EndLongitude);
        Assert.Contains("1 min 0 s", gpsAlert.Message);
        var gpsReview = db.DeliveryTrackingIncidents.Single(
            x => x.IncidentType == DeliveryTrackingIncidentType.LocationDisabled
                && x.SourceDeviceEventId == 201);
        Assert.Equal(DeliveryIncidentReviewStatus.Pending, gpsReview.ReviewStatus);
        Assert.Equal(201, gpsReview.SourceDeviceEventId);
        Assert.Equal(BaseTime.AddMinutes(1), gpsReview.StartedAt);
        Assert.Equal(BaseTime.AddMinutes(2), gpsReview.EndedAt);
        Assert.Equal(60, gpsReview.DurationSeconds);
        Assert.True(gpsReview.EvidenceComplete);
        Assert.Equal(2, db.DeliveryIncidentLocationEvidence.Count(x => x.IncidentId == gpsReview.Id));
        Assert.Equal(2, db.DeliveryIncidentDeviceEventEvidence.Count(x => x.IncidentId == gpsReview.Id));
        Assert.Equal(DeliveryTrackingAlertStatus.Active,
            db.DeliveryTrackingAlerts.Single(x => x.AlertType == DeliveryTrackingAlertType.LocationPermissionRevoked).Status);
        var queued = db.DeliveryTrackingAlerts.Single(x => x.AlertType == DeliveryTrackingAlertType.OfflineLocationsQueued);
        Assert.Equal(DeliveryTrackingAlertSeverity.Informational, queued.Severity);
        Assert.Contains("4 ubicaciones", queued.Message);
        Assert.DoesNotContain(db.DeliveryTrackingAlerts,
            x => x.AlertType == DeliveryTrackingAlertType.UnexpectedStay);
        Assert.Contains("interrupción", db.DeliveryTrackingAlerts
            .Single(x => x.AlertType == DeliveryTrackingAlertType.NoCommunication).Message);
        var interruption = db.DeliveryTrackingIncidents.Single(
            x => x.IncidentType == DeliveryTrackingIncidentType.TrackingInterruption);
        Assert.Equal("stop_cause_not_determined", interruption.ClassificationReason);
        Assert.Equal(205, interruption.SourceDeviceEventId);
        Assert.Equal(3, fcm.Sends.Count);
        Assert.All(fcm.Sends, send => Assert.Equal(["deliveryman-token"], send.Tokens));
        Assert.All(fcm.Sends, send =>
        {
            Assert.Equal(DeliveryTrackingReviewPolicy.NotificationTitle, send.Title);
            Assert.Equal(DeliveryTrackingReviewPolicy.NotificationType, send.Data!["type"]);
            Assert.Equal("1", send.Data["deliverymanId"]);
            Assert.Equal(DeliveryTrackingReviewPolicy.NotificationChannelId, send.AndroidChannelId);
        });
        Assert.Contains(fcm.Sends, send => send.Data!["alertType"] == "gps_disabled");
        Assert.Contains(fcm.Sends, send => send.Data!["alertType"] == "location_permission_revoked");
        Assert.DoesNotContain(fcm.Sends, send => send.Data!["alertType"] == "unexpected_stay");
        Assert.Contains(fcm.Sends, send => send.Data!["alertType"] == "no_communication");
        Assert.Contains(fcm.Sends, send => send.Body.Contains("ubicación desactivada"));
        Assert.Equal(0, await service.ProcessAsync());
        Assert.Equal(3, fcm.Sends.Count);

        var incident = db.DeliveryTrackingIncidents.Single(
            x => x.IncidentType == DeliveryTrackingIncidentType.Stay);
        incident.ReviewStatus = DeliveryIncidentReviewStatus.Justified;
        db.DeliveryWorkSessions.Single().Close(BaseTime.AddMinutes(17), DeliveryWorkSessionEndReason.UserChange);
        await db.SaveChangesAsync();
        clock.UtcNow = BaseTime.AddMinutes(17);

        Assert.True(await service.ProcessAsync() >= 2);
        var completedStay = db.DeliveryTrackingAlerts.Single(x => x.AlertType == DeliveryTrackingAlertType.UnexpectedStay);
        Assert.Equal(DeliveryTrackingAlertStatus.Resolved, completedStay.Status);
        Assert.Equal(660, completedStay.DurationSeconds);
        Assert.Contains("al menos", completedStay.Message);
        var recoveredInterruption = db.DeliveryTrackingAlerts.Single(
            x => x.AlertType == DeliveryTrackingAlertType.NoCommunication);
        Assert.Equal(DeliveryTrackingAlertStatus.Resolved, recoveredInterruption.Status);
        // The first server receipt closes silence, not the next worker scan.
        Assert.Equal(BaseTime.AddMinutes(10).AddSeconds(2), recoveredInterruption.RecoveredAt);
        Assert.Equal(2, recoveredInterruption.DurationSeconds);
        Assert.NotNull(recoveredInterruption.IncidentId);
    }

    [Fact]
    public async Task Process_UsesActiveDeliveryIntervalAndFlagsSessionPastCutoff()
    {
        await using var db = CreateDb();
        db.Branches.Add(new Branch
        {
            Id = 7,
            Name = "Centro",
            Address = "A",
            Phone1 = "1",
            DeliveryTrackingLightIntervalSeconds = 300,
            DeliveryTrackingActiveIntervalSeconds = 30,
        });
        db.DeliveryWorkSessions.Add(new DeliveryWorkSession
        {
            Id = 10,
            DeliverymanId = 1,
            BranchId = 7,
            DeviceInstallationId = "device",
            DevicePlatform = "android",
            StartedAt = BaseTime,
            AutoCloseAt = BaseTime.AddSeconds(30),
            LastCommunicationAt = BaseTime,
            Status = DeliveryWorkSessionStatus.Active,
        });
        db.DeliverymanLocations.Add(new DeliverymanLocation
        {
            Id = 100,
            DeliverymanId = 1,
            WorkSessionId = 10,
            Latitude = 4.6m,
            Longitude = -74.08m,
            TrackingMode = DeliveryTrackingMode.ActiveDelivery,
            RecordedAt = BaseTime,
        });
        await db.SaveChangesAsync();
        var fcm = new FakeFcmPushService();
        var service = CreateService(db, new FakeClock(BaseTime.AddSeconds(181)), fcm);

        await service.ProcessAsync();

        var noCommunication = db.DeliveryTrackingAlerts.Single(
            x => x.AlertType == DeliveryTrackingAlertType.NoCommunication);
        Assert.Equal(BaseTime, noCommunication.OccurredAt);
        Assert.Equal(DeliveryTrackingAlertSeverity.Warning, noCommunication.Severity);
        Assert.Contains("30 segundos", noCommunication.Message);
        var pastCutoff = db.DeliveryTrackingAlerts.Single(
            x => x.AlertType == DeliveryTrackingAlertType.SessionPastAutoClose);
        Assert.Equal(DeliveryTrackingAlertSeverity.Critical, pastCutoff.Severity);
        Assert.Equal(BaseTime.AddSeconds(30), pastCutoff.OccurredAt);
        Assert.Empty(fcm.Sends);
    }

    [Fact]
    public async Task Process_DoesNotDuplicateNoCommunicationWhenGpsAlertIsActive()
    {
        await using var db = CreateDb();
        db.Branches.Add(new Branch
        {
            Id = 7,
            Name = "Centro",
            Address = "A",
            Phone1 = "1",
            DeliveryTrackingLightIntervalSeconds = 300,
            DeliveryTrackingActiveIntervalSeconds = 30,
        });
        db.DeliveryWorkSessions.Add(new DeliveryWorkSession
        {
            Id = 10,
            DeliverymanId = 1,
            BranchId = 7,
            DeviceInstallationId = "device",
            DevicePlatform = "android",
            StartedAt = BaseTime,
            AutoCloseAt = BaseTime.AddHours(8),
            LastCommunicationAt = BaseTime,
            Status = DeliveryWorkSessionStatus.Active,
        });
        db.DeliverymanLocations.Add(new DeliverymanLocation
        {
            Id = 100,
            DeliverymanId = 1,
            WorkSessionId = 10,
            Latitude = 4.6m,
            Longitude = -74.08m,
            TrackingMode = DeliveryTrackingMode.ActiveDelivery,
            RecordedAt = BaseTime,
        });
        db.DeliveryDeviceEvents.Add(DeviceEvent(201, DeliveryDeviceEventType.GpsDisabled, 1));
        db.UserDeviceTokens.Add(new UserDeviceToken { Id = 1, UserId = 1, Token = "deliveryman-token" });
        await db.SaveChangesAsync();
        var fcm = new FakeFcmPushService();

        await CreateService(db, new FakeClock(BaseTime.AddMinutes(3)), fcm).ProcessAsync();

        Assert.Single(db.DeliveryTrackingAlerts);
        Assert.Equal(DeliveryTrackingAlertType.GpsDisabled, db.DeliveryTrackingAlerts.Single().AlertType);
        Assert.Single(db.DeliveryTrackingIncidents);
        Assert.Single(fcm.Sends);
    }

    [Fact]
    public async Task Process_AutoResolvesShortGenericInterruptionWithoutReviewNotification()
    {
        await using var db = CreateDb();
        db.Branches.Add(new Branch
        {
            Id = 7,
            Name = "Centro",
            Address = "A",
            Phone1 = "1",
            DeliveryTrackingLightIntervalSeconds = 300,
            DeliveryTrackingActiveIntervalSeconds = 30,
        });
        db.DeliveryWorkSessions.Add(new DeliveryWorkSession
        {
            Id = 10,
            DeliverymanId = 1,
            BranchId = 7,
            DeviceInstallationId = "device",
            DevicePlatform = "android",
            StartedAt = BaseTime,
            AutoCloseAt = BaseTime.AddHours(8),
            LastCommunicationAt = BaseTime,
            Status = DeliveryWorkSessionStatus.Active,
        });
        db.DeliverymanLocations.Add(new DeliverymanLocation
        {
            Id = 100,
            DeliverymanId = 1,
            WorkSessionId = 10,
            Latitude = 4.6m,
            Longitude = -74.08m,
            TrackingMode = DeliveryTrackingMode.ActiveDelivery,
            RecordedAt = BaseTime,
        });
        await db.SaveChangesAsync();
        var clock = new FakeClock(BaseTime.AddMinutes(3));
        var fcm = new FakeFcmPushService();
        var service = CreateService(db, clock, fcm);

        await service.ProcessAsync();

        var alert = db.DeliveryTrackingAlerts.Single();
        Assert.Equal(DeliveryTrackingAlertSeverity.Warning, alert.Severity);
        Assert.Empty(fcm.Sends);
        Assert.Empty(db.DeliveryTrackingIncidents);

        db.DeliveryWorkSessions.Single().LastCommunicationAt = BaseTime.AddMinutes(5);
        await db.SaveChangesAsync();
        clock.UtcNow = BaseTime.AddMinutes(5);
        await service.ProcessAsync();

        Assert.Equal(DeliveryTrackingAlertStatus.Resolved, alert.Status);
        Assert.Equal("Comunicación recuperada automáticamente; historial conservado.", alert.ResolutionReason);
        Assert.Empty(db.DeliveryTrackingIncidents);
        Assert.Empty(fcm.Sends);
    }

    [Theory]
    [InlineData(DeliveryDeviceEventType.AppStopped)]
    [InlineData(DeliveryDeviceEventType.LocationServiceRestarted)]
    public async Task Process_AttachesLateServiceStopEvidenceWithoutDuplicatingReviewOrFcm(
        DeliveryDeviceEventType eventType)
    {
        await using var db = CreateDb();
        db.Branches.Add(new Branch
        {
            Id = 7,
            Name = "Centro",
            Address = "A",
            Phone1 = "1",
            DeliveryTrackingLightIntervalSeconds = 300,
            DeliveryTrackingActiveIntervalSeconds = 30,
        });
        db.DeliveryWorkSessions.Add(new DeliveryWorkSession
        {
            Id = 10,
            DeliverymanId = 1,
            BranchId = 7,
            DeviceInstallationId = "device",
            DevicePlatform = "android",
            StartedAt = BaseTime,
            AutoCloseAt = BaseTime.AddHours(8),
            LastCommunicationAt = BaseTime,
            Status = DeliveryWorkSessionStatus.Active,
        });
        db.DeliverymanLocations.Add(new DeliverymanLocation
        {
            Id = 100,
            DeliverymanId = 1,
            WorkSessionId = 10,
            Latitude = 4.6m,
            Longitude = -74.08m,
            TrackingMode = DeliveryTrackingMode.ActiveDelivery,
            RecordedAt = BaseTime,
        });
        db.UserDeviceTokens.Add(new UserDeviceToken { Id = 1, UserId = 1, Token = "deliveryman-token" });
        await db.SaveChangesAsync();
        var clock = new FakeClock(BaseTime.AddMinutes(10).AddSeconds(1));
        var fcm = new FakeFcmPushService();
        var service = CreateService(db, clock, fcm);

        await service.ProcessAsync();
        Assert.Single(fcm.Sends);

        db.DeliveryWorkSessions.Single().LastCommunicationAt = BaseTime.AddMinutes(11);
        db.DeliveryDeviceEvents.Add(DeviceEvent(201, DeliveryDeviceEventType.InternetRecovered, 11));
        await db.SaveChangesAsync();
        clock.UtcNow = BaseTime.AddMinutes(11);
        await service.ProcessAsync();
        Assert.Single(fcm.Sends);

        var stopped = DeviceEvent(202, eventType, 11, "detected_on_next_launch");
        stopped.RecordedAt = BaseTime.AddMinutes(11).AddSeconds(30);
        db.DeliveryDeviceEvents.Add(stopped);
        await db.SaveChangesAsync();
        clock.UtcNow = stopped.RecordedAt;
        await service.ProcessAsync();

        Assert.Single(db.DeliveryTrackingAlerts);
        Assert.Single(db.DeliveryTrackingIncidents);
        Assert.Single(fcm.Sends);
        Assert.Equal(DeliveryInterruptionCause.NotDetermined,
            db.DeliveryTrackingIncidents.Single().InterruptionCause);
        Assert.Equal(0, await service.ProcessAsync());
    }

    [Fact]
    public async Task Process_DeduplicatesRestartPairsAndKeepsDistinctIncidentSources()
    {
        await using var db = CreateDb();
        db.Branches.Add(new Branch
        {
            Id = 7,
            Name = "Centro",
            Address = "A",
            Phone1 = "1",
            DeliveryTrackingLightIntervalSeconds = 300,
            DeliveryTrackingActiveIntervalSeconds = 30,
        });
        db.DeliveryWorkSessions.Add(new DeliveryWorkSession
        {
            Id = 10,
            DeliverymanId = 1,
            BranchId = 7,
            DeviceInstallationId = "device",
            DevicePlatform = "android",
            StartedAt = BaseTime,
            AutoCloseAt = BaseTime.AddHours(8),
            LastCommunicationAt = BaseTime.AddMinutes(12),
            Status = DeliveryWorkSessionStatus.Active,
        });
        var firstStop = DeviceEvent(201, DeliveryDeviceEventType.AppStopped, 1);
        var firstRestart = DeviceEvent(202, DeliveryDeviceEventType.LocationServiceRestarted, 1);
        firstRestart.RecordedAt = firstRestart.RecordedAt.AddSeconds(10);
        var secondStop = DeviceEvent(203, DeliveryDeviceEventType.AppStopped, 10);
        var secondRestart = DeviceEvent(204, DeliveryDeviceEventType.LocationServiceRestarted, 10);
        secondRestart.RecordedAt = secondRestart.RecordedAt.AddSeconds(10);
        db.DeliveryDeviceEvents.AddRange(firstStop, firstRestart, secondStop, secondRestart);
        db.UserDeviceTokens.Add(new UserDeviceToken { Id = 1, UserId = 1, Token = "deliveryman-token" });
        await db.SaveChangesAsync();
        var fcm = new FakeFcmPushService();
        var service = CreateService(db, new FakeClock(BaseTime.AddMinutes(12)), fcm);

        await service.ProcessAsync();

        var alerts = db.DeliveryTrackingAlerts
            .Where(x => x.AlertType == DeliveryTrackingAlertType.NoCommunication)
            .OrderBy(x => x.OccurredAt)
            .ToList();
        Assert.Equal(2, alerts.Count);
        Assert.Equal([201L, 203L], alerts.Select(x => x.SourceDeviceEventId!.Value).ToArray());
        Assert.NotNull(alerts[0].IncidentId);
        Assert.NotNull(alerts[1].IncidentId);
        var incidents = db.DeliveryTrackingIncidents
            .Where(x => x.IncidentType == DeliveryTrackingIncidentType.TrackingInterruption)
            .OrderBy(x => x.StartedAt)
            .ToList();
        Assert.Equal(2, incidents.Count);
        Assert.Equal(new long?[] { 201L, 203L }, incidents.Select(x => x.SourceDeviceEventId));
        Assert.All(alerts, x => Assert.Equal(DeliveryTrackingAlertStatus.Resolved, x.Status));
        Assert.Empty(fcm.Sends);
        Assert.Equal(0, await service.ProcessAsync());
    }

    [Fact]
    public async Task Process_ResolvesBriefDirectInterruptionWhenSessionAlreadyEnded()
    {
        await using var db = CreateDb();
        db.Branches.Add(new Branch { Id = 7, Name = "Centro", Address = "A", Phone1 = "1" });
        db.DeliveryWorkSessions.Add(new DeliveryWorkSession
        {
            Id = 10,
            DeliverymanId = 1,
            BranchId = 7,
            DeviceInstallationId = "device",
            DevicePlatform = "android",
            StartedAt = BaseTime,
            EndedAt = BaseTime.AddMinutes(2),
            AutoCloseAt = BaseTime.AddHours(8),
            LastCommunicationAt = BaseTime.AddMinutes(2),
            Status = DeliveryWorkSessionStatus.Closed,
        });
        db.DeliveryDeviceEvents.Add(DeviceEvent(201, DeliveryDeviceEventType.AppStopped, 1));
        await db.SaveChangesAsync();

        await CreateService(db, new FakeClock(BaseTime.AddMinutes(2))).ProcessAsync();

        var alert = Assert.Single(db.DeliveryTrackingAlerts);
        Assert.Equal(DeliveryTrackingAlertStatus.Resolved, alert.Status);
        Assert.Equal(DeliveryTrackingAlertSeverity.Warning, alert.Severity);
        Assert.Single(db.DeliveryTrackingIncidents);
        Assert.Equal(DeliveryInterruptionCertainty.NotDetermined, db.DeliveryTrackingIncidents.Single().InterruptionCertainty);
    }

    [Theory]
    [InlineData(0, 0, false)]
    [InlineData(1, 0, false)]
    [InlineData(3, 0, false)]
    [InlineData(15, 60, false)]
    [InlineData(10, 600, true)]
    [InlineData(14, 419, false)]
    public async Task Process_EscalatesOfflineEvidenceByCountOrDuration(
        int count,
        int durationSeconds,
        bool expectedReview)
    {
        await using var db = CreateDb();
        var recoveredAt = BaseTime.AddMinutes(12);
        db.Branches.Add(new Branch { Id = 7, Name = "Centro", Address = "A", Phone1 = "1" });
        db.DeliveryWorkSessions.Add(new DeliveryWorkSession
        {
            Id = 10,
            DeliverymanId = 1,
            BranchId = 7,
            DeviceInstallationId = "device",
            DevicePlatform = "android",
            StartedAt = BaseTime,
            AutoCloseAt = BaseTime.AddHours(8),
            LastCommunicationAt = recoveredAt,
            Status = DeliveryWorkSessionStatus.Active,
        });
        db.DeliveryDeviceEvents.Add(new DeliveryDeviceEvent
        {
            Id = 201,
            DeliverymanId = 1,
            WorkSessionId = 10,
            EventType = DeliveryDeviceEventType.InternetRecovered,
            InternetAvailable = true,
            OfflineLocationCount = Math.Max(1, count),
            OfflineStartedAt = recoveredAt.AddSeconds(-durationSeconds),
            OfflineEndedAt = recoveredAt,
            Details = $"queued_location_count={Math.Max(1, count)}",
            RecordedAt = recoveredAt,
            SyncedAt = recoveredAt,
        });
        var offlineStartedAt = recoveredAt.AddSeconds(-durationSeconds);
        for (var index = 0; index < count; index++)
        {
            var progress = count == 1 ? 0d : index / (double)(count - 1);
            db.DeliverymanLocations.Add(new DeliverymanLocation
            {
                Id = 1000 + index,
                DeliverymanId = 1,
                WorkSessionId = 10,
                Latitude = 4.6m,
                Longitude = -74.08m,
                InternetAvailable = false,
                GpsEnabled = true,
                TrackingMode = DeliveryTrackingMode.Offline,
                RecordedAt = offlineStartedAt.AddSeconds(durationSeconds * progress),
                SyncedAt = recoveredAt,
            });
        }
        // Rows outside any one of the evidence predicates must not affect the aggregate.
        var excluded = new[]
        {
            (Session: 10, Internet: (bool?)true, Recorded: recoveredAt, Synced: recoveredAt),
            (Session: 10, Internet: (bool?)null, Recorded: recoveredAt, Synced: recoveredAt),
            (Session: 11, Internet: (bool?)false, Recorded: recoveredAt, Synced: recoveredAt),
            (Session: 10, Internet: (bool?)false, Recorded: recoveredAt, Synced: recoveredAt.AddMinutes(-30).AddSeconds(-1)),
            (Session: 10, Internet: (bool?)false, Recorded: recoveredAt, Synced: recoveredAt.AddMinutes(1).AddSeconds(1)),
            (Session: 10, Internet: (bool?)false, Recorded: recoveredAt.AddSeconds(1), Synced: recoveredAt),
        };
        for (var i = 0; i < excluded.Length; i++)
        {
            var row = excluded[i];
            db.DeliverymanLocations.Add(new DeliverymanLocation
            {
                Id = 2000 + i, DeliverymanId = 1, WorkSessionId = row.Session,
                Latitude = 4.6m, Longitude = -74.08m, InternetAvailable = row.Internet,
                GpsEnabled = true, TrackingMode = DeliveryTrackingMode.Offline,
                RecordedAt = row.Recorded, SyncedAt = row.Synced,
            });
        }
        db.UserDeviceTokens.Add(new UserDeviceToken { Id = 1, UserId = 1, Token = "deliveryman-token" });
        await db.SaveChangesAsync();
        var fcm = new FakeFcmPushService();

        await CreateService(db, new FakeClock(recoveredAt), fcm).ProcessAsync();

        var source = db.DeliveryDeviceEvents.Single(x => x.Id == 201);
        Assert.Equal(count, source.OfflineLocationCount);
        Assert.Equal(count == 0 ? (DateTime?)null : offlineStartedAt, source.OfflineStartedAt);
        Assert.Equal(count == 0 ? (DateTime?)null : recoveredAt, source.OfflineEndedAt);
        if (count == 0)
        {
            Assert.Empty(db.DeliveryTrackingAlerts);
            Assert.Empty(fcm.Sends);
            return;
        }

        var alert = db.DeliveryTrackingAlerts.Single();
        Assert.Equal(expectedReview ? DeliveryTrackingAlertType.NoCommunication : DeliveryTrackingAlertType.OfflineLocationsQueued, alert.AlertType);
        Assert.Equal(DeliveryTrackingAlertStatus.Resolved, alert.Status);
        Assert.Equal(expectedReview, db.DeliveryTrackingIncidents.Any());
        Assert.Empty(fcm.Sends);
    }

    [Fact]
    public async Task Process_AddsPendingReviewStayToAlertsConsumedByDailyAudit()
    {
        await using var db = CreateDb();
        db.DeliveryWorkSessions.Add(new DeliveryWorkSession
        {
            Id = 10, BranchId = 7, DeliverymanId = 1, DeviceInstallationId = "device",
            DevicePlatform = "android", StartedAt = BaseTime,
            AutoCloseAt = BaseTime.AddHours(8), EndedAt = BaseTime.AddMinutes(15),
            LastCommunicationAt = BaseTime.AddMinutes(15), Status = DeliveryWorkSessionStatus.Closed,
        });
        var pending = PendingReviewStay(300);
        var reviewed = PendingReviewStay(301);
        reviewed.ReviewStatus = DeliveryIncidentReviewStatus.Justified;
        reviewed.ReviewedByUserId = 21;
        reviewed.ReviewedAt = BaseTime.AddMinutes(14);
        db.DeliveryTrackingIncidents.AddRange(pending, reviewed);
        db.UserDeviceTokens.Add(new UserDeviceToken
        {
            Id = 1,
            UserId = 1,
            Token = "deliveryman-token",
        });
        await db.SaveChangesAsync();
        var fcm = new FakeFcmPushService();
        var service = CreateService(db, new FakeClock(BaseTime.AddMinutes(15)), fcm);

        Assert.Equal(2, await service.ProcessAsync());

        var alert = db.DeliveryTrackingAlerts.Single(x => x.IncidentId == pending.Id);
        Assert.Equal(DeliveryTrackingAlertType.UnexpectedStay, alert.AlertType);
        Assert.Equal(DeliveryTrackingAlertSeverity.RequiresReview, alert.Severity);
        Assert.Equal(DeliveryTrackingAlertStatus.Active, alert.Status);
        Assert.Equal("Permanencia pendiente de revisión", alert.Title);
        Assert.Contains("requiere revisión administrativa", alert.Message);
        Assert.Equal(720, alert.DurationSeconds);
        Assert.Equal(4.6m, alert.StartLatitude);
        Assert.Equal(-74.08m, alert.StartLongitude);

        var reviewedAlert = db.DeliveryTrackingAlerts.Single(x => x.IncidentId == reviewed.Id);
        Assert.Equal(DeliveryTrackingAlertStatus.Resolved, reviewedAlert.Status);
        Assert.Equal(reviewed.ReviewedAt, reviewedAlert.ResolvedAt);
        Assert.Equal(reviewed.ReviewedByUserId, reviewedAlert.ResolvedByUserId);
        Assert.Empty(fcm.Sends);
        Assert.Equal(0, await service.ProcessAsync());
        Assert.Empty(fcm.Sends);
    }

    [Fact]
    public async Task Process_PersistsCompletedStayWithoutSendingFcm()
    {
        await using var db = CreateDb();
        db.DeliveryWorkSessions.Add(new DeliveryWorkSession
        {
            Id = 10, BranchId = 7, DeliverymanId = 1, DeviceInstallationId = "device",
            DevicePlatform = "android", StartedAt = BaseTime,
            AutoCloseAt = BaseTime.AddHours(8), EndedAt = BaseTime.AddMinutes(15),
            LastCommunicationAt = BaseTime.AddMinutes(15), Status = DeliveryWorkSessionStatus.Closed,
        });
        db.DeliveryTrackingIncidents.Add(PendingReviewStay(300));
        db.UserDeviceTokens.Add(new UserDeviceToken
        {
            Id = 1,
            UserId = 1,
            Token = "deliveryman-token",
        });
        await db.SaveChangesAsync();
        var fcm = new FakeFcmPushService { Exception = new InvalidOperationException("FCM unavailable") };
        var service = CreateService(db, new FakeClock(BaseTime.AddMinutes(15)), fcm);

        await service.ProcessAsync();

        Assert.Equal(DeliveryTrackingAlertStatus.Active, db.DeliveryTrackingAlerts.Single().Status);
        Assert.Empty(fcm.Sends);
    }

    private static DeliveryDeviceEvent DeviceEvent(
        long id,
        DeliveryDeviceEventType type,
        int minute,
        string? details = null) => new()
    {
        Id = id,
        DeliverymanId = 1,
        WorkSessionId = 10,
        EventType = type,
        Details = details ?? (type switch
        {
            DeliveryDeviceEventType.GpsDisabled => "evidence_version=2;source=android_state;location_enabled=false;observed_seconds=60;episode=gps",
            DeliveryDeviceEventType.GpsEnabled => "evidence_version=2;source=android_state;location_enabled=true;episode=gps",
            DeliveryDeviceEventType.LocationPermissionRevoked => "evidence_version=2;source=android_state;permission_usable=false;episode=permission",
            DeliveryDeviceEventType.LocationPermissionRecovered => "evidence_version=2;source=android_state;permission_usable=true;episode=permission",
            _ => null,
        }),
        GpsEnabled = type == DeliveryDeviceEventType.GpsDisabled ? false : null,
        LocationPermissionGranted = type == DeliveryDeviceEventType.LocationPermissionRevoked ? false : null,
        RecordedAt = BaseTime.AddMinutes(minute),
        SyncedAt = BaseTime.AddMinutes(minute).AddSeconds(2),
    };

    private static DeliveryTrackingIncident PendingReviewStay(long id) => new()
    {
        Id = id,
        BranchId = 7,
        DeliverymanId = 1,
        WorkSessionId = 10,
        IncidentType = DeliveryTrackingIncidentType.Stay,
        StayClassification = DeliveryStayClassification.PendingReview,
        StartedAt = BaseTime,
        EndedAt = BaseTime.AddMinutes(12),
        DurationSeconds = 720,
        CenterLatitude = 4.6m,
        CenterLongitude = -74.08m,
        RadiusMeters = 10,
        AverageAccuracyMeters = 8,
        SourceUpdatedAt = BaseTime.AddMinutes(12),
        EvidenceCapturedAt = BaseTime.AddMinutes(13),
        EvidenceComplete = true,
        UpdatedAt = BaseTime.AddMinutes(13),
    };

    private static ApplicationDbContext CreateDb() => new(
        new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options,
        currentTenant: TestTenantContext.Default,
        tenantExecutionContext: TestTenantContext.Default);

    private static DeliveryTrackingAlertService CreateService(
        ApplicationDbContext db,
        FakeClock clock,
        IFcmPushService? fcm = null) => new(
            db,
            clock,
            fcm ?? new FakeFcmPushService(),
            NullLogger<DeliveryTrackingAlertService>.Instance);

    private sealed class FakeFcmPushService : IFcmPushService
    {
        public List<PushSend> Sends { get; } = [];
        public Exception? Exception { get; init; }

        public Task SendToTokensAsync(
            IReadOnlyList<string> tokens,
            string title,
            string body,
            Dictionary<string, string>? data = null,
            CancellationToken cancellationToken = default,
            string? correlationId = null,
            string androidChannelId = "delivery_orders")
        {
            Sends.Add(new PushSend(tokens, title, body, data, androidChannelId));
            return Exception is null ? Task.CompletedTask : Task.FromException(Exception);
        }
    }

    private sealed record PushSend(
        IReadOnlyList<string> Tokens,
        string Title,
        string Body,
        Dictionary<string, string>? Data,
        string AndroidChannelId);
}
