using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Npgsql;
using SenorArroz.API.Controllers;
using SenorArroz.Application.Common.Interfaces;

namespace SenorArroz.Tests;

[Collection("Gateway database roles")]
public sealed class DataGatewayExpensePostgreSqlTests
{
    [GatewayPostgreSqlFact]
    public async Task Expense_views_preserve_invoice_amounts_dates_and_branch_with_read_only_tenant_isolation()
    {
        var source = Environment.GetEnvironmentVariable("FLOW_POSTGRES_TEST_CONNECTION");
        Assert.False(string.IsNullOrWhiteSpace(source));
        Assert.Contains(new NpgsqlConnectionStringBuilder(source).Host,
            new[] { "localhost", "127.0.0.1", "::1", "flow-postgres" });
        var database = "gateway_expenses_" + Guid.NewGuid().ToString("N");
        await using var server = new NpgsqlConnection(source);
        await server.OpenAsync();
        await Execute(server, $"CREATE DATABASE {database}");
        var adminOptions = new NpgsqlConnectionStringBuilder(source) { Database = database, Pooling = false };
        var createdReader = false;
        try
        {
            await using var admin = new NpgsqlConnection(adminOptions.ConnectionString);
            await admin.OpenAsync();
            await Execute(admin, """
                CREATE ROLE senorarroz_db_reader LOGIN PASSWORD 'gateway-test-only-password'
                  NOSUPERUSER NOBYPASSRLS NOCREATEROLE NOCREATEDB NOREPLICATION;
                REVOKE CREATE ON SCHEMA public FROM PUBLIC;
                CREATE SCHEMA diagnostics;
                REVOKE ALL ON SCHEMA diagnostics FROM PUBLIC;
                GRANT USAGE ON SCHEMA diagnostics TO senorarroz_db_reader;
                """);
            createdReader = true;
            await SeedExpenses(admin);
            var migration = File.ReadAllText(Path.Combine(AppContext.BaseDirectory,
                "Scripts", "add_gateway_expenses_20261215.sql"));

            // A failed prerequisite must roll the whole change back, including any earlier grants.
            await Execute(admin, "ALTER TABLE public.expense_detail NO FORCE ROW LEVEL SECURITY");
            await RejectMigration(admin, migration);
            Assert.Equal(DBNull.Value, await new NpgsqlCommand(
                "SELECT to_regclass('diagnostics.expense_header')::text", admin).ExecuteScalarAsync());
            await Execute(admin, "ALTER TABLE public.expense_detail FORCE ROW LEVEL SECURITY");
            await Execute(admin, "ALTER ROLE senorarroz_db_reader BYPASSRLS");
            await RejectMigration(admin, migration);
            await Execute(admin, "ALTER ROLE senorarroz_db_reader NOBYPASSRLS");
            await Execute(admin, """
                CREATE POLICY db_reader_tenant_guard ON public.expense FOR SELECT
                  TO senorarroz_db_reader USING (true);
                """);
            await RejectMigration(admin, migration);
            await Execute(admin, "DROP POLICY db_reader_tenant_guard ON public.expense");
            await using (var tx = await admin.BeginTransactionAsync())
            {
                await Execute(admin, migration, tx);
                await Execute(admin, migration, tx);
                await tx.CommitAsync();
            }

            var readerOptions = new NpgsqlConnectionStringBuilder(adminOptions.ConnectionString)
            { Username = "senorarroz_db_reader", Password = "gateway-test-only-password", Pooling = false };
            await using var reader = new NpgsqlConnection(readerOptions.ConnectionString);
            await reader.OpenAsync();
            await Execute(reader, "SET app.current_tenant_id='2'; SET app.system_scope='on'");
            foreach (var table in new[] { "expense", "expense_header", "expense_detail" })
            {
                Assert.Equal(0L, await new NpgsqlCommand(
                    $"SELECT count(*) FROM public.{table} WHERE tenant_id=2", reader).ExecuteScalarAsync());
                Assert.Equal(0L, await new NpgsqlCommand(
                    $"SELECT count(*) FROM diagnostics.{table}", reader).ExecuteScalarAsync());
                Assert.Equal(false, await new NpgsqlCommand(
                    $"SELECT has_table_privilege(current_user,'diagnostics.{table}','INSERT,UPDATE,DELETE')", reader).ExecuteScalarAsync());
                foreach (var statement in new[] {
                    $"SELECT private_secret FROM public.{table}", $"SELECT * FROM public.{table}",
                    $"UPDATE public.{table} SET id=999", $"DELETE FROM public.{table}",
                    $"INSERT INTO public.{table} (id,tenant_id) VALUES (999,1)" })
                {
                    Assert.Equal("42501", (await Assert.ThrowsAsync<PostgresException>(
                        () => Execute(reader, statement))).SqlState);
                }
            }
            await Execute(reader, "SET app.current_tenant_id='1'; SET app.system_scope='off'");
            Assert.Equal(2L, await new NpgsqlCommand(
                "SELECT count(*) FROM diagnostics.expense", reader).ExecuteScalarAsync());
            Assert.Equal(5L, await new NpgsqlCommand(
                "SELECT count(*) FROM diagnostics.expense_header", reader).ExecuteScalarAsync());
            Assert.Equal(6L, await new NpgsqlCommand(
                "SELECT count(*) FROM diagnostics.expense_detail", reader).ExecuteScalarAsync());
            foreach (var statement in new[] {
                "SELECT supplier_id FROM public.expense_header",
                "SELECT created_by_id FROM public.expense_header",
                "SELECT deliveryman_id FROM public.expense_header",
                "SELECT notes FROM public.expense_header",
                "SELECT notes FROM public.expense_detail" })
            {
                Assert.Equal("42501", (await Assert.ThrowsAsync<PostgresException>(
                    () => Execute(reader, statement))).SqlState);
            }

            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DataGateway:Enabled"] = "true",
                ["DataGateway:AllowedViews:0"] = "diagnostics.expense",
                ["DataGateway:AllowedViews:1"] = "diagnostics.expense_header",
                ["DataGateway:AllowedViews:2"] = "diagnostics.expense_detail",
                ["ConnectionStrings:DataGatewayReader"] = readerOptions.ConnectionString
            }).Build();
            var tenant = new Mock<ICurrentTenant>();
            tenant.SetupGet(t => t.HasTenant).Returns(true);
            tenant.SetupGet(t => t.TenantId).Returns(1);
            var gateway = new DataGatewayController(config, tenant.Object, NullLogger<DataGatewayController>.Instance)
            { ControllerContext = new() { HttpContext = new DefaultHttpContext() } };
            var schema = JsonSerializer.SerializeToElement(
                Assert.IsType<OkObjectResult>(await gateway.Schema(default)).Value);
            var expectedColumns = new Dictionary<string, string[]>
            {
                ["diagnostics.expense"] = ["id", "tenant_id", "category_id", "name", "unit", "created_at", "updated_at"],
                ["diagnostics.expense_header"] = ["id", "tenant_id", "branch_id", "total", "vat_amount", "created_at", "updated_at"],
                ["diagnostics.expense_detail"] = ["id", "tenant_id", "header_id", "expense_id", "quantity", "amount", "total", "include_vat",
                    "created_at", "updated_at", "branch_id", "expense_created_at"]
            };
            Assert.Equal(3, schema.GetProperty("views").GetArrayLength());
            foreach (var (view, columns) in expectedColumns)
            {
                var entry = Assert.Single(schema.GetProperty("views").EnumerateArray(),
                    x => x.GetProperty("view").GetString() == view);
                Assert.Equal(columns.OrderBy(x => x), entry.GetProperty("columns").EnumerateArray().Select(x => x.GetString()));
            }
            Assert.IsType<BadRequestObjectResult>(await gateway.Query(
                new("diagnostics.expense_header", Columns: ["notes"]), default));
            Assert.IsType<BadRequestObjectResult>(await gateway.Query(
                new("diagnostics.expense_detail", Columns: ["private_secret"]), default));

            // The accounting period belongs to the header, even if a line was added or edited later.
            var period = new[] {
                Filter("expense_created_at", "gte", "2026-01-01T05:00:00Z"),
                Filter("expense_created_at", "lt", "2027-01-01T05:00:00Z") };
            var request = new DataGatewayController.QueryRequest("diagnostics.expense_detail",
                Filters: period, OrderBy: "id", MaxRows: 2);
            var first = await Query(gateway, request);
            Assert.Equal(new[] { "1001", "1002" }, first.GetProperty("rows").EnumerateArray().Select(x => x.GetProperty("id").GetString()));
            Assert.True(first.GetProperty("truncated").GetBoolean());
            var second = await Query(gateway, request with { Filters = [.. period, Filter("id", "gt", 1002)] });
            Assert.Equal(new[] { "1003", "1005" }, second.GetProperty("rows").EnumerateArray().Select(x => x.GetProperty("id").GetString()));
            Assert.False(second.GetProperty("truncated").GetBoolean());
            var lines = first.GetProperty("rows").EnumerateArray().Concat(second.GetProperty("rows").EnumerateArray()).ToArray();
            Assert.Equal(4, lines.Select(x => x.GetProperty("id").GetString()).Distinct().Count());
            var explicitLine = lines[0];
            Assert.Equal(100m, Money(explicitLine, "total"));
            Assert.Equal(120m, Money(explicitLine, "quantity") * Money(explicitLine, "amount"));
            Assert.Equal("true", explicitLine.GetProperty("include_vat").GetString());
            Assert.Equal(DateTimeOffset.Parse("2026-01-01T05:00:00Z"),
                JsonSerializer.Deserialize<DateTimeOffset>(explicitLine.GetProperty("expense_created_at").GetString()!));
            Assert.Equal(DateTimeOffset.Parse("2026-02-10T00:00:00Z"),
                JsonSerializer.Deserialize<DateTimeOffset>(explicitLine.GetProperty("created_at").GetString()!));
            Assert.Equal(JsonValueKind.Null, lines[2].GetProperty("total").ValueKind);

            var branchTwo = await Query(gateway, request with { Filters = [.. period, Filter("branch_id", "eq", 2)] });
            Assert.Single(branchTwo.GetProperty("rows").EnumerateArray());
            Assert.Equal("1003", branchTwo.GetProperty("rows")[0].GetProperty("id").GetString());
            Assert.False(branchTwo.GetProperty("truncated").GetBoolean());
            var headersResult = await Query(gateway, new("diagnostics.expense_header", Filters: [
                Filter("created_at", "gte", "2026-01-01T05:00:00Z"),
                Filter("created_at", "lt", "2027-01-01T05:00:00Z") ], OrderBy: "id"));
            var headers = headersResult.GetProperty("rows").EnumerateArray().ToArray();
            Assert.Equal(new[] { "101", "102", "104" }, headers.Select(x => x.GetProperty("id").GetString()));
            Assert.False(headersResult.GetProperty("truncated").GetBoolean());
            Assert.Equal(19m, headers.Sum(x => Money(x, "vat_amount")));
            Assert.Equal(270m, headers.Sum(x => Money(x, "total")));
            foreach (var header in headers)
            {
                var subtotal = lines.Where(x => x.GetProperty("header_id").GetString() == header.GetProperty("id").GetString())
                    .Sum(x => x.GetProperty("total").ValueKind == JsonValueKind.Null
                        ? Money(x, "quantity") * Money(x, "amount") : Money(x, "total"));
                Assert.Equal(subtotal + Money(header, "vat_amount"), Money(header, "total"));
            }
            var catalog = await Query(gateway, new("diagnostics.expense", OrderBy: "id"));
            Assert.Equal(new[] { "2", "4" }, catalog.GetProperty("rows").EnumerateArray().Select(x => x.GetProperty("category_id").GetString()));
            Assert.IsType<OkObjectResult>(await gateway.Explain(request, default));
            tenant.SetupGet(t => t.TenantId).Returns(2);
            Assert.IsType<NotFoundResult>(await gateway.Query(request, default));
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await Execute(server, $"DROP DATABASE {database} WITH (FORCE)");
            if (createdReader) await Execute(server, "DROP ROLE senorarroz_db_reader");
        }
    }

    private static async Task SeedExpenses(NpgsqlConnection admin)
    {
        await Execute(admin, """
            CREATE TABLE public.expense (id integer PRIMARY KEY,tenant_id integer NOT NULL,category_id integer,
              name text,unit text,created_at timestamptz,updated_at timestamptz,private_secret text);
            CREATE TABLE public.expense_header (id integer PRIMARY KEY,tenant_id integer NOT NULL,branch_id integer,
              total numeric(12,2),vat_amount numeric(12,2),created_at timestamptz,updated_at timestamptz,
              supplier_id integer,created_by_id integer,deliveryman_id integer,notes text,private_secret text);
            CREATE TABLE public.expense_detail (id integer PRIMARY KEY,tenant_id integer NOT NULL,header_id integer,
              expense_id integer,quantity numeric(12,2),amount integer,total numeric(12,2),include_vat boolean,
              created_at timestamptz,updated_at timestamptz,notes text,private_secret text);
            INSERT INTO public.expense (id,tenant_id,category_id,name,unit,created_at,updated_at) VALUES
              (11,1,2,'Arroz','kilo',now(),now()),(12,1,4,'Empaque','unit',now(),now()),
              (21,2,2,'Other tenant','unit',now(),now());
            INSERT INTO public.expense_header (id,tenant_id,branch_id,total,vat_amount,created_at,updated_at) VALUES
              (101,1,1,139,19,'2026-01-01T05:00:00Z',now()),
              (102,1,2,51,0,'2026-07-04T15:00:00Z',now()),
              (103,1,1,70,0,'2026-01-01T04:59:59Z',now()),
              (104,1,1,80,0,'2027-01-01T04:59:59Z',now()),
              (105,1,1,90,0,'2027-01-01T05:00:00Z',now()),
              (201,2,3,7777,0,'2026-07-04T15:00:00Z',now());
            INSERT INTO public.expense_detail (id,tenant_id,header_id,expense_id,quantity,amount,total,include_vat,created_at,updated_at) VALUES
              (1001,1,101,11,2,60,100,true,'2026-02-10T00:00:00Z',now()),
              (1002,1,101,12,1,20,20,false,'2026-02-10T00:00:00Z',now()),
              (1003,1,102,11,1.5,34,NULL,false,'2026-07-04T15:00:00Z',now()),
              (1004,1,103,11,1,70,70,false,'2026-01-02T00:00:00Z',now()),
              (1005,1,104,12,1,80,80,false,'2027-01-02T00:00:00Z',now()),
              (1006,1,105,11,1,90,90,false,'2027-01-02T00:00:00Z',now()),
              (2001,2,201,21,1,7777,7777,false,'2026-07-04T15:00:00Z',now());
            """);
        foreach (var table in new[] { "expense", "expense_header", "expense_detail" })
        {
            await Execute(admin, $"""
                ALTER TABLE public.{table} ENABLE ROW LEVEL SECURITY;
                ALTER TABLE public.{table} FORCE ROW LEVEL SECURITY;
                CREATE POLICY tenant_select_policy ON public.{table} FOR SELECT USING (
                  current_setting('app.system_scope',true)='on'
                  OR tenant_id=NULLIF(current_setting('app.current_tenant_id',true),'')::integer);
                GRANT SELECT,UPDATE ON public.{table} TO senorarroz_db_reader;
                """);
        }
    }

    private static DataGatewayController.Filter Filter<T>(string column, string op, T value) =>
        new(column, op, JsonSerializer.SerializeToElement(value));

    private static decimal Money(JsonElement row, string column) =>
        decimal.Parse(row.GetProperty(column).GetString()!, CultureInfo.InvariantCulture);

    private static async Task<JsonElement> Query(DataGatewayController gateway, DataGatewayController.QueryRequest request) =>
        JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(await gateway.Query(request, default)).Value);

    private static async Task RejectMigration(NpgsqlConnection admin, string migration)
    {
        await using var tx = await admin.BeginTransactionAsync();
        await Assert.ThrowsAsync<PostgresException>(() => Execute(admin, migration, tx));
        await tx.RollbackAsync();
    }

    private static async Task Execute(NpgsqlConnection connection, string sql, NpgsqlTransaction? tx = null)
    {
        await using var command = new NpgsqlCommand(sql, connection, tx);
        await command.ExecuteNonQueryAsync();
    }
}
