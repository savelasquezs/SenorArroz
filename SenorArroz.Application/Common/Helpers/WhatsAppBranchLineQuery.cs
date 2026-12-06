using Microsoft.EntityFrameworkCore;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Common.Services;
using SenorArroz.Domain.Entities;

namespace SenorArroz.Application.Common.Helpers;

public static class WhatsAppBranchLineQuery
{
    public static IQueryable<WhatsAppBranchSetting> ForConversation(
        this IQueryable<WhatsAppBranchSetting> settings, WhatsAppConversation conversation)
    {
        var branchLineId = conversation.BranchLineId;
        return settings.Where(x => x.BranchId == conversation.BranchId
            && (branchLineId.HasValue ? x.Id == branchLineId : !x.CoexistenceEnabled));
    }

    public static async Task<bool> IsOperationalRecipientAsync(
        IApplicationDbContext db, int tenantId, string recipient, CancellationToken ct)
    {
        var phones = await db.WhatsAppBranchSettings
            .Where(x => x.TenantId == tenantId && x.IsActive)
            .Select(x => x.DisplayPhoneNumber)
            .Union(db.WhatsAppChannelSettings
                .Where(x => x.TenantId == tenantId && x.IsActive)
                .Select(x => x.DisplayPhoneNumber))
            .ToListAsync(ct);
        var localPhone = recipient.Length == 12 && recipient.StartsWith("57", StringComparison.Ordinal)
            ? recipient[2..] : recipient;
        return phones.Select(WhatsAppWebhookIdentityReader.NormalizePhone)
            .Any(phone => phone == recipient || phone == localPhone);
    }
}
