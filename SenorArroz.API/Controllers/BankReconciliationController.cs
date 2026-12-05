using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using SenorArroz.API.Services;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Infrastructure.Integrations;
using SenorArroz.Shared.Models;

namespace SenorArroz.API.Controllers;

public sealed record BankReconciliationRunRequest(int BankId, DateOnly Date, bool ConfirmMatches = false,
    bool ConfirmAmountGroups = false);
public sealed record BankReconciliationRunConfirmRequest(int BankId, DateOnly Date, int[] PaymentIds, bool ExactReprocess = false);

[ApiController]
[Route("api/bankpayments/reconciliation")]
[Authorize(Roles = "Admin,Superadmin,Cashier")]
public sealed class BankReconciliationController(BankReconciliationService reconciliation, OutlookBankAlerts outlook,
    ITenantExecutionContext execution, ICurrentTenant tenant, IClock clock, IOptions<BankReconciliationOptions> options,
    BankReconciliationRealtime realtime) : ControllerBase
{
    [HttpGet("availability")]
    public async Task<ActionResult<int[]>> Availability(CancellationToken ct) =>
        Ok(await reconciliation.AvailableBanksAsync(ct));

    [HttpGet("unassigned")]
    public async Task<ActionResult<PagedResult<UnassignedBankAlert>>> Unassigned(int bankId, DateOnly date,
        int page = 1, CancellationToken ct = default) =>
        Ok(await reconciliation.ListUnassignedAsync(bankId, date, page, ct));

    [HttpPost("reprocess")]
    public async Task<ActionResult<BankReconciliationRunStatus>> Reprocess(BankReconciliationRunRequest request, CancellationToken ct) =>
        Accepted(await reconciliation.RequestRunAsync(request.BankId, request.Date, ct, request.ConfirmMatches,
            request.ConfirmAmountGroups));

    [HttpGet("reprocess")]
    public async Task<ActionResult<BankReconciliationRunStatus>> ReprocessStatus(int bankId, DateOnly date, CancellationToken ct) =>
        Ok(await reconciliation.GetRunAsync(bankId, date, ct));

    [HttpPost("reprocess/confirm")]
    public async Task<ActionResult<BankReconciliationRunConfirmation>> ConfirmReprocess(BankReconciliationRunConfirmRequest request, CancellationToken ct)
    {
        var (result, changes) = await reconciliation.ConfirmRunAsync(request.BankId, request.Date, request.PaymentIds, ct,
            request.ExactReprocess);
        foreach (var change in changes) await realtime.PublishAsync(change, ct);
        return Ok(result);
    }

    [HttpGet("{paymentId:int}")]
    public async Task<ActionResult<BankReconciliationDetail>> Get(int paymentId, CancellationToken ct)
    {
        var result = await reconciliation.DetailAsync(paymentId, ct);
        return result is null ? NotFound() : Ok(result);
    }

    [HttpPost("{paymentId:int}/receipt/{messageId:int}")]
    public async Task<IActionResult> Link(int paymentId, int messageId, CancellationToken ct)
    {
        var result = await reconciliation.LinkAsync(paymentId, messageId, ct);
        if (result is null) return NotFound();
        await realtime.PublishAsync(result, ct);
        return NoContent();
    }

    [HttpPost("{paymentId:int}/confirm/{alertId:int}")]
    public async Task<IActionResult> Confirm(int paymentId, int alertId, CancellationToken ct)
    {
        var result = await reconciliation.ConfirmAsync(paymentId, alertId, ct);
        if (result is null) return NotFound();
        await realtime.PublishAsync(result, ct);
        return NoContent();
    }

    [HttpPost("outlook/connect")]
    [Authorize(Roles = "Superadmin")]
    public async Task<IActionResult> Connect(CancellationToken ct)
    {
        var url = await outlook.BeginAsync(ct);
        return url is null ? NotFound() : Ok(new { url });
    }

    [HttpGet("outlook/credential-warning")]
    [Authorize(Roles = "Superadmin")]
    public IActionResult OutlookCredentialWarning()
    {
        Response.Headers.CacheControl = "no-store";
        var warning = CredentialWarning();
        return warning is null ? NoContent() : Ok(warning);
    }

    [HttpGet("outlook/status")]
    [Authorize(Roles = "Superadmin")]
    public async Task<IActionResult> OutlookStatus(CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        var connected = await outlook.IsConnectedAsync(ct);
        return connected is null ? NoContent() : Ok(new { connected, credentialWarning = CredentialWarning() });
    }

    private object? CredentialWarning()
    {
        if (!OutlookSyncEnabled(tenant.TenantId) ||
            options.Value.ClientSecretExpiresAtUtc is not { } expiresAtUtc)
            return null;

        var now = clock.UtcNow;
        return expiresAtUtc > now.AddDays(30)
            ? null
            : new { expiresAtUtc, expired = expiresAtUtc <= now };
    }

    [AllowAnonymous]
    [HttpGet("outlook/callback")]
    public async Task<IActionResult> Callback([FromQuery] string? state, [FromQuery] string? code, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers["Referrer-Policy"] = "no-referrer";
        var tenantId = OutlookBankAlerts.OAuthTenant(state);
        if (state is null || code is null || !OutlookSyncEnabled(tenantId)) return BadRequest("La conexión no está disponible.");
        using var scope = execution.BeginTenantScope(tenantId);
        try
        {
            return await outlook.CompleteAsync(state, code, ct)
                ? Content("Outlook conectado. Puedes cerrar esta ventana.", "text/plain")
                : BadRequest("No se pudo validar el buzón configurado.");
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or InvalidOperationException)
        {
            return BadRequest("Microsoft no pudo completar la conexión. Inicia una autorización nueva.");
        }
    }

    [AllowAnonymous]
    [HttpPost("outlook/notify/{tenantId:int}")]
    [RequestSizeLimit(262144)]
    public async Task<IActionResult> Notify(int tenantId, [FromQuery] string? validationToken, CancellationToken ct)
    {
        if (!OutlookSyncEnabled(tenantId)) return NotFound();
        if (validationToken is { Length: > 0 and <= 4096 }) return Content(validationToken, "text/plain");
        using var scope = execution.BeginTenantScope(tenantId);
        try
        {
            using var body = await JsonDocument.ParseAsync(Request.Body, cancellationToken: ct);
            return await outlook.SignalAsync(body.RootElement, ct) ? Accepted() : Unauthorized();
        }
        catch (JsonException)
        {
            return BadRequest();
        }
    }

    private bool OutlookSyncEnabled(int tenantId) => tenantId > 0 && options.Value.Tenants.GetValueOrDefault(tenantId)?.CanSyncOutlook == true;
}
