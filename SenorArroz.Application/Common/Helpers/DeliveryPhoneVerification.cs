using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;
using SenorArroz.Domain.Helpers;

namespace SenorArroz.Application.Common.Helpers;

public static class DeliveryPhoneVerification
{
    private static string Digest(Guid login, string device, string code) =>
        Convert.ToHexString(HMACSHA256.HashData(login.ToByteArray(), Encoding.UTF8.GetBytes($"delivery-phone:{device}:{code}")));

    private static IQueryable<DeliveryWorkSession> Active(IApplicationDbContext db, int tenant, DateTime now) =>
        db.DeliveryWorkSessions.Where(s => s.TenantId == tenant && s.Status == DeliveryWorkSessionStatus.Active
            && s.StartedAt <= now && s.EndedAt == null && s.AutoCloseAt > now);

    public static async Task<string?> PrepareAsync(IApplicationDbContext db, UserDeviceToken token,
        ICurrentUser actor, DateTime now, CancellationToken ct)
    {
        token.PhoneCheckHash = token.PhoneCheckDevice = null;
        token.PhoneCheckUntil = null;
        if (actor.SessionId is not Guid login || actor.DeviceInstallationId is not { Length: > 0 and <= 64 } device
            || token.UserId != actor.Id || token.TenantId != actor.TenantId) return null;
        var phones = db.DeliveryWorkPhones.Where(p => p.TenantId == token.TenantId);
        if (await phones.AnyAsync(p => p.DeviceInstallationId == device, ct)) return null;
        var active = Active(db, token.TenantId, now);
        if (!await phones.AnyAsync(p => p.BranchId == actor.BranchId
            && !active.Any(s => s.DeviceInstallationId == p.DeviceInstallationId), ct)) return null;

        var code = RandomNumberGenerator.GetInt32(100_000_000, 1_000_000_000).ToString();
        token.PhoneCheckDevice = device;
        token.PhoneCheckHash = Digest(login, device, code);
        token.PhoneCheckUntil = now.AddMinutes(10);
        return code;
    }

    public static async Task<bool> ConfirmAsync(IApplicationDbContext db, int tenant, string phone,
        string code, DateTime sent, DateTime now, CancellationToken ct)
    {
        if (code.Length != 9 || !code.All(char.IsAsciiDigit) || sent > now.AddSeconds(30) || sent < now.AddMinutes(-10))
            return false;
        var binding = await db.DeliveryWorkPhones.SingleOrDefaultAsync(p => p.TenantId == tenant && p.Phone == phone, ct);
        if (binding is null) return false;
        var active = Active(db, tenant, now);
        if (await active.AnyAsync(s => s.DeviceInstallationId == binding.DeviceInstallationId, ct)) return false;
        var candidates = await db.UserDeviceTokens.Include(t => t.User)
            .Where(t => t.TenantId == tenant && t.User.TenantId == tenant && t.User.BranchId == binding.BranchId
                && t.User.Active && t.PhoneCheckUntil > now && t.PhoneCheckUntil <= sent.AddMinutes(10).AddSeconds(1)
                && t.PhoneCheckDevice != null && t.PhoneCheckHash != null
                && active.Any(s => s.DeliverymanId == t.UserId && s.BranchId == binding.BranchId
                    && s.DeviceInstallationId == t.PhoneCheckDevice))
            .ToListAsync(ct);
        var matches = candidates.Where(t => t.User.CanDeliver && t.PhoneCheckDevice != null
            && UserSessionRules.GetSessionId(t.User, true) is Guid login
            && t.PhoneCheckHash == Digest(login, t.PhoneCheckDevice, code)).ToArray();
        if (matches.Length != 1) return false;
        var token = matches[0];
        var device = token.PhoneCheckDevice!;
        if (await db.DeliveryWorkPhones.AnyAsync(p => p.TenantId == tenant && p.DeviceInstallationId == device, ct)
            || await active.AnyAsync(s => s.DeviceInstallationId == device && s.DeliverymanId != token.UserId, ct)) return false;

        binding.DeviceInstallationId = device;
        binding.UpdatedAt = now;
        token.PhoneCheckHash = token.PhoneCheckDevice = null;
        token.PhoneCheckUntil = null;
        return true;
    }
}
