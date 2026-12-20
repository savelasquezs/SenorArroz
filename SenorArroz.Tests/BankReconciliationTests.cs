using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Npgsql;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Features.BankPayments;
using SenorArroz.Application.Options;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;
using SenorArroz.Domain.Exceptions;
using SenorArroz.Infrastructure.Data;
using SenorArroz.Infrastructure.Integrations;
using SenorArroz.Infrastructure.Services;

namespace SenorArroz.Tests;

public sealed class BankReconciliationRuleTests
{


    [Fact]
    public async Task Receipt_reader_uses_a_strict_schema_and_preserves_leading_zeros()
    {
        using var http = new HttpClient(new ReceiptModelFixture());
        var provider = new OpenAiProvider(http, NullLogger<OpenAiProvider>.Instance);
        var reading = await provider.ReadReceiptAsync([1, 2, 3], "image/png", "test-key", "test-model", default);

        Assert.Equal(29500m, reading.Amount);
        Assert.Equal("000123", reading.Reference);
        Assert.Equal((short)729, reading.Minute);
        Assert.Null(reading.Payer);
        Assert.Equal("tienda-test", reading.DestinationKey);
        Assert.True(reading.DestinationKeyReadVersion > 0);
    }

    internal sealed class ReceiptModelFixture : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("https://api.openai.com/v1/chat/completions", request.RequestUri!.ToString());
            using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var root = payload.RootElement;
            Assert.False(root.GetProperty("store").GetBoolean());
            Assert.False(root.TryGetProperty("tools", out _));
            Assert.True(root.GetProperty("response_format").GetProperty("json_schema").GetProperty("strict").GetBoolean());
            Assert.StartsWith("data:image/png;base64,", root.GetProperty("messages")[1].GetProperty("content")[0]
                .GetProperty("image_url").GetProperty("url").GetString()!);
            var content = """
                {"amount":29500,"date":"2026-12-03","time":"12:09","reference":"000123","destinationLastFour":"1234","destinationKey":"@TIENDA-TEST","payer":null,"status":"completed"}
                """;
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    choices = new[] { new { finish_reason = "stop", message = new { content } } }
                }))
            };
        }
    }


    [Theory]
    [InlineData("Bancolombia: Recibiste una transferencia por $29,500 de ANA MARÍA PRUEBA en tu cuenta **1234, el 03/12/2026 a las 13:07.", "direct", 787)]
    [InlineData("Bancolombia: TIENDA, recibiste una transferencia de ANA MARIA PRUEBA por $29,500.00 en tu cuenta *1234 conectada a la llave @TIENDA el 03/12/26 a las 1:07 p. m.", "key", 787)]
    [InlineData("Bancolombia: TIENDA, recibiste un pago de ANA MARIA PRUEBA por $29,500.00 en tu cuenta *1234 conectado a la llave 123456790 el 03/12/26 a las 01:07. Con código QR.", "qr", 67)]
    public void Recognizes_incoming_formats_and_uses_operation_minute(string text, string format, short minute)
    {
        var reading = BankReconciliationRules.ParseAlert(text);
        Assert.NotNull(reading);
        Assert.Equal(format, reading.Format);
        Assert.Equal(minute, reading.Minute);
        Assert.Equal(29500m, reading.Amount);
        Assert.Equal(new DateOnly(2026, 12, 3), reading.Date);
        Assert.Equal("1234", reading.Account);
        Assert.Null(reading.Reference);
    }

    [Fact]
    public void Security_and_outgoing_mail_are_not_incoming_transfers()
    {
        Assert.Null(BankReconciliationRules.ParseAlert("No lo compartas. Bancolombia te comparte el código de seguridad."));
        Assert.Null(BankReconciliationRules.ParseAlert("Bancolombia: Enviaste una transferencia por $29,500."));
    }

    [Theory]
    [InlineData(null, "12:09", "2026-12-03", "1234", "completed", "amountMinute")]
    [InlineData(null, "12:08", "2026-12-03", "1234", "completed", null)]
    [InlineData(null, "12:09", "2026-12-02", "1234", "completed", null)]
    [InlineData(null, "12:09", "2026-12-03", "4321", "completed", null)]
    [InlineData(null, "12:09", "2026-12-03", null, "completed", null)]
    [InlineData(null, "12:09", "2026-12-03", "1234", "pending", null)]
    [InlineData("000123", null, "2026-12-03", "1234", "completed", "reference")]
    [InlineData("123", "12:09", "2026-12-03", "1234", "completed", null)]
    [InlineData("000124", "12:09", "2026-12-03", "1234", "completed", null)]
    public void Requires_exact_amount_date_destination_and_reference_or_minute(string? bankReference,
        string? time, string date, string? destination, string status, string? expected)
    {
        var receipt = new ReceiptReading(29500m, date, time, "000123", destination, "Ana María", status);
        var alert = new TransferAlertReading("direct", 29500m, new DateOnly(2026, 12, 3), 729,
            "1234", "Ana Maria Prueba", bankReference);
        Assert.Equal(expected, BankReconciliationRules.Match(receipt, 29500m, "1234", alert));
        Assert.Null(BankReconciliationRules.Match(receipt, 29000m, "1234", alert));
        Assert.True(BankReconciliationRules.NameMatches(receipt.Payer, alert.Payer));
    }

    [Theory]
    [InlineData("@TIENDA-TEST", null, "key", 729, "amountMinute")]
    [InlineData("tienda-test", null, "key", 729, "amountMinute")]
    [InlineData("@TIENDA-TESI", null, "key", 729, null)]
    [InlineData("@TIENDA-TEST", "4321", "key", 729, null)]
    [InlineData(null, "1234", "key", 729, null)]
    [InlineData("@TIENDA-TEST", null, "direct", 729, null)]
    [InlineData("@TIENDA-TEST", null, "qr", 729, null)]
    [InlineData("@TIENDA-TEST", null, "key", 730, null)]
    public void Only_the_configured_destination_key_matches_a_key_alert(string? key, string? destination,
        string format, short minute, string? expected)
    {
        var receipt = new ReceiptReading(29500m, "2026-12-03", "12:09", null, destination, null, "completed", key);
        var alert = new TransferAlertReading(format, 29500m, new DateOnly(2026, 12, 3), minute, "1234", "PAGADOR", null);
        Assert.Equal(expected, BankReconciliationRules.Match(receipt, 29500m, "1234", alert, "@tienda-test"));
        Assert.Null(BankReconciliationRules.Match(receipt, 29500m, "4321", alert, "@tienda-test"));
    }

    [Fact]
    public void Qr_matching_requires_the_same_configured_merchant_code_in_both_sources()
    {
        const string merchant = "0080372808";
        var alert = BankReconciliationRules.ParseAlert("Bancolombia: TIENDA, recibiste un pago de ANA MARIA PRUEBA " +
            "por $21,000.00 en tu cuenta *1234 conectada a la llave 0080372808, el 03/12/26 a las 12:09. Con código QR.");
        Assert.NotNull(alert);
        Assert.Equal(merchant, alert.DestinationCode);
        var receipt = new ReceiptReading(21000m, "2026-12-03", "12:09", null, null, null, "completed", merchant);
        Assert.Equal("amountMinute", BankReconciliationRules.Match(receipt, 21000m, "1234", alert, null, merchant));
        Assert.Null(BankReconciliationRules.Match(receipt, 21000m, "1234", alert with { DestinationCode = null }, null, merchant));
        Assert.Null(BankReconciliationRules.Match(receipt, 21000m, "1234", alert with { DestinationCode = "80372808" }, null, merchant));
        Assert.Null(BankReconciliationRules.Match(receipt with { DestinationLastFour = "4321" }, 21000m, "1234", alert, null, merchant));
        Assert.Equal(TransferMatchStage.OneMinute, BankReconciliationRules.Stage(receipt with { Time = "12:10" },
            21000m, "1234", alert, null, merchant));
    }

    [Fact]
    public void Staged_matching_reserves_exact_matches_before_assigning_the_remaining_alerts()
    {
        var day = new DateOnly(2026, 12, 3);
        var receipt = new ReceiptReading(25000m, "2026-12-03", "12:05", null, "1234", null, "completed");
        var exact = new TransferAlertReading("direct", 25000m, day, 725, "1234", "Ana María Pérez", null);
        var preceding = exact with { Minute = 723 };
        var matches = BankReconciliationRules.MatchInStages("1234",
            [new(11, 25000m, receipt with { Time = "12:04" }, null), new(10, 25000m, receipt, null)],
            [new(1, exact), new(2, preceding)]);
        Assert.Equal(new[] { new TransferMatch(10, 1, TransferMatchStage.ExactMinute),
            new TransferMatch(11, 2, TransferMatchStage.OneMinute) }, matches);

        var ambiguous = BankReconciliationRules.MatchInStages("1234",
            [new(10, 25000m, receipt, null), new(12, 25000m, receipt, null),
             new(11, 25000m, receipt with { Time = "12:04" }, null)], [new(1, exact)]);
        Assert.Empty(ambiguous);
    }

    [Theory]
    [InlineData("12:06", null, null, null, false, TransferMatchStage.OneMinute)]
    [InlineData("12:07", null, null, null, false, null)]
    [InlineData("12:07", "Ana María Pérez", null, null, false, TransferMatchStage.Payer)]
    [InlineData("12:08", "Ana Pérez", null, null, false, null)]
    [InlineData("12:09", "Ana María Pérez", null, null, false, null)]
    [InlineData("12:10", null, null, null, true, TransferMatchStage.SourceAccount)]
    [InlineData("12:11", null, null, null, true, null)]
    [InlineData(null, null, "001234", "001234", false, TransferMatchStage.Reference)]
    [InlineData("12:06", null, "001235", "001234", false, null)]
    [InlineData("12:11", null, "001234", "001234", false, null)]
    public void Staged_rules_require_corresponding_evidence_for_larger_time_differences(string? time, string? payer,
        string? receiptReference, string? alertReference, bool sameSource, TransferMatchStage? expected)
    {
        var source = BankReconciliationRules.HashSourceAccount("123 - 000499");
        var receipt = new ReceiptReading(25000m, "2026-12-03", time, receiptReference, "1234", payer, "completed",
            SourceAccountHash: sameSource ? source : null);
        var alert = new TransferAlertReading("direct", 25000m, new DateOnly(2026, 12, 3), 725, "1234", "ANA MARIA PEREZ",
            alertReference, source);
        Assert.Equal(expected, BankReconciliationRules.Stage(receipt, 25000m, "1234", alert, null));
        Assert.Null(BankReconciliationRules.Stage(receipt with { Date = "2026-12-04" }, 25000m, "1234", alert, null));
        Assert.Null(BankReconciliationRules.Stage(receipt with { DestinationLastFour = "4321" }, 25000m, "1234", alert, null));
        Assert.Null(BankReconciliationRules.HashSourceAccount("***4991"));
    }
}

public sealed class BankReconciliationPostgreSqlFactAttribute : FactAttribute
{
    public BankReconciliationPostgreSqlFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("FLOW_POSTGRES_TEST_CONNECTION")))
            Skip = "Requiere un servidor PostgreSQL aislado mediante FLOW_POSTGRES_TEST_CONNECTION.";
    }
}

public sealed class BankReconciliationPostgreSqlTests
{
    private static readonly DateTime Now = new(2026, 12, 3, 18, 0, 0, DateTimeKind.Utc);

    [BankReconciliationPostgreSqlFact]
    public async Task Observe_then_verify_unique_match_and_flag_late_same_minute_alert_without_reusing_evidence()
    {
        await using var database = await CreateDatabaseAsync();
        using var http = new HttpClient();
        await using var db = database.Context();
        await SeedAsync(db);
        var observed = Service(db, http, automatic: false);

        await observed.LinkAsync(10, 20, default);
        await StoreReadingAsync(db, 10);
        await observed.ProcessAsync(default);
        Assert.Equal("waitingAlert", (await observed.DetailAsync(10, default))!.Status);
        await AddAlertAsync(db, "wrong-minute", 728);
        await AddAlertAsync(db, "right-minute", 729);
        await WakeAsync(db);

        await observed.ProcessAsync(default);
        var proposal = (await observed.DetailAsync(10, default))!;
        Assert.Equal("proposed", proposal.Status);
        Assert.False(proposal.IsVerified);
        Assert.Single(proposal.Candidates, x => x.ExactMinute);

        var active = Service(db, http, automatic: true);
        await WakeAsync(db);
        await active.ProcessAsync(default);
        var verified = (await active.DetailAsync(10, default))!;
        Assert.True(verified.IsVerified);
        Assert.Equal("amountMinute", verified.Rule);
        Assert.Equal(Now, verified.VerifiedAt);

        await AddAlertAsync(db, "late-same-minute", 729);
        await WakeAsync(db);
        await active.ProcessAsync(default);
        Assert.Equal("conflict", (await active.DetailAsync(10, default))!.Status);
        await Assert.ThrowsAsync<BusinessException>(() => active.LinkAsync(11, 20, default));

        await db.BankPayments.Where(x => x.Id == 10).ExecuteUpdateAsync(set => set.SetProperty(x => x.IsVerified, false));
        var reopened = (await active.DetailAsync(10, default))!;
        Assert.False(reopened.IsVerified);
        Assert.True(reopened.RequiresManualConfirmation);
        Assert.Equal("pending", reopened.Status);
        await active.ProcessAsync(default);
        Assert.False((await active.DetailAsync(10, default))!.IsVerified);
        Assert.Contains(await db.Set<BankReconciliationAudit>().Select(x => x.Action).ToListAsync(), x => x == "conflict");
    }

    [BankReconciliationPostgreSqlFact]
    public async Task Unverifying_reuses_the_receipt_and_requires_a_new_decision_while_amount_changes_stay_blocked()
    {
        await using var database = await CreateDatabaseAsync();
        await using var db = database.Context();
        using var http = new HttpClient();
        await SeedAsync(db);
        var service = Service(db, http, automatic: true);
        await service.LinkAsync(10, 20, default);
        await StoreReadingAsync(db, 10);
        await AddAlertAsync(db, "reopen", 729);
        await service.ProcessAsync(default);
        Assert.True((await service.DetailAsync(10, default))!.IsVerified);

        await db.BankPayments.Where(x => x.Id == 10)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.IsVerified, false));
        var reopened = await db.Set<BankPaymentReceipt>().AsNoTracking().SingleAsync();
        Assert.True(reopened.RequiresManualConfirmation);
        Assert.False(reopened.AutoBlocked);
        Assert.NotNull(reopened.ReadingJson);
        Assert.Null(reopened.AlertId);

        await WakeAsync(db);
        await service.ProcessAsync(default);
        var proposal = (await service.DetailAsync(10, default))!;
        Assert.Equal("proposed", proposal.Status);
        Assert.False(proposal.IsVerified);
        await service.ConfirmAsync(10, Assert.Single(proposal.Candidates).Id, default);
        Assert.True((await service.DetailAsync(10, default))!.IsVerified);
        Assert.False((await db.Set<BankPaymentReceipt>().AsNoTracking().SingleAsync()).RequiresManualConfirmation);

        await db.BankPayments.Where(x => x.Id == 10)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.Amount, 30000m));
        var changed = await db.Set<BankPaymentReceipt>().AsNoTracking().SingleAsync();
        Assert.True(changed.AutoBlocked);
        Assert.False(changed.RequiresManualConfirmation);
        Assert.Equal("paymentChanged", changed.Status);
        Assert.False((await service.DetailAsync(10, default))!.IsVerified);
    }

    [BankReconciliationPostgreSqlFact]
    public async Task Batch_replaces_a_stale_assignment_only_when_the_current_amount_is_unique()
    {
        await using var database = await CreateDatabaseAsync();
        await using var db = database.Context();
        await SeedAsync(db);
        using var http = new HttpClient();
        var service = Service(db, http, automatic: true);
        var day = new DateOnly(2026, 12, 3);
        await db.Orders.Where(o => o.Id == 10).ExecuteUpdateAsync(s => s.SetProperty(o => o.Total, 29500));
        await db.BankPayments.Where(p => p.Id == 10).ExecuteUpdateAsync(s => s.SetProperty(p => p.Amount, 28500m));
        await service.LinkAsync(10, 20, default);
        await StoreReadingAsync(db, 10);
        await AddAlertAsync(db, "old", 850);
        var old = await db.Set<BankTransferAlert>().SingleAsync();
        old.Amount = 28500m;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await service.ConfirmAsync(10, old.Id, default);
        db.ChangeTracker.Clear();
        await db.BankPayments.Where(p => p.Id == 10).ExecuteUpdateAsync(s => s.SetProperty(p => p.Amount, 29500m));
        await AddAlertAsync(db, "current", 729);
        db.ChangeTracker.Clear();
        var candidate = Assert.Single((await service.DetailAsync(10, default))!.Candidates);
        await service.RequestRunAsync(1, day, default, confirmMatches: true, confirmAmountGroups: true);
        await service.ProcessAsync(default);
        Assert.False((await service.DetailAsync(10, default))!.IsVerified);
        Assert.Equal(old.Id, (await db.Set<BankPaymentReceipt>().SingleAsync()).AlertId);
        db.ChangeTracker.Clear();
        await db.BankPayments.Where(p => p.Id == 11).ExecuteUpdateAsync(s => s.SetProperty(p => p.Amount, 28500m));
        await service.RequestRunAsync(1, day, default, confirmMatches: true, confirmAmountGroups: true);
        await service.ProcessAsync(default);
        db.ChangeTracker.Clear();
        Assert.True((await service.DetailAsync(10, default))!.IsVerified);
        Assert.Equal(candidate.Id, (await db.Set<BankPaymentReceipt>().SingleAsync()).AlertId);
        Assert.Equal(old.Id, Assert.Single((await service.DetailAsync(11, default))!.Candidates).Id);
        Assert.True(await db.Set<BankReconciliationAudit>().AnyAsync(a => a.Action == "paymentChanged" && a.AlertId == old.Id));
    }

    [BankReconciliationPostgreSqlFact]
    public async Task Cashier_can_assign_a_changed_payment_using_its_current_amount_without_automatic_verification()
    {
        await using var database = await CreateDatabaseAsync();
        await using var db = database.Context();
        await SeedAsync(db);
        using var http = new HttpClient();
        var cashier = Service(db, http, automatic: true);
        await cashier.LinkAsync(10, 20, default);
        await StoreReadingAsync(db, 10);
        await AddAlertAsync(db, "previous-amount", 729);
        await db.BankPayments.Where(p => p.Id == 10)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Amount, 70300m));
        db.Set<BankTransferAlert>().Add(new BankTransferAlert
        {
            MessageKey = "current-amount",
            Format = "direct",
            Account = "1234",
            Amount = 70300m,
            OperationDate = new DateOnly(2026, 12, 3),
            Minute = 1001,
            Payer = "PAGADOR DE PRUEBA"
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await cashier.ProcessAsync(default);
        var detail = (await cashier.DetailAsync(10, default))!;
        Assert.Equal("paymentChanged", detail.Status);
        Assert.False(detail.IsVerified);
        var candidate = Assert.Single(detail.Candidates);
        Assert.Equal(70300m, candidate.Amount);
        var previous = await db.Set<BankTransferAlert>().SingleAsync(a => a.MessageKey == "previous-amount");
        await Assert.ThrowsAsync<BusinessException>(() => cashier.ConfirmAsync(10, previous.Id, default));

        await cashier.ConfirmAsync(10, candidate.Id, default);
        db.ChangeTracker.Clear();
        var verified = (await cashier.DetailAsync(10, default))!;
        Assert.True(verified.IsVerified);
        Assert.Equal("manual", verified.Rule);
        var receipt = await db.Set<BankPaymentReceipt>().AsNoTracking().SingleAsync();
        Assert.False(receipt.AutoBlocked);
        Assert.Equal(20, receipt.MessageId);
        Assert.Equal(candidate.Id, receipt.AlertId);
        Assert.Contains(await db.Set<BankReconciliationAudit>().AsNoTracking().ToListAsync(),
            a => a.Action == "manual" && a.UserId == 1 && a.AlertId == candidate.Id);
    }

    [BankReconciliationPostgreSqlFact]
    public async Task Changed_payment_candidates_use_the_current_bank_and_payment_date_instead_of_the_old_receipt()
    {
        await using var database = await CreateDatabaseAsync();
        await using var db = database.Context();
        await SeedAsync(db);
        using var http = new HttpClient();
        var cashier = Service(db, http, automatic: false);
        await cashier.LinkAsync(10, 20, default);
        var day = new DateOnly(2026, 12, 3);
        var oldReading = JsonSerializer.Serialize(new ReceiptReading(29500m, "2026-12-02", "12:09", null,
            "1234", "Ana María", "completed"));
        await db.Set<BankPaymentReceipt>().ExecuteUpdateAsync(s => s.SetProperty(r => r.ReadingJson, oldReading));
        db.Banks.Add(new Bank { Id = 2, BranchId = 1, Name = "Otra cuenta", Type = BankType.Normal });
        await db.SaveChangesAsync();
        await db.BankPayments.Where(p => p.Id == 10).ExecuteUpdateAsync(s => s.SetProperty(p => p.BankId, 2));
        await AddAlertAsync(db, "previous-bank", 729);
        db.Set<BankTransferAlert>().AddRange(
            new BankTransferAlert
            {
                MessageKey = "current-bank",
                Format = "direct",
                Account = "4321",
                Amount = 29500m,
                OperationDate = day,
                Minute = 729,
                Payer = "Ana Maria Prueba"
            },
            new BankTransferAlert
            {
                MessageKey = "previous-receipt-date",
                Format = "direct",
                Account = "4321",
                Amount = 29500m,
                OperationDate = day.AddDays(-1),
                Minute = 729,
                Payer = "Ana Maria Prueba"
            });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var detail = (await cashier.DetailAsync(10, default))!;
        var candidate = Assert.Single(detail.Candidates);
        var currentAlert = await db.Set<BankTransferAlert>().SingleAsync(a => a.MessageKey == "current-bank");
        Assert.Equal(currentAlert.Id, candidate.Id);
        foreach (var rejected in await db.Set<BankTransferAlert>().Where(a => a.Id != candidate.Id).ToListAsync())
            await Assert.ThrowsAsync<BusinessException>(() => cashier.ConfirmAsync(10, rejected.Id, default));
        await cashier.ConfirmAsync(10, candidate.Id, default);
        Assert.True((await cashier.DetailAsync(10, default))!.IsVerified);
    }

    [BankReconciliationPostgreSqlFact]
    public async Task Changed_payment_confirmation_rechecks_current_amount_bank_eligibility_and_alert_ownership()
    {
        await using var database = await CreateDatabaseAsync();
        await using var db = database.Context();
        await SeedAsync(db);
        using var http = new HttpClient();
        var cashier = Service(db, http, automatic: false);
        await cashier.LinkAsync(10, 20, default);
        await StoreReadingAsync(db, 10);
        await db.BankPayments.Where(p => p.Id == 10).ExecuteUpdateAsync(s => s.SetProperty(p => p.Amount, 30000m));
        await db.BankPayments.Where(p => p.Id == 10).ExecuteUpdateAsync(s => s.SetProperty(p => p.Amount, 29500m));
        await AddAlertAsync(db, "available", 729);
        db.Banks.Add(new Bank { Id = 2, BranchId = 1, Name = "Otra cuenta", Type = BankType.Normal });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var candidate = Assert.Single((await cashier.DetailAsync(10, default))!.Candidates);

        await db.BankPayments.Where(p => p.Id == 10).ExecuteUpdateAsync(s => s.SetProperty(p => p.Amount, 30000m));
        await AssertRejectedAsync();
        await db.BankPayments.Where(p => p.Id == 10)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Amount, 29500m).SetProperty(p => p.BankId, 2));
        await AssertRejectedAsync();
        await db.BankPayments.Where(p => p.Id == 10).ExecuteUpdateAsync(s => s.SetProperty(p => p.BankId, 1));
        await db.Orders.Where(o => o.Id == 10).ExecuteUpdateAsync(s => s.SetProperty(o => o.Status, OrderStatus.Cancelled));
        await AssertRejectedAsync();
        await db.Orders.Where(o => o.Id == 10).ExecuteUpdateAsync(s => s.SetProperty(o => o.Status, OrderStatus.Taken));
        await db.Banks.Where(b => b.Id == 1).ExecuteUpdateAsync(s => s.SetProperty(b => b.Active, false));
        await AssertRejectedAsync();
        await db.Banks.Where(b => b.Id == 1).ExecuteUpdateAsync(s => s.SetProperty(b => b.Active, true));
        db.ChangeTracker.Clear();
        await cashier.ConfirmAsync(11, candidate.Id, default);
        await AssertRejectedAsync();
        Assert.False(await db.BankPayments.Where(p => p.Id == 10).Select(p => p.IsVerified).SingleAsync());
        Assert.Single(await db.Set<BankPaymentReceipt>().Where(r => r.AlertId == candidate.Id).ToListAsync());

        async Task AssertRejectedAsync()
        {
            db.ChangeTracker.Clear();
            await Assert.ThrowsAsync<BusinessException>(() => cashier.ConfirmAsync(10, candidate.Id, default));
        }
    }

    [BankReconciliationPostgreSqlFact]
    public async Task Same_minute_collision_stays_open_and_concurrent_manual_claims_use_an_alert_once()
    {
        await using var database = await CreateDatabaseAsync();
        using var http = new HttpClient();
        await using var db = database.Context();
        await SeedAsync(db);
        var service = Service(db, http, automatic: true);
        await service.LinkAsync(10, 20, default);
        await service.LinkAsync(11, 21, default);
        await StoreReadingAsync(db, 10);
        await StoreReadingAsync(db, 11);
        await AddAlertAsync(db, "one", 729);
        await AddAlertAsync(db, "two", 729, payer: "Otra Persona Distinta");
        await service.ProcessAsync(default);

        var review = (await service.DetailAsync(10, default))!;
        Assert.Equal("conflict", review.Status);
        Assert.False(review.IsVerified);
        Assert.Equal(2, review.Candidates.Count);
        var chosen = Assert.Single(review.Candidates, x => x.NameMatch);

        async Task<bool> TryConfirmAsync(int paymentId)
        {
            await using var concurrentDb = database.Context();
            try
            {
                await Service(concurrentDb, http, automatic: false).ConfirmAsync(paymentId, chosen.Id, default);
                return true;
            }
            catch (BusinessException) { return false; }
        }

        var attempts = await Task.WhenAll(TryConfirmAsync(10), TryConfirmAsync(11));
        Assert.Single(attempts, x => x);
        db.ChangeTracker.Clear();
        var used = await db.Set<BankPaymentReceipt>().SingleAsync(x => x.AlertId == chosen.Id);
        var discardId = used.BankPaymentId;
        await db.BankPayments.Where(x => x.Id == discardId).ExecuteDeleteAsync();
        db.ChangeTracker.Clear();
        Assert.Equal("paymentDeleted", (await db.Set<BankPaymentReceipt>().SingleAsync(x => x.AlertId == chosen.Id)).Status);
        var other = (await service.DetailAsync(discardId == 10 ? 11 : 10, default))!;
        Assert.DoesNotContain(other.Candidates, x => x.Id == chosen.Id);
    }

    [BankReconciliationPostgreSqlFact]
    public async Task Unassigned_alert_can_verify_a_payment_without_a_photo_and_becomes_unavailable_to_other_orders()
    {
        await using var database = await CreateDatabaseAsync();
        await using var db = database.Context();
        await SeedAsync(db);
        using var http = new HttpClient();
        var service = Service(db, http, automatic: true);
        var day = new DateOnly(2026, 12, 3);
        await AddAlertAsync(db, "free-same-value", 745);
        db.Set<BankTransferAlert>().AddRange(
            new BankTransferAlert { MessageKey = "different-value", Format = "direct", Account = "1234", Amount = 12000m,
                OperationDate = day, Minute = 745, Payer = "OTRO PAGADOR" },
            new BankTransferAlert { MessageKey = "different-date", Format = "direct", Account = "1234", Amount = 29500m,
                OperationDate = day.AddDays(-1), Minute = 745, Payer = "OTRO PAGADOR" },
            new BankTransferAlert { MessageKey = "different-account", Format = "direct", Account = "4321", Amount = 29500m,
                OperationDate = day, Minute = 745, Payer = "OTRO PAGADOR" });
        await db.SaveChangesAsync();

        var detail = (await service.DetailAsync(10, default))!;
        Assert.Null(detail.MessageId);
        var candidate = Assert.Single(detail.Candidates);
        Assert.Equal("12:25", candidate.Time);
        Assert.Equal(2, (await service.ListUnassignedAsync(1, day, 1, default)).TotalCount);
        var wrongAmount = await db.Set<BankTransferAlert>().SingleAsync(x => x.MessageKey == "different-value");
        await Assert.ThrowsAsync<BusinessException>(() => service.ConfirmAsync(10, wrongAmount.Id, default));

        await service.ConfirmAsync(10, candidate.Id, default);
        await service.ConfirmAsync(10, candidate.Id, default);
        Assert.True((await service.DetailAsync(10, default))!.IsVerified);
        Assert.Empty((await service.DetailAsync(11, default))!.Candidates);
        await Assert.ThrowsAsync<BusinessException>(() => service.ConfirmAsync(11, candidate.Id, default));
        Assert.Single((await service.ListUnassignedAsync(1, day, 1, default)).Items);
        var assignment = Assert.Single(await db.Set<BankReconciliationAudit>().AsNoTracking().ToListAsync());
        Assert.Equal("manual", assignment.Action);
        Assert.Equal(candidate.Id, assignment.AlertId);
        Assert.Equal(1, assignment.UserId);
        Assert.Null(assignment.MessageId);

        await db.BankPayments.Where(x => x.Id == 10).ExecuteUpdateAsync(s => s.SetProperty(x => x.IsVerified, false));
        db.ChangeTracker.Clear();
        Assert.Equal("missingReceipt", (await service.DetailAsync(10, default))!.Status);
        Assert.Equal(candidate.Id, Assert.Single((await service.DetailAsync(11, default))!.Candidates).Id);
        await db.Orders.Where(x => x.Id == 10).ExecuteUpdateAsync(s => s.SetProperty(x => x.CreatedAt, Now.AddMinutes(-20)));
        await db.Orders.Where(x => x.Id == 11).ExecuteUpdateAsync(s => s.SetProperty(x => x.WhatsAppConversationId, (int?)null));
        await db.WhatsAppMessages.Where(x => x.Id == 21).ExecuteDeleteAsync();
        await service.ProcessAsync(default);
        var receipt = Assert.Single(await db.Set<BankPaymentReceipt>().AsNoTracking().ToListAsync());
        Assert.Equal(20, receipt.MessageId);
        Assert.True(receipt.RequiresManualConfirmation);
        Assert.False((await service.DetailAsync(10, default))!.IsVerified);
    }

    [BankReconciliationPostgreSqlFact]
    public async Task Processing_a_day_confirms_its_unique_matches_in_the_worker_after_the_request_ends()
    {
        await using var database = await CreateDatabaseAsync();
        await using var db = database.Context();
        using var http = new HttpClient();
        await SeedAsync(db);
        var service = Service(db, http, automatic: false);
        await service.LinkAsync(10, 20, default);
        await StoreReadingAsync(db, 10);
        await AddAlertAsync(db, "batch-match", 729);
        var day = new DateOnly(2026, 12, 3);
        Assert.False((await service.GetRunAsync(1, day, default)).Confirming);
        Assert.True((await service.RequestRunAsync(1, day, default, confirmMatches: true)).Confirming);
        await service.RequestRunAsync(1, day, default, confirmMatches: true);
        Assert.Single(await db.Set<BankReconciliationRun>().ToListAsync());

        await using var workerDb = database.Context();
        var worker = Service(workerDb, http, automatic: false);
        await worker.ProcessAsync(default);
        await worker.ProcessAsync(default);

        var status = await service.GetRunAsync(1, day, default);
        Assert.False(status.Confirming);
        Assert.Equal([10], status.PaymentIds["verified"]);
        var audit = Assert.Single(await db.Set<BankReconciliationAudit>().Where(x => x.Action == "batchConfirmed").ToListAsync());
        Assert.Equal(1, audit.UserId);
    }

    [BankReconciliationPostgreSqlFact]
    public async Task Processing_balanced_amount_groups_also_confirms_a_unique_partial_payment()
    {
        await using var database = await CreateDatabaseAsync();
        await using var db = database.Context();
        using var http = new HttpClient();
        await SeedAsync(db);
        var service = Service(db, http, automatic: false);
        var day = new DateOnly(2026, 12, 3);
        var orders = new (int Id, int Total, decimal Amount, bool Verified)[]
        {
            (20, 20000, 20000, false), (21, 20000, 20000, false), (22, 20000, 20000, false),
            (23, 5000, 5000, false), (24, 30000, 30000, false), (25, 30000, 30000, false),
            (26, 45000, 25000, false), (27, 18000, 18000, true), (28, 18000, 18000, false),
            (29, 13000, 13000, false), (30, 13000, 13000, false), (31, 8000, 8000, false),
            (32, 45000, 27000, false), (33, 27000, 27000, false)
        };
        foreach (var order in orders)
        {
            db.Orders.Add(new Order { Id = order.Id, BranchId = 1, TakenById = 1, Total = order.Total,
                Type = OrderType.Delivery, Status = OrderStatus.Delivered, StatusTimes = "{}" });
            db.BankPayments.Add(new BankPayment { Id = order.Id, BankId = 1, OrderId = order.Id,
                Amount = order.Amount, IsVerified = order.Verified, CreatedAt = Now });
        }
        var notices = new (decimal Amount, short Minute)[]
        {
            (20000, 721), (20000, 724), (20000, 726), (5000, 725), (30000, 727),
            (25000, 728), (18000, 729), (13000, 731), (13000, 731), (8000, 733), (8000, 737),
            (27000, 740), (27000, 743)
        };
        for (var i = 0; i < notices.Length; i++)
            db.Set<BankTransferAlert>().Add(new BankTransferAlert { MessageKey = $"group-{i}", Format = "direct",
                Account = "1234", Amount = notices[i].Amount, OperationDate = day, Minute = notices[i].Minute });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var queued = await service.RequestRunAsync(1, day, default, confirmMatches: true, confirmAmountGroups: true);
        Assert.Equal(1, queued.CompletedStages);
        Assert.Equal(Now, queued.RequestedAt);
        await db.Set<BankReconciliationMailbox>().ExecuteUpdateAsync(s => s.SetProperty(x => x.IsCaughtUp, false));
        await using var workerDb = database.Context();
        var worker = Service(workerDb, http, automatic: false);
        Assert.Empty(await worker.ProcessAsync(default));
        Assert.Empty(await worker.ProcessAsync(default));
        var waiting = await service.GetRunAsync(1, day, default);
        Assert.True(waiting.Confirming);
        Assert.True(waiting.WaitingForOutlook);
        Assert.Equal(3, waiting.CompletedStages);
        await db.Set<BankReconciliationMailbox>().ExecuteUpdateAsync(s => s.SetProperty(x => x.IsCaughtUp, true));
        var changes = await worker.ProcessAsync(default);
        Assert.Equal([20, 21, 22, 23, 26], changes.Select(x => x.OrderId).Order().ToArray());
        Assert.Empty(await worker.ProcessAsync(default));
        var status = await service.GetRunAsync(1, day, default);
        Assert.False(status.Confirming);
        Assert.False(status.WaitingForOutlook);
        Assert.Equal(6, status.CompletedStages);
        Assert.Equal([20, 21, 22, 23, 26, 27], status.PaymentIds["verified"]);
        var audit = await db.Set<BankReconciliationAudit>().Where(x => x.Action == "manualAmountGroup")
            .OrderBy(x => x.BankPaymentId).ToListAsync();
        Assert.Equal([20, 21, 22, 23, 26], audit.Select(x => x.BankPaymentId).ToArray());
        Assert.Equal(5, audit.Select(x => x.AlertId).Distinct().Count());
        Assert.All(audit, x => Assert.Equal(1, x.UserId));
        Assert.Equal(8, (await service.ListUnassignedAsync(1, day, 1, default)).TotalCount);
    }

    [BankReconciliationPostgreSqlFact]
    public async Task Reservation_payments_use_the_transfer_day_and_only_unique_amount_pairs_are_confirmed()
    {
        await using var database = await CreateDatabaseAsync();
        await using var db = database.Context();
        using var http = new HttpClient();
        await SeedAsync(db);
        var service = Service(db, http, automatic: false);
        var day = new DateOnly(2026, 12, 3);
        var orders = new (int Id, int Total, decimal Amount, bool Linked, DateTime ReceivedAt, DateTime PaymentCreatedAt, OrderType Type, OrderStatus Status)[]
        {
            (40, 153000, 153000, false, Now, Now, OrderType.Reservation, OrderStatus.Taken),
            (41, 290000, 100000, true, Now, Now.AddDays(1), OrderType.Reservation, OrderStatus.Taken),
            (42, 80000, 80000, true, Now.AddDays(-1), Now, OrderType.Reservation, OrderStatus.Taken),
            (43, 45000, 45000, false, Now, Now, OrderType.Reservation, OrderStatus.Taken),
            (44, 45000, 45000, false, Now, Now, OrderType.Onsite, OrderStatus.Taken),
            (45, 65000, 65000, false, Now, Now, OrderType.Reservation, OrderStatus.Cancelled),
            (46, 72000, 72000, false, Now, Now, OrderType.Reservation, OrderStatus.Taken)
        };
        foreach (var entry in orders)
        {
            db.Orders.Add(new Order { Id = entry.Id, BranchId = 1, TakenById = 1, Total = entry.Total,
                Type = entry.Type, Status = entry.Status, StatusTimes = "{}", CreatedAt = Now.AddDays(-2),
                ReservedFor = entry.Type == OrderType.Reservation ? Now.AddDays(2) : null });
            var depositId = entry.Linked ? entry.Id + 100 : (int?)null;
            if (depositId.HasValue)
                db.ReservationDeposits.Add(new ReservationDeposit { Id = depositId.Value, OrderId = entry.Id,
                    BranchId = 1, BankId = 1, Amount = entry.Amount, ReceivedAt = entry.ReceivedAt, ReceivedById = 1 });
            db.BankPayments.Add(new BankPayment { Id = entry.Id, BankId = 1, OrderId = entry.Id,
                Amount = entry.Amount, CreatedAt = entry.PaymentCreatedAt, SourceReservationDepositId = depositId });
        }
        var amounts = new[] { 153000m, 100000m, 80000m, 45000m, 45000m, 65000m, 72000m };
        for (var i = 0; i < amounts.Length; i++)
            db.Set<BankTransferAlert>().Add(new BankTransferAlert { MessageKey = $"reserve-{i}", Format = "direct",
                Account = "1234", Amount = amounts[i], OperationDate = day, Minute = (short)(720 + i) });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var pending = await service.GetRunAsync(1, day, default);
        Assert.Contains(40, pending.PaymentIds["pending"]);
        Assert.Contains(41, pending.PaymentIds["pending"]);
        Assert.DoesNotContain(42, pending.PaymentIds["pending"]);
        Assert.DoesNotContain(45, pending.PaymentIds["pending"]);

        var orderRepository = new SenorArroz.Infrastructure.Repositories.OrderRepository(db, new TestClock(), TestTenantContext.Default);
        var from = Now.Date.AddHours(5);
        var to = from.AddDays(1).AddTicks(-1);
        var matching = await orderRepository.SearchOrdersAsync(branchId: 1, bankId: 1, fromDate: from, toDate: to,
            transferVerificationMode: true, transferMatchAmount: 100000m);
        Assert.Equal(41, Assert.Single(matching.Items).Id);
        matching = await orderRepository.SearchOrdersAsync(branchId: 1, bankId: 1, fromDate: from, toDate: to,
            transferVerificationMode: true, transferMatchAmount: 80000m);
        Assert.Empty(matching.Items);
        Assert.Equal(100000m, Assert.Single((await service.DetailAsync(41, default))!.Candidates).Amount);
        Assert.Empty((await service.DetailAsync(42, default))!.Candidates);
        Assert.Empty((await service.DetailAsync(45, default))!.Candidates);

        var manual = Assert.Single((await service.DetailAsync(46, default))!.Candidates);
        await service.ConfirmAsync(46, manual.Id, default);
        await service.RequestRunAsync(1, day, default, confirmMatches: true, confirmAmountGroups: true);
        await service.ProcessAsync(default);
        await service.ProcessAsync(default);

        var result = await service.GetRunAsync(1, day, default);
        Assert.False(result.Confirming);
        Assert.Equal([40, 41, 46], result.PaymentIds["verified"]);
        Assert.Contains(43, result.PaymentIds["pending"]);
        Assert.Contains(44, result.PaymentIds["pending"]);
        Assert.Equal(4, (await service.ListUnassignedAsync(1, day, 1, default)).TotalCount);
        Assert.Equal(2, await db.Set<BankReconciliationAudit>().CountAsync(a => a.Action == "manualAmountGroup"));
        Assert.Equal(2, await db.ReservationDeposits.CountAsync());

        var payments = new SenorArroz.Infrastructure.Repositories.BankPaymentRepository(db);
        Assert.Equal(3, (await payments.GetPagedAsync(bankId: 1, verified: true, fromDate: from, toDate: to)).TotalCount);
        Assert.Equal(3, await payments.UnverifyPaymentsForBankInPeriodAsync(1, from, to));
        Assert.Empty((await service.GetRunAsync(1, day, default)).PaymentIds["verified"]);
    }

    [BankReconciliationPostgreSqlFact]
    public async Task Processing_a_day_uses_readable_fields_when_a_direct_receipt_status_is_unreadable()
    {
        await using var database = await CreateDatabaseAsync();
        await using var db = database.Context();
        using var http = new HttpClient();
        await SeedAsync(db);
        var day = new DateOnly(2026, 12, 3);
        var payments = new (int Id, decimal Amount, string Time, string Destination, string Status, bool Blocked)[]
        {
            (10, 29500, "12:09", "1234", "unreadable", false),
            (11, 29500, "12:32", "1234", "unreadable", false),
            (12, 45000, "12:09", "1234", "unreadable", false),
            (13, 35000, "12:09", "4321", "unreadable", false),
            (14, 36000, "12:09", "1234", "pending", false),
            (15, 37000, "12:09", "1234", "unreadable", false),
            (16, 38000, "12:09", "1234", "unreadable", true),
            (17, 50000, "12:09", "1234", "unreadable", false),
            (18, 50000, "12:09", "1234", "unreadable", false)
        };
        foreach (var item in payments)
        {
            if (item.Id > 11)
            {
                db.Orders.Add(new Order { Id = item.Id, BranchId = 1, TakenById = 1, Total = (int)item.Amount,
                    WhatsAppConversationId = 1, Type = OrderType.Delivery, Status = OrderStatus.Delivered, StatusTimes = "{}" });
                db.BankPayments.Add(new BankPayment { Id = item.Id, BankId = 1, OrderId = item.Id,
                    Amount = item.Amount, CreatedAt = Now });
            }
            db.WhatsAppMessages.Add(new WhatsAppMessage { Id = item.Id + 100, ConversationId = 1,
                Type = WhatsAppMessageType.Image, Direction = WhatsAppMessageDirection.Inbound, Timestamp = Now });
            db.Set<BankPaymentReceipt>().Add(new BankPaymentReceipt { BankPaymentId = item.Id,
                MessageId = item.Id + 100, ConversationId = 1, Status = "pending", NextCheckAt = Now, AutoBlocked = item.Blocked,
                ReadingJson = JsonSerializer.Serialize(new ReceiptReading(item.Amount, "2026-12-03", item.Time,
                    null, item.Destination, null, item.Status)) });
        }
        var alerts = new (decimal Amount, short Minute)[]
        {
            (29500, 729), (29500, 752), (29500, 795), (45000, 729), (45000, 730),
            (35000, 729), (36000, 729), (37000, 730), (38000, 729), (50000, 729), (50000, 780)
        };
        for (var i = 0; i < alerts.Length; i++)
            db.Set<BankTransferAlert>().Add(new BankTransferAlert { MessageKey = $"unreadable-{i}", Format = "direct",
                Account = "1234", Amount = alerts[i].Amount, OperationDate = day, Minute = alerts[i].Minute });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var service = Service(db, http, automatic: true, staged: true);
        await service.ProcessAsync(default);
        Assert.Empty((await service.GetRunAsync(1, day, default)).PaymentIds["verified"]);
        await service.RequestRunAsync(1, day, default, confirmMatches: true, confirmAmountGroups: true);
        var changes = await service.ProcessAsync(default);
        Assert.Equal([10, 11, 15], changes.Select(x => x.OrderId).Order().ToArray());
        Assert.Empty(await service.ProcessAsync(default));
        var result = await service.GetRunAsync(1, day, default);
        Assert.False(result.Confirming);
        Assert.Equal([10, 11, 15], result.PaymentIds["verified"]);
        var minutes = await (from audit in db.Set<BankReconciliationAudit>()
            join alert in db.Set<BankTransferAlert>() on audit.AlertId equals alert.Id
            where audit.Action == "manualAmountGroup"
            orderby audit.BankPaymentId
            select alert.Minute).ToArrayAsync();
        Assert.Equal<short>([729, 752, 730], minutes);
    }

    [BankReconciliationPostgreSqlFact]
    public async Task Administrator_can_reconfirm_reopened_amount_groups_without_overriding_an_inconsistent_receipt()
    {
        await using var database = await CreateDatabaseAsync();
        await using var db = database.Context();
        using var http = new HttpClient();
        await SeedAsync(db);
        var day = new DateOnly(2026, 12, 3);
        var cashier = Service(db, http, automatic: false, staged: true);
        var admin = Service(db, http, automatic: false, staged: true, role: "admin");
        await db.Orders.Where(o => o.Id == 10).ExecuteUpdateAsync(s => s.SetProperty(o => o.Total, 29500));
        await db.Orders.Where(o => o.Id == 11).ExecuteUpdateAsync(s => s.SetProperty(o => o.Total, 43000));
        await db.BankPayments.Where(p => p.Id == 11).ExecuteUpdateAsync(s => s.SetProperty(p => p.Amount, 43000m));
        db.Orders.Add(new Order { Id = 12, BranchId = 1, TakenById = 1, Total = 48000,
            Type = OrderType.Delivery, Status = OrderStatus.Delivered, StatusTimes = "{}" });
        db.BankPayments.Add(new BankPayment { Id = 12, BankId = 1, OrderId = 12, Amount = 48000m, CreatedAt = Now });
        await db.SaveChangesAsync();

        await admin.LinkAsync(10, 20, default);
        await StoreReadingAsync(db, 10);
        await admin.LinkAsync(11, 21, default);
        await StoreReadingAsync(db, 11);
        db.Set<BankPaymentReceipt>().Add(new BankPaymentReceipt { BankPaymentId = 12,
            RequiresManualConfirmation = true, NextCheckAt = Now });
        db.Set<BankTransferAlert>().AddRange(
            new BankTransferAlert { MessageKey = "mismatch", Format = "direct", Account = "1234",
                Amount = 43000m, OperationDate = day, Minute = 727 },
            new BankTransferAlert { MessageKey = "reopened-no-photo", Format = "direct", Account = "1234",
                Amount = 48000m, OperationDate = day, Minute = 731 });
        await AddAlertAsync(db, "reopened-one-minute", 730);
        await db.Set<BankPaymentReceipt>().Where(x => x.BankPaymentId == 10 || x.BankPaymentId == 11)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.RequiresManualConfirmation, true));
        db.ChangeTracker.Clear();

        await cashier.RequestRunAsync(1, day, default, confirmMatches: true, confirmAmountGroups: true);
        await using var workerDb = database.Context();
        var worker = Service(workerDb, http, automatic: false, staged: true);
        await worker.ProcessAsync(default);
        Assert.Empty((await cashier.GetRunAsync(1, day, default)).PaymentIds["verified"]);
        Assert.Equal("amountOneMinute", (await cashier.DetailAsync(10, default))!.Rule);

        db.ChangeTracker.Clear();
        await admin.RequestRunAsync(1, day, default, confirmMatches: true, confirmAmountGroups: true);
        await worker.ProcessAsync(default);
        var status = await admin.GetRunAsync(1, day, default);
        Assert.Equal([10, 12], status.PaymentIds["verified"]);
        Assert.Equal("amountMismatch", (await admin.DetailAsync(11, default))!.Status);
        Assert.Equal(1, (await admin.ListUnassignedAsync(1, day, 1, default)).TotalCount);
        Assert.Equal(2, await db.Set<BankReconciliationAudit>().CountAsync(x => x.Action == "manualAmountGroup"));
    }

    [BankReconciliationPostgreSqlFact]
    public async Task Confirming_ready_transfers_rechecks_conflicts_and_only_verified_rows_enter_the_verified_filter()
    {
        await using var database = await CreateDatabaseAsync();
        await using var db = database.Context();
        using var http = new HttpClient();
        await SeedAsync(db);
        var service = Service(db, http, automatic: false);
        await service.LinkAsync(10, 20, default);
        await StoreReadingAsync(db, 10);
        await AddAlertAsync(db, "match", 729);
        var day = new DateOnly(2026, 12, 3);
        await service.RequestRunAsync(1, day, default);
        await service.ProcessAsync(default);

        var ready = (await service.GetRunAsync(1, day, default))!;
        Assert.Equal(new[] { 10 }, ready.PaymentIds["ready"]);
        Assert.Empty(ready.PaymentIds["verified"]);
        await AddAlertAsync(db, "lateCollision", 729);
        var rejected = await service.ConfirmRunAsync(1, day, [10, 11], default);
        Assert.Equal(0, rejected.Result.Confirmed);
        Assert.Equal(2, rejected.Result.Skipped);
        Assert.Equal(new[] { 10 }, rejected.Result.Run.PaymentIds["review"]);

        await db.Set<BankTransferAlert>().Where(x => x.MessageKey == "lateCollision").ExecuteDeleteAsync();
        await WakeAsync(db);
        await service.ProcessAsync(default);
        var confirmed = await service.ConfirmRunAsync(1, day, [10, 10, 11], default);
        Assert.Equal(1, confirmed.Result.Confirmed);
        Assert.Equal(1, confirmed.Result.Skipped);
        Assert.Equal(new[] { 10 }, confirmed.Result.Run.PaymentIds["verified"]);
        Assert.True(await db.Set<BankReconciliationAudit>().AnyAsync(x => x.Action == "batchConfirmed" && x.UserId == 1));

        var repository = new SenorArroz.Infrastructure.Repositories.OrderRepository(db, new TestClock(), TestTenantContext.Default);
        var filtered = await repository.SearchOrdersAsync(branchId: 1, fromDate: Now.Date,
            toDate: Now.Date.AddDays(1), bankId: 1, transferVerificationMode: true, pageSize: 1,
            transferPaymentIds: confirmed.Result.Run.PaymentIds["verified"]);
        Assert.Equal(10, Assert.Single(filtered.Items).Id);
        Assert.Equal(1, filtered.TotalCount);
    }



    [BankReconciliationPostgreSqlFact]
    public async Task Graph_sync_alone_replays_duplicates_and_ignores_a_failed_authentication_header()
    {
        await using var database = await CreateDatabaseAsync();
        await using var db = database.Context();
        await SeedAsync(db);
        var oldQrKey = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes("old-qr-alert")));
        db.Set<BankTransferAlert>().Add(new BankTransferAlert { MessageKey = oldQrKey, Format = "qr", Account = "1234",
            Amount = 21000m, OperationDate = new DateOnly(2026, 12, 3), Minute = 729, Payer = "ANA PRUEBA" });
        await db.SaveChangesAsync();
        var settings = Options.Create(new BankReconciliationOptions
        {
            ClientId = "test-app", ClientSecret = "test-secret", PublicBaseUrl = "https://pos.example.test",
            Tenants = new() { [1] = new()
            {
                OutlookSyncEnabled = true, FolderId = "bank-folder", ClientState = new string('x', 40),
                MailboxAddress = "cash@example.test", Banks = new() { [1] = new() { LastFour = "1234", QrMerchantCode = "0080372808" } }
            } }
        });
        using var http = new HttpClient(new GraphFixture());
        var secretConfig = new Microsoft.Extensions.Configuration.ConfigurationManager
            { ["Integrations:EncryptionKey"] = "test-only-randomized-integration-secret" };
        var outlook = new OutlookBankAlerts(http, db, TestTenantContext.Default,
            new IntegrationSecretProtector(secretConfig), settings, new TestClock());
        Assert.False(await outlook.IsConnectedAsync(default));
        var authorizationUrl = await outlook.BeginAsync(default);
        Assert.NotNull(authorizationUrl);
        var state = new Uri(authorizationUrl).Query.Split('&').Single(x => x.StartsWith("state="))[6..];
        Assert.True(await outlook.CompleteAsync(state, "one-time-code", default));
        Assert.True(await outlook.IsConnectedAsync(default));
        Assert.False(await outlook.CompleteAsync(state, "one-time-code", default));

        db.ChangeTracker.Clear();
        await outlook.SynchronizeAsync(default);
        var alerts = await db.Set<BankTransferAlert>().AsNoTracking().ToListAsync();
        Assert.Equal(2, alerts.Count);
        Assert.Equal("0080372808", Assert.Single(alerts, x => x.Format == "qr").DestinationCode);
        var mailbox = await db.Set<BankReconciliationMailbox>().AsNoTracking().SingleAsync();
        Assert.True(mailbox.IsCaughtUp);
        Assert.NotNull(mailbox.DeltaLink);
        Assert.DoesNotContain("refresh-fixture", mailbox.ProtectedRefreshToken!);

        using var forged = JsonDocument.Parse("""{"value":[{"subscriptionId":"subscription-1","clientState":"invalid"}]}""");
        Assert.False(await outlook.SignalAsync(forged.RootElement, default));
        using var notification = JsonDocument.Parse(JsonSerializer.Serialize(new { value = new[]
        {
            new { subscriptionId = "subscription-1", clientState = new string('x', 40) }
        } }));
        Assert.True(await outlook.SignalAsync(notification.RootElement, default));
        db.ChangeTracker.Clear();
        await outlook.SynchronizeAsync(default);
        Assert.Equal(2, await db.Set<BankTransferAlert>().CountAsync());
    }

    [BankReconciliationPostgreSqlFact]
    public async Task Row_security_hides_alerts_from_a_different_tenant()
    {
        await using var database = await CreateDatabaseAsync();
        await using var db = database.Context();
        await SeedAsync(db);
        await AddAlertAsync(db, "protected", 729);
        await db.Database.OpenConnectionAsync();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var role = $"bank_fixture_{Guid.NewGuid():N}";
        var roleSql = $"""
            CREATE ROLE {role} NOBYPASSRLS;
            GRANT USAGE ON SCHEMA public, app TO {role};
            GRANT SELECT ON bank_transfer_alert TO {role};
            SET LOCAL ROLE {role};
            SET LOCAL app.current_tenant_id = '2';
            """;
        await db.Database.ExecuteSqlRawAsync(roleSql);
        var hidden = await db.Database.SqlQueryRaw<int>("SELECT count(*)::int AS \"Value\" FROM bank_transfer_alert").SingleAsync();
        Assert.Equal(0, hidden);
        await db.Database.ExecuteSqlRawAsync("SET LOCAL app.current_tenant_id = '1'");
        var own = await db.Database.SqlQueryRaw<int>("SELECT count(*)::int AS \"Value\" FROM bank_transfer_alert").SingleAsync();
        Assert.Equal(1, own);
        await transaction.RollbackAsync();
    }

    private sealed class GraphFixture : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = path switch
            {
                var value when value.EndsWith("/token") => """{"access_token":"access-fixture","refresh_token":"refresh-fixture"}""",
                "/v1.0/me" => """{"id":"mailbox-id","mail":"cash@example.test"}""",
                "/v1.0/me/mailFolders/bank-folder" => """{"id":"bank-folder"}""",
                "/v1.0/subscriptions" => """{"id":"subscription-1","expirationDateTime":"2026-12-06T18:00:00Z"}""",
                "/v1.0/me/mailFolders/bank-folder/messages/delta" => """
                    {"value":[
                      {"id":"authentic","internetMessageId":"same-alert","from":{"emailAddress":{"address":"notice@an.notificacionesbancolombia.com"}}},
                      {"id":"fake","internetMessageId":"fake-alert","from":{"emailAddress":{"address":"notice@an.notificacionesbancolombia.com"}}}
                    ],"@odata.deltaLink":"https://graph.microsoft.com/v1.0/me/mailFolders/bank-folder/messages/delta?$deltatoken=fixture"}
                    """,
                "/v1.0/me/mailFolders/bank-folder/messages" => """
                    {"value":[{"id":"historical-qr","internetMessageId":"old-qr-alert",
                    "from":{"emailAddress":{"address":"notice@an.notificacionesbancolombia.com"}}}]}
                    """,
                "/v1.0/me/messages/authentic" => Mail("pass"),
                "/v1.0/me/messages/fake" => Mail("fail"),
                "/v1.0/me/messages/historical-qr" => Mail("pass", qr: true),
                _ => throw new InvalidOperationException(path)
            };
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") });
        }

        private static string Mail(string result, bool qr = false) => JsonSerializer.Serialize(new
        {
            from = new { emailAddress = new { address = "notice@an.notificacionesbancolombia.com" } },
            body = new { contentType = "text", content = qr
                ? "Bancolombia: TIENDA, recibiste un pago de ANA PRUEBA por $21,000.00 en tu cuenta *1234 conectada a la llave 0080372808 el 03/12/26 a las 12:09. Con código QR."
                : "Bancolombia: Recibiste una transferencia por $29,500 de ANA PRUEBA en tu cuenta **1234, el 03/12/2026 a las 12:09." },
            internetMessageHeaders = new[] { new { name = "Authentication-Results", value = $"dmarc={result} header.from=an.notificacionesbancolombia.com" } }
        });
    }




    [BankReconciliationPostgreSqlFact]
    public async Task Intake_detects_a_single_image_when_the_payment_arrives_and_waits_when_there_are_two()
    {
        await using var database = await CreateDatabaseAsync();
        await using var db = database.Context();
        await SeedAsync(db);
        using var http = new HttpClient();
        var service = Service(db, http, automatic: false);
        await db.BankPayments.Where(x => x.Id == 11).ExecuteDeleteAsync();
        await db.Orders.Where(x => x.Id == 10)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.CreatedAt, Now.AddHours(-1)));
        await db.Orders.Where(x => x.Id == 11)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.WhatsAppConversationId, (int?)null));
        await service.ProcessAsync(default);
        Assert.Equal("missingReceipt", (await service.DetailAsync(10, default))!.Status);

        await db.WhatsAppMessages.Where(x => x.Id == 21).ExecuteDeleteAsync();
        var updates = await service.ProcessAsync(default);
        Assert.Single(updates);
        var found = (await service.DetailAsync(10, default))!;
        Assert.Equal(20, found.MessageId);
        Assert.True((await db.Set<BankPaymentReceipt>().SingleAsync()).IsInferred);
        await service.LinkAsync(10, 20, default);
        Assert.False((await db.Set<BankPaymentReceipt>().SingleAsync()).IsInferred);
    }

    [BankReconciliationPostgreSqlFact]
    public async Task Delayed_payment_finds_the_photo_and_matches_the_operation_minute_instead_of_the_message_minute()
    {
        await using var database = await CreateDatabaseAsync();
        await using var db = database.Context();
        await SeedAsync(db);
        await db.Orders.Where(x => x.Id == 10)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.CreatedAt, Now.AddHours(-4)));
        await db.Orders.Where(x => x.Id == 11)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.WhatsAppConversationId, (int?)null));
        await db.WhatsAppMessages.Where(x => x.Id == 21).ExecuteDeleteAsync();
        await db.WhatsAppMessages.Where(x => x.Id == 20)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Timestamp, Now.AddHours(-3).AddMinutes(2)));

        using var http = new HttpClient();
        var service = Service(db, http, automatic: false);
        await service.ProcessAsync(default);
        Assert.Equal(20, (await service.DetailAsync(10, default))!.MessageId);

        var reading = JsonSerializer.Serialize(new ReceiptReading(29500m, "2026-12-03", "10:01",
            null, "1234", "Ana María", "completed"));
        await db.Set<BankPaymentReceipt>().Where(x => x.BankPaymentId == 10)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.ReadingJson, reading));
        await AddAlertAsync(db, "operation-minute", 601);
        await AddAlertAsync(db, "message-minute", 602);
        await WakeAsync(db);
        await service.ProcessAsync(default);

        var proposed = (await service.DetailAsync(10, default))!;
        Assert.Equal("proposed", proposed.Status);
        Assert.Equal("amountMinute", proposed.Rule);
        Assert.Equal("10:01", Assert.Single(proposed.Candidates, x => x.ExactMinute).Time);
        Assert.False(proposed.IsVerified);

        await db.Orders.Where(x => x.Id == 11)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.WhatsAppConversationId, 1)
                .SetProperty(x => x.CreatedAt, Now.AddHours(-2)));
        await WakeAsync(db);
        await service.ProcessAsync(default);
        Assert.Equal("receiptReview", (await service.DetailAsync(10, default))!.Status);
    }

    [BankReconciliationPostgreSqlFact]
    public async Task Automatic_verification_requires_destination_minute_and_a_unique_alert_even_with_a_reference()
    {
        await using var database = await CreateDatabaseAsync();
        await using var db = database.Context();
        await SeedAsync(db);
        using var http = new HttpClient();
        var service = Service(db, http, automatic: true);
        await service.LinkAsync(10, 20, default);
        await AddAlertAsync(db, "reference-match", 729, reference: "000123");

        await StoreReadingAsync(db, 10, time: null, reference: "000123");
        await service.ProcessAsync(default);
        Assert.Equal("proposed", (await service.DetailAsync(10, default))!.Status);

        await StoreReadingAsync(db, 10, destination: null, reference: "000123");
        await WakeAsync(db);
        await service.ProcessAsync(default);
        Assert.Equal("proposed", (await service.DetailAsync(10, default))!.Status);

        await StoreReadingAsync(db, 10, reference: "000123");
        await AddAlertAsync(db, "same-minute", 729, reference: "000124");
        await WakeAsync(db);
        await service.ProcessAsync(default);
        Assert.Equal("proposed", (await service.DetailAsync(10, default))!.Status);

        await db.Set<BankTransferAlert>().Where(x => x.MessageKey == "same-minute").ExecuteDeleteAsync();
        await WakeAsync(db);
        await service.ProcessAsync(default);
        var verified = (await service.DetailAsync(10, default))!;
        Assert.True(verified.IsVerified);
        Assert.Equal("reference", verified.Rule);
    }

    [BankReconciliationPostgreSqlFact]
    public async Task Receipts_read_before_keys_were_supported_are_reread_and_exact_key_payments_are_verified()
    {
        await using var database = await CreateDatabaseAsync();
        await using var db = database.Context();
        await SeedAsync(db);
        const string media = "https://example.test/tenants/1/whatsapp-media/1/20.png";
        await db.WhatsAppMessages.Where(x => x.Id == 20).ExecuteUpdateAsync(s =>
            s.SetProperty(x => x.MediaUrl, media).SetProperty(x => x.MediaMimeType, "image/png"));
        var storage = new Mock<IFirebaseGcsStorage>();
        storage.Setup(x => x.DownloadObjectFromUrlAsync(media, 8_000_000, It.IsAny<CancellationToken>()))
            .ReturnsAsync([1, 2, 3]);
        using var http = new HttpClient(new BankReconciliationRuleTests.ReceiptModelFixture());
        var service = Service(db, http, automatic: true, keyStorage: storage.Object);
        await service.LinkAsync(10, 20, default);
        await StoreReadingAsync(db, 10, destination: null);
        await AddAlertAsync(db, "bank-key", 729, format: "key");
        await service.ProcessAsync(default);
        var result = (await service.DetailAsync(10, default))!;
        Assert.True(result.IsVerified);
        Assert.Equal("amountMinute", result.Rule);
        Assert.Equal("tienda-test", result.Receipt?.DestinationKey);
        storage.Verify(x => x.DownloadObjectFromUrlAsync(media, 8_000_000, It.IsAny<CancellationToken>()), Times.Once);
    }

    [BankReconciliationPostgreSqlFact]
    public async Task Staged_worker_waits_for_an_unread_competitor_and_only_then_confirms_a_unique_near_minute()
    {
        await using var database = await CreateDatabaseAsync();
        await using var db = database.Context();
        await SeedAsync(db);
        using var http = new HttpClient();
        var service = Service(db, http, automatic: true, staged: true);
        await service.LinkAsync(10, 20, default);
        await StoreReadingAsync(db, 10, time: "12:08");
        await AddAlertAsync(db, "near", 729);
        await service.ProcessAsync(default);
        Assert.False((await service.DetailAsync(10, default))!.IsVerified);

        await service.LinkAsync(11, 21, default);
        await StoreReadingAsync(db, 11, time: "11:40");
        await WakeAsync(db);
        await service.ProcessAsync(default);
        var verified = (await service.DetailAsync(10, default))!;
        Assert.True(verified.IsVerified);
        Assert.Equal("amountOneMinute", verified.Rule);
        Assert.False((await service.DetailAsync(11, default))!.IsVerified);
    }

    private static Task<int> WakeAsync(ApplicationDbContext db) =>
        db.Set<BankPaymentReceipt>().ExecuteUpdateAsync(set => set.SetProperty(x => x.NextCheckAt, Now));

    private static async Task StoreReadingAsync(ApplicationDbContext db, int paymentId, string? time = "12:09",
        string? destination = "1234", string? reference = null)
    {
        var reading = JsonSerializer.Serialize(new ReceiptReading(29500m, "2026-12-03", time,
            reference, destination, "Ana María", "completed"));
        await db.Set<BankPaymentReceipt>().Where(x => x.BankPaymentId == paymentId)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.ReadingJson, reading));
        db.ChangeTracker.Clear();
    }

    private static async Task AddAlertAsync(ApplicationDbContext db, string key, short minute,
        string payer = "Ana Maria Prueba", string? reference = null, string format = "direct")
    {
        db.Set<BankTransferAlert>().Add(new BankTransferAlert { MessageKey = key, Format = format, Account = "1234",
            Amount = 29500m, OperationDate = new DateOnly(2026, 12, 3), Minute = minute, Payer = payer,
            Reference = reference });
        await db.SaveChangesAsync();
    }

    [BankReconciliationPostgreSqlFact]
    public async Task Courier_suffix_includes_verified_orders_and_batch_resumes_without_double_claiming()
    {
        await using var database = await CreateDatabaseAsync();
        await using var db = database.Context();
        await SeedAsync(db);
        await SeedCourierAsync(db);
        var order = await db.Orders.SingleAsync(o => o.Id == 10);
        db.Orders.Add(new Order { Id = 110, BranchId = 1, TakenById = 1, DeliveryManId = 2,
            Type = OrderType.Delivery, Status = OrderStatus.Delivered, StatusTimes = "{}", CreatedAt = order.CreatedAt });
        db.BankPayments.Add(new BankPayment { Id = 110, BankId = 1, OrderId = 110, Amount = 29500,
            CreatedAt = Now, IsVerified = true, VerifiedAt = Now.AddHours(-1) });
        await db.SaveChangesAsync();
        using var http = new HttpClient();
        var service = Service(db, http, automatic: false, courier: true);
        var ambiguous = (await service.DetailAsync(10, default))!;
        Assert.Equal(3, ambiguous.CourierConversationId);
        Assert.Equal("courierReview", ambiguous.Status);
        var day = new DateOnly(2026, 12, 3);
        Assert.False((await service.RequestRunAsync(1, day, default)).Scanned);
        await service.RequestRunAsync(1, day, default);
        Assert.Single(await db.Set<BankReconciliationRun>().ToListAsync());

        await using var workerDb = database.Context();
        var worker = Service(workerDb, http, automatic: false, courier: true);
        await worker.ProcessAsync(default);
        var result = (await service.GetRunAsync(1, day, default))!;
        Assert.True(result.Scanned);
        Assert.Equal(1, result.Review);
        Assert.Empty(await db.Set<BankPaymentReceipt>().ToListAsync());

        await db.WhatsAppMessages.Where(m => m.Id == 30).ExecuteUpdateAsync(s => s.SetProperty(m => m.TextBody, "Pedido #010"));
        db.ChangeTracker.Clear();
        await service.RequestRunAsync(1, day, default);
        await worker.ProcessAsync(default);
        var receipt = Assert.Single(await db.Set<BankPaymentReceipt>().AsNoTracking().ToListAsync());
        Assert.Equal(2, receipt.ReceiptDeliverymanId);
        await StoreReadingAsync(db, 10);
        await AddAlertAsync(db, "courier", 729);
        await WakeAsync(db);
        await worker.ProcessAsync(default);
        result = (await service.GetRunAsync(1, day, default))!;
        Assert.Equal(1, result.Ready);
        Assert.False((await db.BankPayments.AsNoTracking().SingleAsync(p => p.Id == 10)).IsVerified);
    }

    [BankReconciliationPostgreSqlFact]
    public async Task Shared_courier_phone_uses_the_message_shift_and_reassignment_invalidates_inference()
    {
        await using var database = await CreateDatabaseAsync();
        await using var db = database.Context();
        await SeedAsync(db);
        await SeedCourierAsync(db);
        db.Set<DeliveryWorkPhone>().Add(new DeliveryWorkPhone { BranchId = 1, Phone = "573000000002", DeviceInstallationId = "shared-test" });
        db.DeliveryWorkSessions.Add(new DeliveryWorkSession { BranchId = 1, DeliverymanId = 2, DeviceInstallationId = "shared-test",
            StartedAt = Now.AddHours(-1), EndedAt = Now.AddMinutes(1), AutoCloseAt = Now.AddHours(3) });
        await db.SaveChangesAsync();
        using var http = new HttpClient();
        var service = Service(db, http, automatic: false, courier: true);
        Assert.Equal(3, (await service.DetailAsync(10, default))!.CourierConversationId);
        await service.ProcessAsync(default);
        Assert.Equal(2, (await db.Set<BankPaymentReceipt>().SingleAsync()).ReceiptDeliverymanId);
        var order = await db.Orders.SingleAsync(o => o.Id == 10);
        order.TouchDeliveryManAssignedAtUtc(Now.AddMinutes(2));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await WakeAsync(db);
        await service.ProcessAsync(default);
        Assert.Equal("courierReview", (await service.DetailAsync(10, default))!.Status);
    }

    [BankReconciliationPostgreSqlFact]
    public async Task Courier_photo_and_separate_order_number_are_paired_only_during_the_driver_shift()
    {
        await using var database = await CreateDatabaseAsync();
        await using var db = database.Context();
        await SeedAsync(db);
        await SeedCourierAsync(db);
        await db.WhatsAppMessages.Where(m => m.Id == 30).ExecuteUpdateAsync(s => s.SetProperty(m => m.TextBody, "")
            .SetProperty(m => m.WhatsAppMessageId, "courier-photo"));
        var mention = new WhatsAppMessage { Id = 31, ConversationId = 3, Type = WhatsAppMessageType.Text,
            Direction = WhatsAppMessageDirection.Inbound, TextBody = "Pedido 010", Timestamp = Now.AddMinutes(1) };
        db.WhatsAppMessages.Add(mention);
        await db.SaveChangesAsync();
        using var http = new HttpClient();
        var service = Service(db, http, automatic: false, courier: true);
        Assert.Null((await service.DetailAsync(10, default))!.CourierConversationId);
        db.DeliveryWorkSessions.Add(new DeliveryWorkSession { BranchId = 1, DeliverymanId = 2,
            DeviceInstallationId = "shift-test", StartedAt = Now.AddHours(-2), AutoCloseAt = Now.AddHours(2) });
        db.WhatsAppMessages.Add(new WhatsAppMessage { Id = 32, ConversationId = 3, Type = WhatsAppMessageType.Image,
            Direction = WhatsAppMessageDirection.Inbound, MediaUrl = "https://example.test/32", Timestamp = Now.AddMinutes(1) });
        await db.SaveChangesAsync();
        var ambiguous = (await service.DetailAsync(10, default))!;
        Assert.Equal("courierReview", ambiguous.Status);
        Assert.Equal(3, ambiguous.CourierConversationId);
        await service.ProcessAsync(default);
        Assert.Empty(await db.Set<BankPaymentReceipt>().ToListAsync());

        await db.WhatsAppMessages.Where(m => m.Id == 31).ExecuteUpdateAsync(s =>
            s.SetProperty(m => m.RawPayload, "{\"context\":{\"id\":\"courier-photo\"}}"));
        await service.ProcessAsync(default);
        var receipt = Assert.Single(await db.Set<BankPaymentReceipt>().AsNoTracking().ToListAsync());
        Assert.Equal(30, receipt.MessageId);
        Assert.Equal(2, receipt.ReceiptDeliverymanId);
    }

    [BankReconciliationPostgreSqlFact]
    public Task Personal_courier_legacy_timestamp_keeps_its_utc_instant_and_allows_batch_scan() =>
        AssertLegacyCourierTimestampScanAsync(sharedPhone: false);

    [BankReconciliationPostgreSqlFact]
    public Task Shared_courier_legacy_timestamp_keeps_its_utc_instant_and_allows_batch_scan() =>
        AssertLegacyCourierTimestampScanAsync(sharedPhone: true);

    private static async Task AssertLegacyCourierTimestampScanAsync(bool sharedPhone)
    {
        await using var database = await CreateDatabaseAsync();
        await using var db = database.Context();
        await SeedAsync(db);
        await SeedCourierAsync(db);
        if (sharedPhone)
        {
            db.Set<DeliveryWorkPhone>().Add(new DeliveryWorkPhone { BranchId = 1,
                Phone = "573000000002", DeviceInstallationId = "legacy-shift-test" });
        }
        else
        {
            // A personal phone requires a shift when the number is in a separate message.
            await db.WhatsAppMessages.Where(m => m.Id == 30).ExecuteUpdateAsync(s =>
                s.SetProperty(m => m.TextBody, "").SetProperty(m => m.WhatsAppMessageId, "legacy-courier-photo"));
            db.WhatsAppMessages.Add(new WhatsAppMessage { Id = 31, ConversationId = 3,
                Type = WhatsAppMessageType.Text, Direction = WhatsAppMessageDirection.Inbound,
                TextBody = "Pedido 010", Timestamp = Now.AddSeconds(30),
                RawPayload = "{\"context\":{\"id\":\"legacy-courier-photo\"}}" });
        }
        // A narrow window catches accidental conversion of stored UTC as local time.
        db.DeliveryWorkSessions.Add(new DeliveryWorkSession { BranchId = 1, DeliverymanId = 2,
            DeviceInstallationId = "legacy-shift-test", StartedAt = Now.AddMinutes(-1),
            EndedAt = Now.AddMinutes(1), AutoCloseAt = Now.AddHours(3) });
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE whatsapp_message ALTER COLUMN timestamp TYPE timestamp without time zone USING timestamp AT TIME ZONE 'UTC'");
        db.ChangeTracker.Clear();
        var storedMessage = await db.WhatsAppMessages.AsNoTracking().SingleAsync(m => m.Id == 30);
        Assert.Equal(DateTimeKind.Unspecified, storedMessage.Timestamp.Kind);
        Assert.Equal(Now.Ticks, storedMessage.Timestamp.Ticks);
        Assert.Equal(DateTimeKind.Utc, (await db.DeliveryWorkSessions.AsNoTracking().SingleAsync()).StartedAt.Kind);

        using var http = new HttpClient();
        var service = Service(db, http, automatic: false, courier: true);
        var day = new DateOnly(2026, 12, 3);
        Assert.False((await service.RequestRunAsync(1, day, default)).Scanned);
        await service.ProcessAsync(default);
        var result = await service.GetRunAsync(1, day, default);
        Assert.True(result.Scanned);
        Assert.True(result.CompletedStages >= 2);
        var receipt = Assert.Single(await db.Set<BankPaymentReceipt>().AsNoTracking().ToListAsync());
        Assert.Equal(30, receipt.MessageId);
        Assert.Equal(2, receipt.ReceiptDeliverymanId);
        Assert.False((await db.BankPayments.AsNoTracking().SingleAsync(p => p.Id == 10)).IsVerified);

        await service.ProcessAsync(default);
        Assert.Single(await db.Set<BankPaymentReceipt>().AsNoTracking().ToListAsync());
    }

    [BankReconciliationPostgreSqlFact]
    public async Task Administrator_can_reprocess_a_reopened_exact_match_and_cashier_cannot()
    {
        await using var database = await CreateDatabaseAsync();
        await using var db = database.Context();
        await SeedAsync(db);
        using var http = new HttpClient();
        var admin = Service(db, http, automatic: true, role: "admin");
        await admin.LinkAsync(10, 20, default);
        await StoreReadingAsync(db, 10);
        await AddAlertAsync(db, "reprocess-exact", 729);
        await admin.ProcessAsync(default);
        Assert.True((await admin.DetailAsync(10, default))!.IsVerified);
        await db.BankPayments.Where(x => x.Id == 10).ExecuteUpdateAsync(s => s.SetProperty(x => x.IsVerified, false));
        db.ChangeTracker.Clear();
        var day = new DateOnly(2026, 12, 3);
        await admin.RequestRunAsync(1, day, default);
        await admin.ProcessAsync(default);
        var run = (await admin.GetRunAsync(1, day, default))!;
        Assert.Equal(10, Assert.Single(run.ReopenedExactIds));
        var cashier = Service(db, http, automatic: true);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => cashier.ConfirmRunAsync(1, day, [10], default, exactReprocess: true));
        var (result, _) = await admin.ConfirmRunAsync(1, day, [10], default, exactReprocess: true);
        Assert.Equal(1, result.Confirmed);
        Assert.True((await admin.DetailAsync(10, default))!.IsVerified);
        Assert.Contains(await db.Set<BankReconciliationAudit>().ToListAsync(), x => x.Action == "reopenedExactReprocessed" && x.UserId == 1);
    }

    [BankReconciliationPostgreSqlFact]
    public async Task Cashier_can_repeat_a_batch_without_losing_previous_bank_assignments()
    {
        await using var database = await CreateDatabaseAsync();
        await using var db = database.Context();
        await SeedAsync(db);
        using var http = new HttpClient();
        var cashier = Service(db, http, automatic: true);
        var day = new DateOnly(2026, 12, 3);
        await cashier.LinkAsync(10, 20, default);
        await StoreReadingAsync(db, 10);
        await AddAlertAsync(db, "exact", 729);
        await cashier.ProcessAsync(default);
        await AddAlertAsync(db, "assigned-by-cashier", 741);
        var manualAlert = await db.Set<BankTransferAlert>().SingleAsync(x => x.MessageKey == "assigned-by-cashier");
        await cashier.ConfirmAsync(11, manualAlert.Id, default);

        await using var workerDb = database.Context();
        var worker = Service(workerDb, http, automatic: true);
        var payments = new SenorArroz.Infrastructure.Repositories.BankPaymentRepository(db);
        foreach (var attempt in Enumerable.Range(0, 3))
        {
            await db.BankPayments.ExecuteUpdateAsync(s => s.SetProperty(p => p.IsVerified, false));
            db.ChangeTracker.Clear();
            Assert.True(await payments.VerifyPaymentAsync(11));
            Assert.True(await payments.UnverifyPaymentAsync(11));
            db.ChangeTracker.Clear();
            await worker.ProcessAsync(default);
            Assert.Empty((await cashier.GetRunAsync(1, day, default)).PaymentIds["verified"]);
            await cashier.RequestRunAsync(1, day, default, confirmMatches: true, confirmAmountGroups: true);
            await worker.ProcessAsync(default);
            var status = await cashier.GetRunAsync(1, day, default);
            Assert.Equal([10, 11], status.PaymentIds["verified"]);
            Assert.Equal(manualAlert.Id, await db.Set<BankPaymentReceipt>().AsNoTracking()
                .Where(r => r.BankPaymentId == 11).Select(r => r.AlertId).SingleAsync());
            Assert.Empty((await cashier.ListUnassignedAsync(1, day, 1, default)).Items);
            Assert.Equal(attempt + 1, await db.Set<BankReconciliationAudit>()
                .CountAsync(a => a.Action == "reopenedPriorAssignment"));
        }
    }

    [BankReconciliationPostgreSqlFact]
    public async Task Reprocessing_uses_only_the_latest_owner_of_a_previously_assigned_alert()
    {
        await using var database = await CreateDatabaseAsync();
        await using var db = database.Context();
        await SeedAsync(db);
        using var http = new HttpClient();
        var cashier = Service(db, http, automatic: true);
        var day = new DateOnly(2026, 12, 3);
        await AddAlertAsync(db, "previous-assignment", 741);
        var previousAlert = await db.Set<BankTransferAlert>().Select(x => x.Id).SingleAsync();
        await cashier.ConfirmAsync(10, previousAlert, default);
        await db.BankPayments.Where(p => p.Id == 10).ExecuteUpdateAsync(s => s.SetProperty(p => p.IsVerified, false));
        db.ChangeTracker.Clear();
        await cashier.ConfirmAsync(11, previousAlert, default);
        await AddAlertAsync(db, "unrelated-same-amount", 742);

        await cashier.RequestRunAsync(1, day, default, confirmMatches: true);
        await using var workerDb = database.Context();
        var worker = Service(workerDb, http, automatic: true);
        await worker.ProcessAsync(default);
        var status = await cashier.GetRunAsync(1, day, default);
        Assert.Equal([11], status.PaymentIds["verified"]);
        Assert.Single((await cashier.ListUnassignedAsync(1, day, 1, default)).Items);

        await db.BankPayments.Where(p => p.Id == 11).ExecuteUpdateAsync(s => s.SetProperty(p => p.IsVerified, false));
        db.ChangeTracker.Clear();
        await cashier.RequestRunAsync(1, day, default, confirmMatches: true);
        await worker.ProcessAsync(default);
        status = await cashier.GetRunAsync(1, day, default);
        Assert.Equal([11], status.PaymentIds["verified"]);
        Assert.Single((await cashier.ListUnassignedAsync(1, day, 1, default)).Items);
    }

    [BankReconciliationPostgreSqlFact]
    public async Task Unassigned_amount_search_finds_pending_payments_and_exact_order_totals_in_the_branch_day()
    {
        await using var database = await CreateDatabaseAsync();
        await using var db = database.Context();
        await SeedAsync(db);
        await db.Orders.ExecuteUpdateAsync(s => s.SetProperty(o => o.CreatedAt, Now).SetProperty(o => o.Total, 36000m));
        await db.BankPayments.Where(p => p.Id == 11).ExecuteUpdateAsync(s => s.SetProperty(p => p.IsVerified, true));
        db.Branches.Add(new Branch { Id = 2, Name = "Otra sede", Address = "Calle", Phone1 = "3000000001" });
        db.Orders.AddRange(
            new Order { Id = 12, BranchId = 1, TakenById = 1, Total = 29500, CreatedAt = Now },
            new Order { Id = 13, BranchId = 1, TakenById = 1, Total = 295001, CreatedAt = Now },
            new Order { Id = 14, BranchId = 1, TakenById = 1, Total = 29500, CreatedAt = Now.AddDays(-1) },
            new Order { Id = 15, BranchId = 2, TakenById = 1, Total = 29500, CreatedAt = Now });
        await db.SaveChangesAsync();

        var repository = new SenorArroz.Infrastructure.Repositories.OrderRepository(db, new TestClock(), TestTenantContext.Default);
        var page = await repository.SearchOrdersAsync(branchId: 1, fromDate: Now.Date, toDate: Now.Date.AddDays(1),
            bankId: 1, transferVerificationMode: true, transferMatchAmount: 29500m);
        Assert.Equal(2, page.TotalCount);
        Assert.Equal([10, 12], page.Items.Select(o => o.Id).Order().ToArray());
    }

    [BankReconciliationPostgreSqlFact]
    public async Task Worker_verifies_qr_after_the_authenticated_alert_gains_its_merchant_code()
    {
        await using var database = await CreateDatabaseAsync();
        await using var db = database.Context();
        await SeedAsync(db);
        using var http = new HttpClient();
        const string merchant = "0080372808";
        var service = Service(db, http, automatic: true, staged: true, qrMerchantCode: merchant);
        await service.LinkAsync(10, 20, default);
        var reading = JsonSerializer.Serialize(new ReceiptReading(29500m, "2026-12-03", "12:09", null,
            null, null, "completed", merchant));
        await db.Set<BankPaymentReceipt>().Where(x => x.BankPaymentId == 10)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.ReadingJson, reading));
        await AddAlertAsync(db, "qr-auto", 729, format: "qr");
        await service.ProcessAsync(default);
        Assert.False((await service.DetailAsync(10, default))!.IsVerified);

        await db.Set<BankTransferAlert>().Where(x => x.MessageKey == "qr-auto")
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.DestinationCode, merchant));
        await WakeAsync(db);
        await service.ProcessAsync(default);
        var verified = (await service.DetailAsync(10, default))!;
        Assert.True(verified.IsVerified);
        Assert.Equal("amountMinute", verified.Rule);
    }

    [BankReconciliationPostgreSqlFact]
    public async Task Full_courier_order_number_finds_an_older_payment_without_exposing_another_branch_batch()
    {
        await using var database = await CreateDatabaseAsync();
        await using var db = database.Context();
        await SeedAsync(db);
        await SeedCourierAsync(db);
        db.Branches.Add(new Branch { Id = 2, Name = "Otra sede", Address = "Otra calle", Phone1 = "3000000006" });
        db.Banks.Add(new Bank { Id = 2, BranchId = 2, Name = "Otra cuenta", Type = BankType.Normal });
        db.Orders.Add(new Order { Id = 10010, BranchId = 1, TakenById = 1, DeliveryManId = 2,
            Type = OrderType.Delivery, Status = OrderStatus.Delivered, StatusTimes = "{}" });
        db.BankPayments.Add(new BankPayment { Id = 10010, BankId = 1, OrderId = 10010, Amount = 29500, CreatedAt = Now.AddDays(-4) });
        await db.SaveChangesAsync();
        await db.Orders.Where(o => o.Id == 10010).ExecuteUpdateAsync(s => s.SetProperty(o => o.CreatedAt, Now.AddDays(-4)));
        await db.WhatsAppMessages.Where(m => m.Id == 30).ExecuteUpdateAsync(s => s.SetProperty(m => m.TextBody, "Pedido 10010"));
        db.ChangeTracker.Clear();

        using var http = new HttpClient();
        var service = Service(db, http, automatic: false, courier: true);
        await Assert.ThrowsAsync<BusinessException>(() => service.RequestRunAsync(2, new DateOnly(2026, 12, 3), default));
        await service.ProcessAsync(default);
        var receipt = Assert.Single(await db.Set<BankPaymentReceipt>().AsNoTracking().ToListAsync());
        Assert.Equal(10010, receipt.BankPaymentId);
        Assert.Equal(30, receipt.MessageId);
    }

    private static async Task SeedCourierAsync(ApplicationDbContext db)
    {
        db.Users.Add(new User { Id = 2, BranchId = 1, Name = "Domiciliario", Email = "driver@example.test",
            Phone = "3000000002", PasswordHash = "hash", Role = UserRole.Deliveryman, Active = true });
        db.WhatsAppBranchSettings.Add(new WhatsAppBranchSetting { Id = 3, BranchId = 1, PhoneNumberId = "pilot-line",
            CoexistenceEnabled = true, IsActive = true });
        db.WhatsAppConversations.Add(new WhatsAppConversation { Id = 3, BranchId = 1, BranchLineId = 3, PhoneNumber = "573000000002" });
        db.WhatsAppMessages.Add(new WhatsAppMessage { Id = 30, ConversationId = 3, Type = WhatsAppMessageType.Image,
            Direction = WhatsAppMessageDirection.Inbound, MediaUrl = "https://example.test/30", TextBody = "Pedido 10", Timestamp = Now });
        var order = await db.Orders.SingleAsync(o => o.Id == 10);
        order.Type = OrderType.Delivery;
        order.Status = OrderStatus.Delivered;
        order.DeliveryManId = 2;
        order.WhatsAppConversationId = null;
        await db.SaveChangesAsync();
        await db.Orders.Where(o => o.Id == 10).ExecuteUpdateAsync(s => s.SetProperty(o => o.CreatedAt, Now.Date.AddHours(4)));
        db.ChangeTracker.Clear();
    }

    private static BankReconciliationService Service(ApplicationDbContext db, HttpClient http, bool automatic, bool courier = false,
        IFirebaseGcsStorage? keyStorage = null, bool staged = false, string role = "Cashier", string? qrMerchantCode = null)
    {
        var branch = new Mock<IBranchContext>();
        branch.SetupGet(x => x.EffectiveBranchId).Returns(1);
        return new(db, TestTenantContext.Default, new Cashier(role), branch.Object, Options.Create(new BankReconciliationOptions
        {
            Model = keyStorage is null ? "" : "test-model",
            Tenants = new() { [1] = new()
            {
                Enabled = true, CourierLineId = courier ? 3 : null,
                Banks = new() { [1] = new() { LastFour = "1234", DestinationKey = keyStorage is null ? null : "@tienda-test",
                    AutomaticFormats = automatic ? ["direct", "key", "qr"] : [], StagedMatchingEnabled = staged,
                    MaxAutomaticStage = TransferMatchStage.SourceAccount, QrMerchantCode = qrMerchantCode },
                    [2] = new() { LastFour = "4321" } }
            } }
        }), Options.Create(new FirebaseStorageOptions()), keyStorage ?? Mock.Of<IFirebaseGcsStorage>(),
            new OpenAiProvider(http, NullLogger<OpenAiProvider>.Instance),
            keyStorage is null ? Mock.Of<IAiApiKeyProvider>() : Mock.Of<IAiApiKeyProvider>(x => x.GetApiKey("openai") == "test-key"),
            new TestClock());
    }

    private static async Task SeedAsync(ApplicationDbContext db)
    {
        db.Tenants.Add(new Tenant { Id = 1, Name = "Ejemplo", Slug = "ejemplo" });
        db.Branches.Add(new Branch { Id = 1, Name = "Sede", Address = "Calle", Phone1 = "3000000000" });
        db.Users.Add(new User { Id = 1, BranchId = 1, Name = "Caja", Email = "caja@example.test",
            PasswordHash = "hash", Role = UserRole.Cashier });
        db.Banks.Add(new Bank { Id = 1, BranchId = 1, Name = "Cuenta", Type = BankType.Normal });
        db.Set<BankReconciliationMailbox>().Add(new BankReconciliationMailbox { IsCaughtUp = true, NextSyncAt = Now });
        db.WhatsAppConversations.Add(new WhatsAppConversation { Id = 1, BranchId = 1, PhoneNumber = "3000000001" });
        db.WhatsAppMessages.AddRange(new WhatsAppMessage { Id = 20, ConversationId = 1, Type = WhatsAppMessageType.Image,
            Direction = WhatsAppMessageDirection.Inbound, MediaUrl = "https://example.test/20", Timestamp = Now },
            new WhatsAppMessage { Id = 21, ConversationId = 1, Type = WhatsAppMessageType.Image,
                Direction = WhatsAppMessageDirection.Inbound, MediaUrl = "https://example.test/21", Timestamp = Now });
        for (var i = 10; i < 12; i++)
        {
            db.Orders.Add(new Order { Id = i, BranchId = 1, TakenById = 1, WhatsAppConversationId = 1,
                Type = OrderType.Onsite, Status = OrderStatus.Taken, StatusTimes = "{}" });
            db.BankPayments.Add(new BankPayment { Id = i, OrderId = i, BankId = 1, Amount = 29500m, CreatedAt = Now });
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    private static async Task<TestDatabase> CreateDatabaseAsync()
    {
        var builder = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("FLOW_POSTGRES_TEST_CONNECTION")!)
            { Database = "postgres", Pooling = false };
        var name = $"bank_reconciliation_test_{Guid.NewGuid():N}";
        await using var server = new NpgsqlConnection(builder.ConnectionString);
        await server.OpenAsync();
        await new NpgsqlCommand($"CREATE DATABASE {name}", server).ExecuteNonQueryAsync();
        var database = new TestDatabase(builder.ConnectionString, name);
        await using var db = database.Context();
        await db.Database.EnsureCreatedAsync();
        await db.Database.ExecuteSqlRawAsync("""
            DROP TABLE bank_payment_receipt, bank_transfer_alert, bank_reconciliation_mailbox, bank_reconciliation_audit, bank_reconciliation_run;
            CREATE SCHEMA IF NOT EXISTS app;
            CREATE OR REPLACE FUNCTION app.current_tenant_id() RETURNS integer LANGUAGE sql STABLE
              AS 'SELECT NULLIF(current_setting(''app.current_tenant_id'',true),'''')::integer';
            CREATE OR REPLACE FUNCTION app.is_system_scope() RETURNS boolean LANGUAGE sql STABLE AS 'SELECT false';
            """);
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (!Directory.Exists(Path.Combine(directory.FullName, "SenorArroz.Infrastructure")))
            directory = directory.Parent ?? throw new DirectoryNotFoundException();
        var script = await File.ReadAllTextAsync(Path.Combine(directory.FullName, "SenorArroz.Infrastructure", "Scripts", "add_bank_reconciliation.sql"));
        await db.Database.ExecuteSqlRawAsync(script);
        await db.Database.ExecuteSqlRawAsync(script);
        var courierScript = await File.ReadAllTextAsync(Path.Combine(directory.FullName, "SenorArroz.Infrastructure",
            "Scripts", "add_bank_reconciliation_couriers.sql"));
        await db.Database.ExecuteSqlRawAsync(courierScript);
        await db.Database.ExecuteSqlRawAsync(courierScript);
        var reopenScript = await File.ReadAllTextAsync(Path.Combine(directory.FullName, "SenorArroz.Infrastructure",
            "Scripts", "reopen_unverified_bank_payments.sql"));
        await db.Database.ExecuteSqlRawAsync(reopenScript);
        await db.Database.ExecuteSqlRawAsync(reopenScript);
        var sourceAccountScript = await File.ReadAllTextAsync(Path.Combine(directory.FullName, "SenorArroz.Infrastructure",
            "Scripts", "add_bank_reconciliation_source_account.sql"));
        await db.Database.ExecuteSqlRawAsync(sourceAccountScript);
        await db.Database.ExecuteSqlRawAsync(sourceAccountScript);
        var qrScript = await File.ReadAllTextAsync(Path.Combine(directory.FullName, "SenorArroz.Infrastructure",
            "Scripts", "add_bank_reconciliation_qr_destination.sql"));
        await db.Database.ExecuteSqlRawAsync(qrScript);
        await db.Database.ExecuteSqlRawAsync(qrScript);
        var bankAlertScript = await File.ReadAllTextAsync(Path.Combine(directory.FullName, "SenorArroz.Infrastructure",
            "Scripts", "allow_bank_alert_without_receipt.sql"));
        await db.Database.ExecuteSqlRawAsync(bankAlertScript);
        var batchScript = await File.ReadAllTextAsync(Path.Combine(directory.FullName, "SenorArroz.Infrastructure",
            "Scripts", "add_bank_reconciliation_batch_confirmation.sql"));
        await db.Database.ExecuteSqlRawAsync(batchScript);
        await db.Database.ExecuteSqlRawAsync(batchScript);
        var amountGroupsScript = await File.ReadAllTextAsync(Path.Combine(directory.FullName, "SenorArroz.Infrastructure",
            "Scripts", "add_bank_reconciliation_amount_groups.sql"));
        await db.Database.ExecuteSqlRawAsync(amountGroupsScript);
        await db.Database.ExecuteSqlRawAsync(amountGroupsScript);
        var progressScript = await File.ReadAllTextAsync(Path.Combine(directory.FullName, "SenorArroz.Infrastructure",
            "Scripts", "add_bank_reconciliation_run_progress.sql"));
        await db.Database.ExecuteSqlRawAsync(progressScript);
        await db.Database.ExecuteSqlRawAsync(progressScript);
        return database;
    }

    private sealed class TestDatabase(string serverConnectionString, string name) : IAsyncDisposable
    {
        public ApplicationDbContext Context() => new(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql(new NpgsqlConnectionStringBuilder(serverConnectionString) { Database = name }.ConnectionString).Options,
            currentTenant: TestTenantContext.Default, tenantExecutionContext: TestTenantContext.Default);

        public async ValueTask DisposeAsync()
        {
            await using var server = new NpgsqlConnection(serverConnectionString);
            await server.OpenAsync();
            await new NpgsqlCommand($"DROP DATABASE {name} WITH (FORCE)", server).ExecuteNonQueryAsync();
        }
    }

    private sealed class Cashier(string role) : ICurrentUser
    {
        public int Id => 1;
        public int TenantId => 1;
        public int BranchId => 1;
        public string Role => role;
        public bool IsAuthenticated => true;
    }

    private sealed class TestClock : IClock { public DateTime UtcNow => Now; }
}
