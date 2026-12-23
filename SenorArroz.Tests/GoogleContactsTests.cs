using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using SenorArroz.Infrastructure.Data;
using SenorArroz.Infrastructure.Integrations;

namespace SenorArroz.Tests;

public sealed class GoogleContactsTests
{
    private static IOptions<GoogleContactsOptions> Config(bool dry = false) => Options.Create(
        new GoogleContactsOptions { Enabled = true, DryRun = dry, DailyLimit = 2, Account = "pos@example.com",
            ClientId = "test", ClientSecret = "test", RefreshToken = "test", TenantId = 1 });

    private sealed class Google : HttpMessageHandler
    {
        public bool WrongAccount, FailSecondPage, Truncated, Timeout;
        public List<JsonObject> Contacts { get; } = [];
        public List<string> Labels { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            static HttpResponseMessage Ok(object value) => new() { Content = JsonContent.Create(value) };
            switch (uri.AbsolutePath)
            {
                case "/token": return Ok(new { access_token = "test" });
                case "/v1/userinfo": return Ok(new { email_verified = true, email = WrongAccount ? "other@example.com" : "pos@example.com" });
                case "/v1/people/me/connections":
                    if (!uri.Query.Contains("pageToken=")) return Ok(new { nextPageToken = "next+", totalItems = Truncated ? 2 : 1 });
                    if (FailSecondPage) return new(HttpStatusCode.ServiceUnavailable);
                    return Ok(new { connections = new[] { new { phoneNumbers = new[] {
                        new { value = "+57 300-555-0001" }, new { value = "0057 3005550002" } } } } });
                case "/v1/contactGroups" when request.Method == HttpMethod.Get:
                    return Ok(new { contactGroups = new[] { new { groupType = "USER_CONTACT_GROUP",
                        name = "Clientes - Norte", resourceName = "contactGroups/norte" } } });
                case "/v1/contactGroups":
                    var body = await request.Content!.ReadFromJsonAsync<JsonObject>(ct);
                    Labels.Add(body!["contactGroup"]!["name"]!.GetValue<string>());
                    return Ok(new { resourceName = "contactGroups/new" });
                case "/v1/people:createContact":
                    Contacts.Add((await request.Content!.ReadFromJsonAsync<JsonObject>(ct))!);
                    if (Timeout) throw new TaskCanceledException();
                    return Ok(new { resourceName = "people/new" });
                default: throw new InvalidOperationException(uri.AbsolutePath);
            }
        }
    }

    [Fact]
    public async Task Blocks_writes_without_a_complete_verified_agenda()
    {
        var fake = new Google { WrongAccount = true };
        var client = new GoogleContactsClient(new HttpClient(fake), Config());
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ReadAgendaAsync(default));
        fake.WrongAccount = false;
        fake.FailSecondPage = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => client.ReadAgendaAsync(default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetGroupAsync("Sur", default));
        fake.FailSecondPage = false;
        fake.Truncated = true;
        await Assert.ThrowsAsync<InvalidDataException>(() => client.ReadAgendaAsync(default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetGroupAsync("Sur", default));
        fake.Truncated = false;
        var dry = new GoogleContactsClient(new HttpClient(fake), Config(true));
        var numbers = await dry.ReadAgendaAsync(default);
        Assert.True(numbers.SetEquals(["3005550001", "3005550002"]));
        await Assert.ThrowsAsync<InvalidOperationException>(() => dry.CreateContactAsync("Test", ["3005550003"], null, default));
        Assert.Empty(fake.Contacts);
        Assert.Empty(fake.Labels);
    }

    [GatewayPostgreSqlFact]
    public async Task Export_is_tenant_scoped_create_only_and_does_not_resend_an_uncertain_request()
    {
        var source = Environment.GetEnvironmentVariable("FLOW_POSTGRES_TEST_CONNECTION")!;
        var builder = new NpgsqlConnectionStringBuilder(source) { Pooling = false };
        Assert.Contains(builder.Host, new[] { "localhost", "127.0.0.1", "::1", "flow-postgres" });
        await using var admin = new NpgsqlConnection(source);
        await admin.OpenAsync();
        builder.Database = "contacts_" + Guid.NewGuid().ToString("N");
        await new NpgsqlCommand($"CREATE DATABASE {builder.Database}", admin).ExecuteNonQueryAsync();
        try
        {
            var tenant = new TestTenantContext();
            await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseNpgsql(builder.ConnectionString).Options, currentTenant: tenant, tenantExecutionContext: tenant);
            await db.Database.ExecuteSqlRawAsync("""
                CREATE SCHEMA app;
                CREATE FUNCTION app.is_system_scope() RETURNS boolean LANGUAGE sql AS 'SELECT false';
                CREATE FUNCTION app.current_tenant_id() RETURNS integer LANGUAGE sql AS 'SELECT 1';
                CREATE TABLE tenant(id int PRIMARY KEY);
                CREATE TABLE customer(tenant_id int, id int, name text, active bool, PRIMARY KEY(tenant_id,id));
                CREATE TABLE customer_phone(tenant_id int, customer_id int, id int, phone_normalized text, active bool, is_primary bool);
                CREATE TABLE address(tenant_id int, customer_id int, id int, is_primary bool, neighborhood_id int);
                CREATE TABLE neighborhood(tenant_id int, id int, name text);
                INSERT INTO tenant VALUES (1),(2);
                INSERT INTO customer SELECT 1,i,'Cliente '||i,i<>6 FROM generate_series(1,7) i;
                INSERT INTO customer VALUES (2,8,'Otro negocio',true);
                INSERT INTO customer_phone SELECT tenant_id,id,id,'300555000'||id,true,true FROM customer;
                INSERT INTO customer_phone VALUES (1,3,20,'3005550002',true,false),(1,4,21,'3005550010',true,false);
                INSERT INTO neighborhood VALUES (1,1,'Norte'),(1,2,'Sur');
                INSERT INTO address VALUES (1,4,1,true,2),(1,4,2,false,1),(1,5,3,true,1);
                """);
            var script = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Scripts/add_google_contacts_export.sql"));
            await db.Database.ExecuteSqlRawAsync(script);
            await db.Database.ExecuteSqlRawAsync(script);
            var google = new Google();
            var day = DateOnly.FromDateTime(DateTime.Today);
            Task Run(bool dry, int offset = 0)
            {
                var config = Config(dry);
                var client = new GoogleContactsClient(new HttpClient(google), config);
                return new GoogleContactsExport(db, tenant, client, config, NullLogger<GoogleContactsExport>.Instance)
                    .RunAsync(day.AddDays(offset), default);
            }
            await Run(true);
            Assert.Empty(google.Contacts);
            Assert.Empty(google.Labels);
            Assert.Equal(3, await db.Database.SqlQueryRaw<int>("SELECT candidates AS \"Value\" FROM google_contacts_run").SingleAsync());
            await Run(false);
            await Run(false);
            Assert.Equal(2, google.Contacts.Count);
            Assert.False(google.Contacts[0].ContainsKey("memberships"));
            Assert.Contains("contactGroups/norte", google.Contacts[1].ToJsonString());
            await Run(false, 1);
            Assert.Equal(["Clientes - Sur"], google.Labels);
            Assert.Equal(3, google.Contacts.Count);
            Assert.Equal("+573005550010", google.Contacts[2]["phoneNumbers"]![1]!["value"]!.GetValue<string>());
            Assert.Contains("contactGroups/new", google.Contacts[2].ToJsonString());
            await db.Database.ExecuteSqlRawAsync("""
                INSERT INTO customer VALUES (1,9,'Prueba',true);
                INSERT INTO customer_phone VALUES (1,9,9,'3005550009',true,true);
                """);
            google.Timeout = true;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(false, 2));
            google.Timeout = false;
            await Run(false, 2);
            Assert.Equal(4, google.Contacts.Count);
            Assert.Equal(1, await db.Database.SqlQueryRaw<int>("SELECT max(uncertain) AS \"Value\" FROM google_contacts_run").SingleAsync());
        }
        finally
        {
            await new NpgsqlCommand($"DROP DATABASE {builder.Database}", admin).ExecuteNonQueryAsync();
        }
    }
}
