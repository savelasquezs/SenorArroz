using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using SenorArroz.API.Hubs;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Infrastructure.Integrations;

namespace SenorArroz.API.Services;

public sealed class BankReconciliationRealtime(IHubContext<OrderHub> hub, ILogger<BankReconciliationRealtime> logger)
{
    public async Task PublishAsync(BankReconciliationChange change, CancellationToken ct)
    {
        try
        {
            await hub.Clients.Group(TenantRealtimeGroups.BranchRole(change.TenantId, change.BranchId, "Admin"))
                .SendAsync("BankReconciliationChanged", change.OrderId, ct);
        }
        catch (Exception exception) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("No se pudo actualizar la lista de pagos en tiempo real ({Type}).", exception.GetType().Name);
        }
    }
}

public sealed class BankReconciliationWorker(IServiceScopeFactory scopes, IOptions<BankReconciliationOptions> options,
    ILogger<BankReconciliationWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var scanCursors = new Dictionary<int, int>();
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        do
        {
            foreach (var (tenantId, configuration) in options.Value.Tenants)
            {
                if (tenantId <= 0) continue;
                if (configuration.CanSyncOutlook)
                    await RunAsync(tenantId, services =>
                        services.GetRequiredService<OutlookBankAlerts>().SynchronizeAsync(stoppingToken), stoppingToken);

                if (!configuration.Enabled) continue;
                await RunAsync(tenantId, async services =>
                {
                    var changes = await services.GetRequiredService<BankReconciliationService>()
                        .ProcessAsync(stoppingToken, scanCursors.GetValueOrDefault(tenantId), next => scanCursors[tenantId] = next);
                    var realtime = services.GetRequiredService<BankReconciliationRealtime>();
                    foreach (var change in changes) await realtime.PublishAsync(change, stoppingToken);
                }, stoppingToken);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task RunAsync(int tenantId, Func<IServiceProvider, Task> action, CancellationToken stoppingToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var execution = scope.ServiceProvider.GetRequiredService<ITenantExecutionContext>();
            using var context = execution.BeginTenantScope(tenantId);
            await action(scope.ServiceProvider);
        }
        catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
        {
            logger.LogWarning("La conciliación bancaria del tenant {TenantId} se reintentará ({Type}, HTTP {Status}).",
                tenantId, exception.GetType().Name, (exception as HttpRequestException)?.StatusCode);
        }
    }
}
