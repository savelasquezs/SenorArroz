using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SenorArroz.Application.Common.Helpers;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Infrastructure.Data;
using SenorArroz.Infrastructure.Helpers;
using SenorArroz.Infrastructure.Services;

namespace SenorArroz.Infrastructure.Integrations;

public sealed class GoogleContactsWorker(IServiceScopeFactory scopes, IClock clock,
    IOptions<GoogleContactsOptions> options, ILogger<GoogleContactsWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var config = options.Value;
        DateOnly? completed = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            var now = ColombiaTimeHelper.GetNowInColombiaFromUtc(clock.UtcNow);
            var day = DateOnly.FromDateTime(now);
            if (day != completed && (config.DryRun || now.Hour >= 3))
            {
                try
                {
                    await TenantWorkerRunner.RunForEachActiveTenantAsync(scopes, async (services, id) =>
                    {
                        if (id != config.TenantId) return;
                        await services.GetRequiredService<GoogleContactsExport>().RunAsync(day, stoppingToken);
                        completed = day;
                    }, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    logger.LogError("Contactos Google tenant {Tenant}: {Type}, HTTP {Status}. Se reintentará en 15 minutos.",
                        config.TenantId, ex.GetType().Name, (ex as HttpRequestException)?.StatusCode);
                    await Task.Delay(TimeSpan.FromMinutes(15), stoppingToken);
                    continue;
                }
            }
            await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
        }
    }
}

public sealed class GoogleContactsExport(ApplicationDbContext db, ICurrentTenant tenant, GoogleContactsClient google,
    IOptions<GoogleContactsOptions> options, ILogger<GoogleContactsExport> logger)
{
    private sealed record Candidate(int Id, string Name, string[] Phones, string? Neighborhood, string? State);

    public async Task RunAsync(DateOnly day, CancellationToken ct)
    {
        var config = options.Value;
        var id = config.TenantId;
        if (!config.Enabled || id <= 0 || !tenant.HasTenant || tenant.TenantId != id || db.IsTenantSystemScope ||
            config.DailyLimit is < 1 or > 1000 ||
            new[] { config.Account, config.ClientId, config.ClientSecret, config.RefreshToken }.Any(string.IsNullOrWhiteSpace))
            throw new InvalidOperationException("Configuración de contactos incompleta o inválida.");

        var dry = config.DryRun;
        var sql = db.Database;
        await using var lease = await PostgreSqlSessionLock.AcquireAsync(sql, 239241, $"google-contacts:{id}", ct);
        if (await sql.SqlQuery<int>($"""
            SELECT 1 AS "Value" FROM google_contacts_run
            WHERE tenant_id = {id} AND business_date = {day} AND dry_run = {dry}
            """).AnyAsync(ct)) return;

        var known = await google.ReadAgendaAsync(ct);
        var remaining = config.DailyLimit - await sql.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM google_contacts_export
            WHERE tenant_id = {id} AND state IN ('pending','created')
              AND (attempted_at AT TIME ZONE 'America/Bogota')::date = {day}
            """).SingleAsync(ct);
        long cursor = (long)int.MaxValue + 1;
        int matched = 0, candidates = 0, created = 0, uncertain = 0;
        while (true)
        {
            var rows = await sql.SqlQuery<Candidate>($"""
                SELECT c.id AS "Id", c.name AS "Name", p.phones AS "Phones", e.state AS "State",
                    (SELECT n.name FROM address a JOIN neighborhood n ON n.tenant_id=a.tenant_id AND n.id=a.neighborhood_id
                     WHERE a.tenant_id=c.tenant_id AND a.customer_id=c.id AND a.is_primary
                     ORDER BY a.id DESC LIMIT 1) AS "Neighborhood"
                FROM customer c
                JOIN LATERAL (
                    SELECT array_agg(cp.phone_normalized::text ORDER BY cp.is_primary DESC, cp.id) AS phones
                    FROM customer_phone cp WHERE cp.tenant_id=c.tenant_id AND cp.customer_id=c.id AND cp.active
                      AND cp.phone_normalized ~ '^3[0-9]+$' AND length(cp.phone_normalized)=10
                ) p ON p.phones IS NOT NULL
                LEFT JOIN google_contacts_export e ON e.tenant_id=c.tenant_id AND e.customer_id=c.id
                WHERE c.tenant_id={id} AND c.active AND c.id<{cursor} AND trim(c.name)<>''
                  AND (e.state IS NULL OR e.state IN ('pending','retry'))
                ORDER BY c.id DESC LIMIT 500
                """).ToListAsync(ct);
            if (rows.Count == 0) break;
            cursor = rows[^1].Id;
            List<int> matches = [];
            foreach (var row in rows)
            {
                if (row.Phones.Any(known.Contains))
                {
                    matches.Add(row.Id);
                    continue;
                }
                if (row.State == "pending")
                {
                    uncertain++;
                    continue;
                }
                candidates++;
                if (dry || remaining <= 0) continue;
                var group = await google.GetGroupAsync(row.Neighborhood, ct);
                var claim = await sql.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO google_contacts_export(tenant_id, customer_id, state)
                    VALUES ({id}, {row.Id}, 'pending')
                    ON CONFLICT (tenant_id, customer_id) DO UPDATE SET state='pending', attempted_at=now()
                    WHERE google_contacts_export.state='retry'
                    """, ct);
                if (claim == 0) continue;
                try
                {
                    await google.CreateContactAsync(row.Name, row.Phones, group, ct);
                }
                catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.TooManyRequests
                    or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.BadRequest)
                {
                    await sql.ExecuteSqlInterpolatedAsync($"""
                        UPDATE google_contacts_export SET state='retry'
                        WHERE tenant_id={id} AND customer_id={row.Id}
                        """, ct);
                    if (ex.StatusCode != HttpStatusCode.BadRequest) throw;
                    logger.LogWarning("Google rechazó el cliente {Customer} del tenant {Tenant}.", row.Id, id);
                    continue;
                }
                await sql.ExecuteSqlInterpolatedAsync($"""
                    UPDATE google_contacts_export SET state='created'
                    WHERE tenant_id={id} AND customer_id={row.Id}
                    """, ct);
                known.UnionWith(row.Phones);
                remaining--;
                created++;
            }
            matched += matches.Count;
            if (!dry && matches.Count > 0)
                await sql.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO google_contacts_export(tenant_id, customer_id, state)
                    SELECT {id}, unnest({matches.ToArray()}), 'matched'
                    ON CONFLICT (tenant_id, customer_id) DO UPDATE SET state='matched'
                    WHERE google_contacts_export.state IN ('pending','retry')
                    """, ct);
        }
        await sql.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO google_contacts_run(tenant_id,business_date,dry_run,matched,candidates,created,uncertain)
            VALUES ({id},{day},{dry},{matched},{candidates},{created},{uncertain})
            """, ct);
        logger.LogInformation("Contactos Google tenant {Tenant}, simulación {Dry}: {Matched} existentes, {Candidates} nuevos, {Created} creados y {Uncertain} por revisar.",
            id, dry, matched, candidates, created, uncertain);
    }
}
