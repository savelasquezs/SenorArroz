using System.Text.Json;
using MediatR;
using Microsoft.EntityFrameworkCore;
using SenorArroz.Application.Common.Helpers;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Features.Auth.Commands;
using SenorArroz.Infrastructure.Data;

namespace SenorArroz.API.Services;

public sealed class WhatsAppDailyReservations(ApplicationDbContext db, ITenantExecutionContext execution,
    IIntegrationSecretProtector protector, IClock clock, ILogger<WhatsAppDailyReservations> logger)
    : INotificationHandler<PosLoginSucceeded>
{
    internal const string Batch = "daily-reservations";
    internal const string Send = "daily-reservation-send";
    internal static string BatchKey(int branchId, DateOnly date) => $"reservations:{branchId}:{date:yyyy-MM-dd}";

    public async Task Handle(PosLoginSucceeded login, CancellationToken ct)
    {
        if (!db.Database.IsNpgsql()) return;
        try
        {
            using var scope = execution.BeginTenantScope(login.TenantId);
            var now = clock.UtcNow;
            var date = ColombiaTimeHelper.GetTodayDateOnlyColombiaFromUtc(now);
            var key = BatchKey(login.BranchId, date);
            var command = new WhatsAppManualWorkQueue.Command(login.UserId, login.BranchId, login.BranchId,
                Batch, null, JsonSerializer.SerializeToElement(new { date }), "https", "localhost", "", null);
            var payload = protector.Protect(JsonSerializer.Serialize(command, JsonSerializerOptions.Web));
            var metadata = JsonSerializer.Serialize(new { operation = Batch });
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            var added = await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO whatsapp_webhook_event
                    (tenant_id, event_type, raw_payload, processed, processing_state, deduplication_key,
                     partition_key, protected_payload, requested_by_user_id, next_attempt_at, created_at, updated_at)
                VALUES ({login.TenantId}, 'manual_operation', {metadata}::jsonb,
                    false, 'pending', {key}, {key}, {payload}, {login.UserId}, {now}, {now}, {now})
                ON CONFLICT (tenant_id, deduplication_key) WHERE deduplication_key IS NOT NULL DO NOTHING
                """, timeout.Token);
            if (added == 1) await WhatsAppDatabaseSignal.NotifyAsync(db.Database, logger, timeout.Token);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "No se pudo programar la confirmación de reservas del día. Tenant={Tenant} Branch={Branch}",
                login.TenantId, login.BranchId);
        }
    }
}
