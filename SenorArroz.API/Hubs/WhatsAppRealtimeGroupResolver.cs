using SenorArroz.Application.Common.Helpers;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Features.WhatsApp.DTOs;
using SenorArroz.Domain.Entities;

namespace SenorArroz.API.Hubs;

public static class WhatsAppRealtimeGroupResolver
{
    public const string InboxChanged = "WhatsAppInboxChanged";

    public static IReadOnlyList<string> InboxScope(int tenantId, int branchId) => branchId == 0
        ? [TenantRealtimeGroups.TenantChannel(tenantId, "WhatsApp_Unassigned")]
        : [TenantRealtimeGroups.BranchRole(tenantId, branchId, "WhatsApp"), TenantRealtimeGroups.TenantChannel(tenantId, "WhatsApp_Superadmin")];

    public static string User(int tenantId, int userId) => TenantRealtimeGroups.User(tenantId, userId, "WhatsApp");

    public static async Task<IReadOnlyList<string>> ResolveCurrentAsync(IApplicationDbContext db,
        WhatsAppConversation conversation, WhatsAppConversationDto dto, CancellationToken ct)
    {
        if (conversation.ChannelSettingId.HasValue)
            return Resolve(conversation.TenantId, conversation.BranchId, dto);
        var branches = await WhatsAppAssistance.BranchesForChatAsync(db, conversation, ct);
        return branches.Select(branch => TenantRealtimeGroups.BranchRole(conversation.TenantId, branch, "WhatsApp")).ToArray();
    }

    public static IReadOnlyList<string> Resolve(int tenantId, int legacyBranchId, WhatsAppConversationDto conversation)
    {
        var groups = new List<string>();

        if (!conversation.IsCentralChannel)
        {
            groups.Add(TenantRealtimeGroups.BranchRole(tenantId, legacyBranchId, "WhatsApp"));
        }
        else if (!conversation.OperationalBranchId.HasValue)
        {
            groups.Add(TenantRealtimeGroups.TenantChannel(tenantId, "WhatsApp_Unassigned"));
        }
        else
        {
            groups.Add(TenantRealtimeGroups.BranchRole(tenantId, conversation.OperationalBranchId.Value, "WhatsApp"));
            groups.Add(TenantRealtimeGroups.TenantChannel(tenantId, "WhatsApp_Superadmin"));
        }

        if (conversation.AssignedUserId.HasValue)
            groups.Add(User(tenantId, conversation.AssignedUserId.Value));

        return groups.Distinct().ToArray();
    }
}
