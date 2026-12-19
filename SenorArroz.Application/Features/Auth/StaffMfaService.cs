using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using SenorArroz.Application.Common.Helpers;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Common.Services;
using SenorArroz.Application.Features.Auth.Commands;
using SenorArroz.Application.Features.Auth.DTOs;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;
using SenorArroz.Domain.Exceptions;
using SenorArroz.Domain.Helpers;
using SenorArroz.Domain.Interfaces.Repositories;
using SenorArroz.Domain.Interfaces.Services;

namespace SenorArroz.Application.Features.Auth;

public sealed record StaffMfaChallengeDto(Guid Id, Guid? CodeId, string? Channel, string[] Channels, int ExpiresIn,
    int TrustedDeviceHours = 0);
public sealed record StaffMfaSettingsDto(string[] Channels, bool CanAddEmail, int RecoveryCodesLeft, int TrustedDevicesCount = 0);

public sealed class StaffMfaService(
    IApplicationDbContext db,
    IConfiguration config,
    ITenantExecutionContext tenantExecution,
    IWhatsAppCloudClient whatsApp,
    IStaffMfaEmailSender mail,
    IAuthRepository auth,
    IClock clock,
    ILogger<StaffMfaService> logger)
{
    public const int IdleMinutes = 30;
    public const int TrustedWebIdleMinutes = 120;
    private const int MaxAttempts = 5;
    private const int MaxSends = 5;
    private const int MaxTrustedDevices = 5;
    private static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(5);

    private sealed record Pending(Guid Id, DateTime Expires, string PasswordMarker, bool Delivery, string? Device,
        Guid? SetupSession = null, Guid? CodeId = null, string? Channel = null, string? Destination = null,
        string? Hash = null, int Attempts = 0);
    private sealed record State(string? Phone = null, string? Email = null, string[]? Recovery = null, Pending? Challenge = null,
        DateTime Window = default, int Sends = 0, DateTime EmailSent = default, DateTime WhatsAppSent = default,
        TrustedDevice[]? TrustedDevices = null, Guid? TrustedWebSession = null, Guid? TrustedDeliverySession = null,
        string? WebSessionTrustMarker = null);
    private sealed record TrustedDevice(string TokenHash, string SecurityMarker, string Client, DateTime Expires);
    internal sealed record Step(StaffMfaChallengeDto? Challenge = null, string? Code = null, string? Destination = null,
        string[]? RecoveryCodes = null, string? Error = null, bool UsedTrustedDevice = false,
        string? TrustedDeviceToken = null, int TrustedDeviceHours = 0);

    public static bool Required(IConfiguration configuration, int tenantId, int userId) =>
        configuration.GetValue<bool>("StaffMfa:Enabled") && configuration[$"StaffMfa:Accounts:{tenantId}:{userId}"] is not null;

    public bool Required(int tenantId, int userId) => Required(config, tenantId, userId);

    public int TokenLifetimeMinutes => Math.Min(IdleMinutes, config.GetValue("JwtSettings:AccessTokenExpirationMinutes", 720));

    internal IDisposable BeginTenant(int tenantId) => tenantExecution.BeginTenantScope(tenantId);

    internal async Task<Step> LoginAsync(User user, LoginCommand input, bool delivery, string? device, CancellationToken ct)
    {
        if (input.MfaId is null && !input.SupportsMfa)
            return new(Error: delivery ? "Actualiza la aplicación de Domicilios para verificar tu acceso."
                : "Recarga la página para verificar tu acceso.");
        var phone = config[$"StaffMfa:Accounts:{user.TenantId}:{user.Id}"];
        if (phone is null || !Regex.IsMatch(phone, @"\A\+[1-9][0-9]{7,14}\z") || user.IsTerminal)
            return new(Error: "La verificación de esta cuenta requiere revisión.");

        var row = await AccountAsync(user, ct);
        var state = Read(row);
        var trustClient = input.IsWebClient ? "web" : delivery && device is not null ? $"delivery:{device}" : null;
        var trustHours = trustClient is null ? 0 : user.Role == UserRole.Superadmin ? 8 : 24;
        var marker = DeviceSecurityMarker(user, phone);
        if (input.RecoveryCode is not null && input.MfaId is null)
        {
            var hash = Hash(input.RecoveryCode.Trim().ToUpperInvariant());
            var codes = state.Recovery ?? [];
            var remaining = codes.Where(value => !Equal(value, hash)).ToArray();
            if (remaining.Length == codes.Length) return new(Error: "El código de respaldo no es válido.");
            Save(row, state with { Recovery = remaining, Challenge = null, TrustedDevices = null, WebSessionTrustMarker = null });
            return new();
        }

        var channels = state.Phone == phone && EmailMatches(user, state) ? new[] { "whatsapp", "email" } : ["whatsapp"];
        if (input.MfaId is null)
        {
            if (trustClient is not null && DeviceTokenHash(input.TrustedDeviceToken) is { } hash &&
                ActiveDevices(state, marker).Any(entry => entry.Client == trustClient && Equal(entry.TokenHash, hash)))
                return new(UsedTrustedDevice: true);

            var pending = new Pending(Guid.NewGuid(), clock.UtcNow.Add(CodeLifetime), Hash(user.PasswordHash), delivery, device);
            if (channels.Length == 1) return Issue(row, state, pending, channels, "whatsapp", phone, trustHours);
            Save(row, state with { Challenge = pending });
            return new(Describe(pending, channels, trustHours));
        }

        if (!Matches(state.Challenge, user, input.MfaId.Value, null, out var challenge) ||
            challenge.Delivery != delivery || challenge.Device != device)
            return Invalid();
        if (input.MfaCodeId is null)
        {
            if (input.MfaChannel is not { } channel || !channels.Contains(channel)) return Invalid();
            return Issue(row, state, challenge, channels, channel, channel == "whatsapp" ? phone : user.Email, trustHours);
        }
        var expectedDestination = challenge.Channel == "whatsapp" ? phone : EmailMatches(user, state) ? user.Email : null;
        if (expectedDestination is null || challenge.Destination != expectedDestination ||
            !Consume(row, state, challenge, input.MfaCodeId.Value, input.MfaCode)) return Invalid();
        var recovery = state.Recovery is null
            ? Enumerable.Range(0, 8).Select(_ => Convert.ToHexString(RandomNumberGenerator.GetBytes(12))).ToArray()
            : [];
        var devices = ActiveDevices(state, marker).ToArray();
        string? token = null;
        if (input.TrustDevice && trustClient is not null)
        {
            token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var previousHash = DeviceTokenHash(input.TrustedDeviceToken);
            devices = devices.Where(entry => entry.Client != trustClient ||
                    (trustClient == "web" && (previousHash is null || !Equal(entry.TokenHash, previousHash))))
                .Take(MaxTrustedDevices - 1)
                .Prepend(new TrustedDevice(Hash(token), marker, trustClient, clock.UtcNow.AddHours(trustHours)))
                .ToArray();
        }
        Save(row, state with
        {
            Phone = challenge.Channel == "whatsapp" ? phone : state.Phone,
            Recovery = state.Recovery ?? recovery.Select(Hash).ToArray(),
            Challenge = null,
            TrustedDevices = devices
        });
        return new(RecoveryCodes: recovery, TrustedDeviceToken: token, TrustedDeviceHours: trustHours);
    }

    internal async Task SendAsync(User user, Step step, CancellationToken ct)
    {
        if (step.Challenge?.Channel is not { } channel || step.Code is null || step.Destination is null) return;
        if (channel == "email")
        {
            if (await mail.SendCodeAsync(step.Destination, step.Code, step.Challenge.CodeId!.Value, ct)) return;
        }
        else
        {
            var branch = config.GetValue<int>("StaffMfa:SenderBranchId");
            var number = config["StaffMfa:SenderNumberId"];
            var template = config["StaffMfa:WhatsAppTemplate"];
            var fingerprint = config["StaffMfa:SenderTokenSha256"];
            using var scope = tenantExecution.BeginTenantScope(user.TenantId);
            var setting = await db.WhatsAppBranchSettings.AsNoTracking().SingleOrDefaultAsync(
                item => item.TenantId == user.TenantId && item.BranchId == branch && item.PhoneNumberId == number &&
                        item.IsActive && item.IsVerified && !item.CoexistenceEnabled, ct);
            var recipient = step.Destination[1..];
            if (setting is not null && !string.IsNullOrWhiteSpace(template) && fingerprint is not null &&
                Equal(Hash(setting.AccessToken), fingerprint.ToUpperInvariant()) &&
                !await WhatsAppBranchLineQuery.IsOperationalRecipientAsync(db, user.TenantId, recipient, ct))
            {
                var result = await whatsApp.SendAuthenticationTemplateMessageAsync(setting.PhoneNumberId, setting.AccessToken,
                    recipient, template, config["StaffMfa:WhatsAppLanguage"] ?? "es_CO", step.Code, ct);
                if (result.Success && !string.IsNullOrWhiteSpace(result.WhatsAppMessageId)) return;
            }
        }
        logger.LogWarning("Staff MFA delivery failed for tenant {TenantId}, channel {Channel}", user.TenantId, channel);
        throw new BusinessException("No se pudo enviar el código. Inténtalo de nuevo o elige otro canal verificado.");
    }

    internal async Task<DateTime> RecordSessionAsync(User user, Guid sessionId, bool separateDelivery, bool usedTrustedDevice,
        bool trustedWeb, CancellationToken ct)
    {
        var row = await AccountAsync(user, ct);
        var now = clock.UtcNow;
        var marker = Hash(user.PasswordHash);
        var state = Read(row);
        Guid? trustedSession = usedTrustedDevice ? sessionId : null;
        if (row.SessionPasswordMarker is not null && !Equal(row.SessionPasswordMarker, marker))
        {
            row.WebSessionId = null;
            row.WebStartedAt = row.WebSeenAt = null;
            row.DeliverySessionId = null;
            row.DeliveryStartedAt = row.DeliverySeenAt = null;
        }
        row.SessionPasswordMarker = marker;
        if (separateDelivery)
        {
            row.DeliverySessionId = sessionId;
            row.DeliveryStartedAt = row.DeliverySeenAt = now;
            Save(row, state with { TrustedDeliverySession = trustedSession });
        }
        else
        {
            row.WebSessionId = sessionId;
            row.WebStartedAt = row.WebSeenAt = now;
            Save(row, state with
            {
                TrustedWebSession = trustedSession,
                WebSessionTrustMarker = trustedWeb ? DeviceSecurityMarker(user, config[$"StaffMfa:Accounts:{user.TenantId}:{user.Id}"]!) : null
            });
        }
        return trustedWeb ? now.AddDays(7) : now.AddHours(8);
    }

    public async Task<DateTime?> ValidateSessionAsync(int tenantId, int userId, Guid? sessionId, CancellationToken ct,
        bool recordActivity = true, bool userActivity = false)
    {
        if (!Required(tenantId, userId)) return DateTime.MaxValue;
        if (sessionId is null) return null;
        using var scope = tenantExecution.BeginTenantScope(tenantId);
        var account = db.StaffMfaAccounts.Where(row => row.UserId == userId && row.TenantId == tenantId);
        var stamp = await (from row in account.AsNoTracking()
            join user in db.Users.AsNoTracking() on new { row.TenantId, Id = row.UserId } equals new { user.TenantId, user.Id }
            select new
            {
                row.WebSessionId, row.WebStartedAt, row.WebSeenAt,
                row.DeliverySessionId, row.DeliveryStartedAt, row.DeliverySeenAt,
                row.SessionPasswordMarker, row.StateJson, User = user
            }).SingleOrDefaultAsync(ct);
        if (stamp?.SessionPasswordMarker is not { } marker || !Equal(marker, Hash(stamp.User.PasswordHash))) return null;
        var web = sessionId == stamp.WebSessionId;
        if (!web && sessionId != stamp.DeliverySessionId) return null;
        var started = web ? stamp.WebStartedAt : stamp.DeliveryStartedAt;
        var seen = web ? stamp.WebSeenAt : stamp.DeliverySeenAt;
        var now = clock.UtcNow;
        var trustedWeb = web && IsTrustedWebSession(stamp.StateJson, stamp.User, sessionId.Value);
        var idleMinutes = trustedWeb ? TrustedWebIdleMinutes : IdleMinutes;
        if (started is null || seen is null || seen.Value.AddMinutes(idleMinutes) <= now ||
            (!trustedWeb && started.Value.AddHours(8) <= now))
            return null;

        if (recordActivity && (trustedWeb ? userActivity : seen.Value <= now.AddSeconds(-30)))
        {
            if (db.Database.IsRelational())
            {
                if (web)
                    await account.Where(row => row.WebSessionId == sessionId && row.WebSeenAt < now)
                        .ExecuteUpdateAsync(set => set.SetProperty(row => row.WebSeenAt, now), ct);
                else
                    await account.Where(row => row.DeliverySessionId == sessionId && row.DeliverySeenAt < now)
                        .ExecuteUpdateAsync(set => set.SetProperty(row => row.DeliverySeenAt, now), ct);
            }
            else
            {
                var row = await account.SingleAsync(ct);
                if (web) row.WebSeenAt = now;
                else row.DeliverySeenAt = now;
                await db.SaveChangesAsync(ct);
            }
        }

        // The persisted idle deadline still gates every refresh, regardless of token lifetime.
        return trustedWeb ? now.AddDays(7) : started.Value.AddHours(8);
    }

    private bool IsTrustedWebSession(string stateJson, User user, Guid sessionId)
    {
        if (!UserSessionRules.HasSeparateDeliverySession(user)) return false;
        var state = JsonSerializer.Deserialize<State>(stateJson) ?? new();
        var phone = config[$"StaffMfa:Accounts:{user.TenantId}:{user.Id}"];
        if (phone is null) return false;
        var marker = DeviceSecurityMarker(user, phone);
        if (state.WebSessionTrustMarker is { } sessionMarker) return Equal(sessionMarker, marker);
        return state.TrustedWebSession == sessionId &&
            (state.TrustedDevices ?? []).Any(device => device.Client == "web" && Equal(device.SecurityMarker, marker));
    }

    public async Task<StaffMfaSettingsDto> SettingsAsync(User user, Guid session, CancellationToken ct)
    {
        if (!Required(user.TenantId, user.Id)) return new([], false, 0);
        using var scope = tenantExecution.BeginTenantScope(user.TenantId);
        var row = await db.StaffMfaAccounts.AsNoTracking()
            .SingleOrDefaultAsync(x => x.UserId == user.Id && x.TenantId == user.TenantId, ct);
        if (row is null) return new([], false, 0);
        var state = Read(row);
        var channels = EmailMatches(user, state) ? new[] { "whatsapp", "email" } : ["whatsapp"];
        var phone = config[$"StaffMfa:Accounts:{user.TenantId}:{user.Id}"]!;
        return new(channels, RecentlyVerified(row, state, session, user) && !EmailMatches(user, state),
            state.Recovery?.Length ?? 0, ActiveDevices(state, DeviceSecurityMarker(user, phone)).Count());
    }

    public async Task RevokeTrustedDevicesAsync(User user, CancellationToken ct)
    {
        using var scope = tenantExecution.BeginTenantScope(user.TenantId);
        await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        await DeliveryRouteScope.LockDriversAsync(db, [user.Id], ct);
        var row = await db.StaffMfaAccounts.SingleOrDefaultAsync(
            x => x.UserId == user.Id && x.TenantId == user.TenantId, ct);
        if (row is not null)
        {
            Save(row, Read(row) with { TrustedDevices = null, WebSessionTrustMarker = null });
            await db.SaveChangesAsync(ct);
        }
        if (transaction is not null) await transaction.CommitAsync(ct);
    }

    public async Task<StaffMfaChallengeDto> StartEmailAsync(User user, Guid session, string password, CancellationToken ct)
    {
        using var scope = tenantExecution.BeginTenantScope(user.TenantId);
        await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        await DeliveryRouteScope.LockDriversAsync(db, [user.Id], ct);
        user = await ReloadUserAsync(user, ct);
        var row = await AccountAsync(user, ct);
        var state = Read(row);
        if (!Required(user.TenantId, user.Id) || !RecentlyVerified(row, state, session, user) ||
            !await auth.ValidatePasswordAsync(user, password, ct))
            throw new BusinessException("Inicia sesión nuevamente y verifica tu contraseña.");
        var pending = new Pending(Guid.NewGuid(), clock.UtcNow.Add(CodeLifetime), Hash(user.PasswordHash), false, null, session);
        var step = Issue(row, state, pending, ["email"], "email", user.Email);
        if (step.Error is not null) throw new BusinessException(step.Error);
        await db.SaveChangesAsync(ct);
        if (transaction is not null) await transaction.CommitAsync(ct);
        await SendAsync(user, step, ct);
        return step.Challenge!;
    }

    public async Task VerifyEmailAsync(User user, Guid session, Guid id, Guid codeId, string code, CancellationToken ct)
    {
        using var scope = tenantExecution.BeginTenantScope(user.TenantId);
        await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        await DeliveryRouteScope.LockDriversAsync(db, [user.Id], ct);
        user = await ReloadUserAsync(user, ct);
        var row = await AccountAsync(user, ct);
        var state = Read(row);
        var ok = Required(user.TenantId, user.Id) && RecentlyVerified(row, state, session, user)
            && Matches(state.Challenge, user, id, session, out var challenge) && challenge.Channel == "email"
            && challenge.Destination == user.Email
            && Consume(row, state, challenge, codeId, code);
        if (ok) Save(row, state with { Email = user.Email, Challenge = null });
        await db.SaveChangesAsync(ct);
        if (transaction is not null) await transaction.CommitAsync(ct);
        if (!ok) throw new BusinessException(Invalid().Error!);
    }

    private bool RecentlyVerified(StaffMfaAccount row, State state, Guid session, User user)
    {
        if (state.TrustedWebSession == session || state.TrustedDeliverySession == session) return false;
        var start = row.WebSessionId == session ? row.WebStartedAt :
            row.DeliverySessionId == session ? row.DeliveryStartedAt : null;
        return start is { } verified && verified.AddMinutes(10) > clock.UtcNow
            && row.SessionPasswordMarker is { } marker && Equal(marker, Hash(user.PasswordHash));
    }

    private async Task<User> ReloadUserAsync(User user, CancellationToken ct) =>
        await db.Users.AsNoTracking().SingleOrDefaultAsync(candidate => candidate.TenantId == user.TenantId
            && candidate.Id == user.Id && candidate.Active, ct)
        ?? throw new BusinessException("La cuenta no está disponible.");

    private async Task<StaffMfaAccount> AccountAsync(User user, CancellationToken ct)
    {
        var row = await db.StaffMfaAccounts.SingleOrDefaultAsync(x => x.UserId == user.Id && x.TenantId == user.TenantId, ct);
        if (row is not null) return row;
        row = new() { TenantId = user.TenantId, UserId = user.Id };
        db.StaffMfaAccounts.Add(row);
        return row;
    }

    private Step Issue(StaffMfaAccount row, State state, Pending pending, string[] channels, string channel, string recipient,
        int trustHours = 0)
    {
        var now = clock.UtcNow;
        if (state.Window.AddMinutes(15) <= now) state = state with { Window = now, Sends = 0 };
        var last = channel == "email" ? state.EmailSent : state.WhatsAppSent;
        if (state.Sends >= MaxSends || last.AddSeconds(45) > now)
            return new(Error: "Espera un momento antes de solicitar otro código.");
        var code = RandomNumberGenerator.GetInt32(1_000_000).ToString("D6", CultureInfo.InvariantCulture);
        var codeId = Guid.NewGuid();
        pending = pending with { CodeId = codeId, Channel = channel, Destination = recipient, Hash = CodeHash(row, codeId, code), Attempts = 0 };
        Save(row, state with
        {
            Challenge = pending, Sends = state.Sends + 1,
            EmailSent = channel == "email" ? now : state.EmailSent,
            WhatsAppSent = channel == "whatsapp" ? now : state.WhatsAppSent
        });
        return new(Describe(pending, channels, trustHours), code, recipient);
    }

    private bool Matches(Pending? pending, User user, Guid id, Guid? session, out Pending challenge)
    {
        challenge = pending!;
        return pending is not null && pending.Id == id && pending.SetupSession == session &&
            pending.Expires > clock.UtcNow && Equal(pending.PasswordMarker, Hash(user.PasswordHash));
    }

    private bool Consume(StaffMfaAccount row, State state, Pending pending, Guid codeId, string? input)
    {
        if (pending.CodeId != codeId || pending.Hash is null || pending.Attempts >= MaxAttempts) return false;
        var code = input?.Trim() ?? "";
        if (Regex.IsMatch(code, @"\A[0-9]{6}\z") && Equal(pending.Hash, CodeHash(row, codeId, code))) return true;
        var failures = pending.Attempts + 1;
        Save(row, state with { Challenge = pending with { Attempts = failures } });
        return false;
    }

    private string CodeHash(StaffMfaAccount row, Guid id, string code)
    {
        var key = config["StaffMfa:HmacSecret"];
        if (string.IsNullOrEmpty(key) || Encoding.UTF8.GetByteCount(key) < 32)
            throw new BusinessException("La verificación no está disponible en este momento.");
        return Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key),
            Encoding.UTF8.GetBytes($"{row.TenantId}:{row.UserId}:{id:N}:{code}")));
    }

    private StaffMfaChallengeDto Describe(Pending pending, string[] channels, int trustHours) =>
        new(pending.Id, pending.CodeId, pending.Channel, channels,
            Math.Max(0, (int)Math.Ceiling((pending.Expires - clock.UtcNow).TotalSeconds)), trustHours);

    private IEnumerable<TrustedDevice> ActiveDevices(State state, string marker)
    {
        var now = clock.UtcNow;
        return (state.TrustedDevices ?? []).Where(device => device.Expires > now && Equal(device.SecurityMarker, marker));
    }

    private static string? DeviceTokenHash(string? token) =>
        token is { Length: 64 } && token.All(Uri.IsHexDigit) ? Hash(token.ToUpperInvariant()) : null;

    private static string DeviceSecurityMarker(User user, string phone) => Hash(JsonSerializer.Serialize(new
    {
        user.PasswordHash,
        user.Email,
        user.Role,
        user.BranchId,
        user.WebAccessEnabled,
        user.DeliveryAppEnabled,
        Phone = phone
    }));

    private static bool EmailMatches(User user, State state) =>
        state.Email is not null && string.Equals(state.Email, user.Email, StringComparison.OrdinalIgnoreCase);
    private static State Read(StaffMfaAccount row) => JsonSerializer.Deserialize<State>(row.StateJson) ?? new();
    private static void Save(StaffMfaAccount row, State state) => row.StateJson = JsonSerializer.Serialize(state);
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static bool Equal(string left, string right) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(left), Encoding.UTF8.GetBytes(right));
    private static Step Invalid() => new(Error: "El código no es válido o ya venció. Vuelve a iniciar sesión si hace falta.");
}
