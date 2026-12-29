using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Options;
using SenorArroz.Infrastructure.Data;
using SenorArroz.Domain.Enums;

namespace SenorArroz.API.Services;

public sealed class WhatsAppProcessingMaintenance(IServiceScopeFactory scopes,
    IOptions<WhatsAppProcessingOptions> options, ILogger<WhatsAppProcessingMaintenance> logger) : BackgroundService
{
    private readonly Meter _meter = new("SenorArroz.WhatsApp.Queue");
    private QueueSnapshot _snapshot = new(0, 0, 0, 0, 0, 0);

    public sealed record QueueSnapshot(long Pending, long Processing, long Review, long Retrying,
        double OldestPendingSeconds, long RealtimeEvents);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        _meter.CreateObservableGauge("whatsapp.queue.pending", () => Volatile.Read(ref _snapshot).Pending);
        _meter.CreateObservableGauge("whatsapp.queue.processing", () => Volatile.Read(ref _snapshot).Processing);
        _meter.CreateObservableGauge("whatsapp.queue.review", () => Volatile.Read(ref _snapshot).Review);
        _meter.CreateObservableGauge("whatsapp.queue.retrying", () => Volatile.Read(ref _snapshot).Retrying);
        _meter.CreateObservableGauge("whatsapp.queue.oldest_pending", () => Volatile.Read(ref _snapshot).OldestPendingSeconds, "s");
        _meter.CreateObservableGauge("whatsapp.realtime.retained", () => Volatile.Read(ref _snapshot).RealtimeEvents);
        string? previousAlerts = null;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.Value.MetricsIntervalSeconds));
        do
        {
            try
            {
                using var scope = scopes.CreateScope();
                using var system = scope.ServiceProvider.GetRequiredService<ITenantExecutionContext>().BeginSystemScope();
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var clock = scope.ServiceProvider.GetRequiredService<IClock>();
                var snapshot = await ReadAsync(db, clock.UtcNow, ct);
                Volatile.Write(ref _snapshot, snapshot);
                logger.LogInformation("WhatsApp queue pending={Pending} processing={Processing} review={Review} retrying={Retrying} oldestSeconds={OldestSeconds} realtime={Realtime}",
                    snapshot.Pending, snapshot.Processing, snapshot.Review, snapshot.Retrying,
                    Math.Round(snapshot.OldestPendingSeconds, 1), snapshot.RealtimeEvents);
                if (!options.Value.External)
                {
                    var repaired = await ReconcileEchoesAsync(db, clock.UtcNow.AddMinutes(-10), ct);
                    if (repaired > 0) logger.LogInformation("WhatsApp early receipts applied Count={Count}", repaired);
                }
                var alerts = await DelaysAsync(db, clock.UtcNow, ct);
                if (alerts != previousAlerts && (alerts.Length > 0 || previousAlerts != null))
                    logger.LogInformation("WhatsApp follow-up Tenant/Category/Id={Alerts}", alerts.Length > 0 ? alerts : "clear");
                previousAlerts = alerts;
                await PruneAsync(db, clock.UtcNow, options.Value, ct,
                    manualOnly: !options.Value.External);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogWarning("WhatsApp queue maintenance failed. Category={Category}", ex.GetType().Name); }
        } while (await timer.WaitForNextTickAsync(ct));
    }

    public static async Task<QueueSnapshot> ReadAsync(ApplicationDbContext db, DateTime now, CancellationToken ct)
    {
        var counts = await db.WhatsAppWebhookEvents.AsNoTracking()
            .Where(x => x.ProcessingState == "pending" || x.ProcessingState == "processing" || x.ProcessingState == "review")
            .GroupBy(x => 1).Select(g => new
            {
                Pending = g.LongCount(x => x.ProcessingState == "pending"),
                Processing = g.LongCount(x => x.ProcessingState == "processing"),
                Review = g.LongCount(x => x.ProcessingState == "review"),
                Retrying = g.LongCount(x => x.ProcessingState == "pending" && x.ProcessingAttempts > 0),
                Oldest = g.Where(x => x.ProcessingState == "pending").Min(x => (DateTime?)x.CreatedAt)
            }).SingleOrDefaultAsync(ct);
        return new(counts?.Pending ?? 0, counts?.Processing ?? 0, counts?.Review ?? 0, counts?.Retrying ?? 0,
            counts?.Oldest is DateTime oldest ? Math.Max(0, (now - oldest).TotalSeconds) : 0,
            await db.WhatsAppRealtimeEvents.LongCountAsync(ct));
    }

    public static async Task<string> DelaysAsync(ApplicationDbContext db, DateTime now, CancellationToken ct)
    {
        var start = now.AddDays(-1);
        var unassigned = now.AddMinutes(-1);
        var pending = now.AddMinutes(-5);
        var chats = db.WhatsAppConversations.Where(x => x.NeedsHumanResponse && !x.IsSupplier
            && x.AssignedUserId == null && x.AttentionMode != WhatsAppAttentionMode.Closed
            && x.AttentionMode != WhatsAppAttentionMode.Ai && x.Status != WhatsAppConversationStatus.Archived
            && x.LastCustomerMessageAt >= start && x.LastCustomerMessageAt <= unassigned)
            .Select(x => new { x.TenantId, Category = "unassigned", x.Id });
        var messages = db.WhatsAppMessages.Where(x => x.Timestamp >= start && x.Timestamp <= pending
            && x.Direction == WhatsAppMessageDirection.Outbound && x.Status == WhatsAppMessageStatus.Sent
            && !x.IsHistorical && x.HiddenAt == null)
            .Select(x => new { x.TenantId, Category = "unconfirmed", x.Id });
        var work = db.WhatsAppWebhookEvents.Where(x => x.ProcessingState == "review"
            || ((x.ProcessingState == "pending" || x.ProcessingState == "processing") && x.CreatedAt <= pending))
            .Select(x => new { x.TenantId, Category = "operation", x.Id });
        var rows = await chats.Concat(messages).Concat(work).OrderBy(x => x.TenantId).ThenBy(x => x.Category)
            .ThenByDescending(x => x.Id).Take(50).ToListAsync(ct);
        return string.Join(",", rows.Select(x => $"{x.TenantId}/{x.Category}/{x.Id}"));
    }

    public static Task<int> ReconcileEchoesAsync(ApplicationDbContext db, DateTime since, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH receipts AS (
                SELECT e.tenant_id, s.id AS line_id, r->>'id' AS mid,
                    CASE WHEN bool_or(r->>'status' = 'read') THEN 'read' ELSE 'delivered' END AS state
                FROM whatsapp_webhook_event e
                CROSS JOIN LATERAL jsonb_array_elements(e.raw_payload->'entry') a
                CROSS JOIN LATERAL jsonb_array_elements(a->'changes') c
                CROSS JOIN LATERAL jsonb_array_elements(c->'value'->'statuses') r
                JOIN whatsapp_branch_setting s ON s.tenant_id = e.tenant_id AND s.coexistence_enabled
                    AND s.phone_number_id = c->'value'->'metadata'->>'phone_number_id'
                WHERE e.created_at >= {since} AND e.event_type = 'webhook' AND NOT e.processed
                    AND r->>'status' IN ('delivered', 'read')
                GROUP BY e.tenant_id, s.id, r->>'id')
            UPDATE whatsapp_message m SET status = r.state
            FROM receipts r JOIN whatsapp_conversation c ON c.tenant_id = r.tenant_id AND c.branch_line_id = r.line_id
            WHERE m.tenant_id = r.tenant_id AND m.conversation_id = c.id AND m.whatsapp_message_id = r.mid
                AND m.source = 'businessApp' AND m.direction = 'outbound'
                AND (m.status = 'sent' OR (m.status = 'delivered' AND r.state = 'read'))
            """, ct);

    public static async Task PruneAsync(ApplicationDbContext db, DateTime now, WhatsAppProcessingOptions options,
        CancellationToken ct, bool manualOnly = false)
    {
        var realtimeBefore = now.AddDays(-options.RealtimeRetentionDays);
        var payloadBefore = now.AddDays(-options.PayloadRetentionDays);
        const string empty = "{}";
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH expired AS (
                SELECT id FROM whatsapp_realtime_event WHERE created_at < {realtimeBefore}
                ORDER BY created_at, id FOR UPDATE SKIP LOCKED LIMIT {options.CleanupBatchSize})
            DELETE FROM whatsapp_realtime_event e USING expired WHERE e.id = expired.id
            """, ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH expired AS (
                SELECT id FROM whatsapp_webhook_event
                WHERE processing_state IN ('completed', 'review') AND event_type <> 'attention_action' AND updated_at < {payloadBefore}
                    AND (NOT {manualOnly} OR event_type = 'manual_operation' OR processing_error = 'inbound_concurrency')
                    AND (raw_payload <> {empty}::jsonb OR protected_payload IS NOT NULL OR protected_result IS NOT NULL)
                ORDER BY updated_at, id FOR UPDATE SKIP LOCKED LIMIT {options.CleanupBatchSize})
            UPDATE whatsapp_webhook_event e SET raw_payload = {empty}::jsonb, protected_payload = NULL, protected_result = NULL
            FROM expired WHERE e.id = expired.id
            """, ct);
    }

    public override void Dispose()
    {
        _meter.Dispose();
        base.Dispose();
    }
}
