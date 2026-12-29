using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.TestHost;
using SenorArroz.Application.Features.WhatsApp.DTOs;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;
using SenorArroz.Infrastructure.Data;
using SenorArroz.Shared.Models;

namespace SenorArroz.Tests;

public sealed partial class WhatsAppProcessingPostgreSqlTests
{
    [PostgreSqlIntegrationFact]
    [Trait("Category", "PostgreSqlIntegration")]
    public async Task Inbox_summary_keeps_closed_unread_chats_and_zeroes_empty_tabs()
    {
        using var tenant = _tenant.BeginTenantScope(1);
        await using var db = Db();
        await SeedManualAsync(db);
        var chat = await db.WhatsAppConversations.SingleAsync();
        var controller = Stage23Controller(db, 7);
        async Task<Dictionary<string, WhatsAppInboxTabCountsDto>> Counts() =>
            Assert.IsType<ApiResponse<Dictionary<string, WhatsAppInboxTabCountsDto>>>(
                Assert.IsType<OkObjectResult>(await controller.GetInboxSummary(null, false, default)).Value).Data!;

        chat.Status = WhatsAppConversationStatus.Closed;
        chat.AttentionMode = WhatsAppAttentionMode.Closed;
        chat.UnreadCount = 2;
        await db.SaveChangesAsync();
        Assert.Equal(new WhatsAppInboxTabCountsDto(0, 1), (await Counts())["closed"]);

        chat.UnreadCount = 0;
        await db.SaveChangesAsync();
        var empty = await Counts();
        Assert.Equal(4, empty.Count);
        Assert.All(empty.Values, tab => Assert.Equal(new WhatsAppInboxTabCountsDto(0, 0), tab));
    }

    [PostgreSqlIntegrationFact]
    [Trait("Category", "PostgreSqlIntegration")]
    public async Task Stage6_Inbox_keyset_orders_by_activity_and_pages_beyond_200_without_secrets_or_n_plus_one()
    {
        using var tenant = _tenant.BeginTenantScope(1);
        await using (var seed = Db())
        {
            await SeedManualAsync(seed);
            var indexScript = await File.ReadAllTextAsync(Path.Combine(RepositoryRoot(), "SenorArroz.Infrastructure", "Scripts", "add_whatsapp_inbox_pagination.sql"));
            await seed.Database.ExecuteSqlRawAsync(indexScript);
            await seed.Database.ExecuteSqlRawAsync(indexScript);
            var activity = _clock.UtcNow.AddHours(-1);
            (await seed.WhatsAppConversations.SingleAsync()).LastMessageAt = activity;
            foreach (var id in Enumerable.Range(20, 261))
                seed.WhatsAppConversations.Add(new WhatsAppConversation
                {
                    Id = id, BranchId = 1, ChannelSettingId = 1, OperationalBranchId = 1, AssignedUserId = 7,
                    ContactName = $"Chat local {id}", LastMessageAt = id == 280 ? activity.AddDays(-10) : activity,
                    NeedsHumanResponse = id == 280, AiOrderState = JsonSerializer.Serialize(new { payload = new string('x', 100000) }), AttentionMode = WhatsAppAttentionMode.Human
                });
            seed.WhatsAppInboxLabels.Add(new WhatsAppInboxLabel { Id = 1, TenantId = 1, Name = "Revisar", NormalizedName = "REVISAR", Color = "violet" });
            seed.WhatsAppConversationLabels.Add(new WhatsAppConversationLabel { TenantId = 1, ConversationId = 280, LabelId = 1 });
            await seed.SaveChangesAsync();
        }
        var commands = new List<string>();
        static bool IsAssistanceLookup(string sql) => sql.Contains("FROM whatsapp_branch_assistance")
            && !sql.Contains("whatsapp_conversation") && !sql.Contains("FROM \"order\"");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>(_dbOptions)
            .LogTo(sql => commands.Add(sql), [Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.CommandExecuted]).Options;
        await using var db = new ApplicationDbContext(options, currentTenant: _tenant, tenantExecutionContext: _tenant);
        var controller = Stage23Controller(db, 7);
        var first = InboxPayload(await controller.GetConversationPage(new() { Inbox = "mine" }, default));
        Assert.Equal(279, first.Items[0].Id);
        Assert.Equal(50, first.Items.Count);
        Assert.Equal(4, commands.Count);
        Assert.Single(commands, IsAssistanceLookup);
        Assert.DoesNotContain(commands, sql => sql.Contains("ai_order_state") || sql.Contains("access_token") || sql.Contains("state_json"));
        Assert.True(JsonSerializer.SerializeToUtf8Bytes(first).Length < 100000);
        var all = first.Items.Select(x => x.Id).ToList();
        var page = first;
        while (page.HasMore)
        {
            commands.Clear();
            page = InboxPayload(await controller.GetConversationPage(new() { Inbox = "mine", Cursor = page.NextCursor }, default));
            Assert.InRange(commands.Count, 4, 5);
            Assert.Single(commands, IsAssistanceLookup);
            all.AddRange(page.Items.Select(x => x.Id));
        }
        Assert.Equal(262, all.Count);
        Assert.Equal(all.Count, all.Distinct().Count());
        Assert.Equal(280, all[^1]);
        Assert.Contains("custom:1", page.Items[^1].Labels!);
        Assert.Null(page.NextCursor);
        Assert.IsType<BadRequestObjectResult>((await Stage23Controller(db, 8).GetConversationPage(new() { Inbox = "mine", Cursor = first.NextCursor }, default)).Result);
        Assert.IsType<BadRequestObjectResult>((await controller.GetConversationPage(new() { Inbox = "team", Cursor = first.NextCursor }, default)).Result);
        Assert.IsType<BadRequestObjectResult>((await controller.GetConversationPage(new() { Limit = 101 }, default)).Result);
        Assert.IsType<ForbidResult>((await controller.GetConversationPage(new() { BranchId = 2 }, default)).Result);
    }

    [PostgreSqlIntegrationFact]
    [Trait("Category", "PostgreSqlIntegration")]
    public async Task Stage6_Inbox_search_binds_http_filters_and_matches_formatted_numbers_across_accessible_tabs()
    {
        using var tenant = _tenant.BeginTenantScope(1);
        await using var db = Db();
        await SeedManualAsync(db);
        var activity = _clock.UtcNow.AddHours(-1);
        db.WhatsAppConversations.AddRange(
            new WhatsAppConversation { Id = 20, BranchId = 1, ChannelSettingId = 1, OperationalBranchId = 1,
                ContactName = "Consulta libre", LastMessageAt = activity, PhoneNumber = "573005555121", AttentionMode = WhatsAppAttentionMode.Paused },
            new WhatsAppConversation { Id = 21, BranchId = 1, ChannelSettingId = 1, OperationalBranchId = 1,
                ContactName = "Consulta cerrada", LastMessageAt = activity.AddMinutes(-1), WhatsAppUsername = "@consulta_arroz",
                AttentionMode = WhatsAppAttentionMode.Closed, Status = WhatsAppConversationStatus.Closed },
            new WhatsAppConversation { Id = 22, BranchId = 1, ChannelSettingId = 1, OperationalBranchId = 2,
                ContactName = "Consulta otra sede", LastMessageAt = activity.AddMinutes(1), AttentionMode = WhatsAppAttentionMode.Paused });
        await db.SaveChangesAsync();
        await using var app = await Stage6HttpAsync();
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Test-Actor", "7");
        async Task<WhatsAppConversationPageDto> Search(string query, string parameters = "")
        {
            var result = await client.GetFromJsonAsync<ApiResponse<WhatsAppConversationPageDto>>(
                $"/api/whatsapp/conversations/page?search={Uri.EscapeDataString(query)}{parameters}");
            return Assert.IsType<WhatsAppConversationPageDto>(result?.Data);
        }
        var phone = await Search("+57 (300) 555-5121");
        Assert.Equal(20, Assert.Single(phone.Items).Id);
        var handle = await Search("@consulta_ARROZ");
        Assert.Equal(21, Assert.Single(handle.Items).Id);
        var first = await Search("CONSULTA", "&limit=1");
        Assert.Equal(20, Assert.Single(first.Items).Id);
        Assert.True(first.HasMore);
        var second = await Search("CONSULTA", $"&limit=1&cursor={Uri.EscapeDataString(first.NextCursor!)}");
        Assert.Equal(21, Assert.Single(second.Items).Id);
        Assert.False(second.HasMore);
        Assert.Empty((await Search("sin-coincidencias-98765")).Items);
        Assert.Empty((await Search("Consulta", "&inbox=mine")).Items);
    }

    private static WhatsAppConversationPageDto InboxPayload(ActionResult<ApiResponse<WhatsAppConversationPageDto>> result) =>
        Assert.IsType<ApiResponse<WhatsAppConversationPageDto>>(Assert.IsType<OkObjectResult>(result.Result).Value).Data!;
}
