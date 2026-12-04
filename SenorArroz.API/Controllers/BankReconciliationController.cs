using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using SenorArroz.API.Services;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Infrastructure.Integrations;

namespace SenorArroz.API.Controllers;

[ApiController]
[Route("api/bankpayments/reconciliation")]
[Authorize(Roles = "Admin,Superadmin,Cashier")]
public sealed class BankReconciliationController(BankReconciliationService reconciliation, OutlookBankAlerts outlook,
    ITenantExecutionContext execution, IOptions<BankReconciliationOptions> options,
    BankReconciliationRealtime realtime, BankAlertInbox inbox) : ControllerBase
{
    [HttpGet("availability")]
    public async Task<ActionResult<int[]>> Availability(CancellationToken ct) =>
        Ok(await reconciliation.AvailableBanksAsync(ct));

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

    [AllowAnonymous]
    [HttpGet("outlook/callback")]
    public async Task<IActionResult> Callback([FromQuery] string? state, [FromQuery] string? code, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers["Referrer-Policy"] = "no-referrer";
        var tenantId = OutlookBankAlerts.OAuthTenant(state);
        if (state is null || code is null || !Enabled(tenantId)) return BadRequest("La conexión no está disponible.");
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
    [HttpPost("cloudflare/receive/{tenantId:int}")]
    [RequestSizeLimit(1_048_576)]
    public async Task<IActionResult> Receive(int tenantId, [FromBody] RedirectedBankMail mail, CancellationToken ct)
    {
        var settings = options.Value.Tenants.GetValueOrDefault(tenantId);
        if (tenantId <= 0 || settings is not { Enabled: true, CloudflareIngressToken.Length: >= 32 }) return NotFound();
        if (!AuthenticationHeaderValue.TryParse(Request.Headers.Authorization.ToString(), out var authorization) ||
            !authorization.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) ||
            authorization.Parameter is not { } token || !CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(settings.CloudflareIngressToken), Encoding.UTF8.GetBytes(token)))
            return Unauthorized();

        using var scope = execution.BeginTenantScope(tenantId);
        await inbox.ReceiveAsync(mail, ct);
        return NoContent();
    }

    [AllowAnonymous]
    [HttpPost("outlook/notify/{tenantId:int}")]
    [RequestSizeLimit(262144)]
    public async Task<IActionResult> Notify(int tenantId, [FromQuery] string? validationToken, CancellationToken ct)
    {
        if (!Enabled(tenantId) || options.Value.Tenants[tenantId].UsesCloudflare) return NotFound();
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

    private bool Enabled(int tenantId) => tenantId > 0 && options.Value.Tenants.GetValueOrDefault(tenantId)?.Enabled == true;
}
