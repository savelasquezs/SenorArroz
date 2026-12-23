using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using SenorArroz.Application.Common.Helpers;

namespace SenorArroz.Infrastructure.Integrations;

public sealed class GoogleContactsOptions
{
    public bool Enabled { get; init; }
    public bool DryRun { get; init; } = true;
    public int TenantId { get; init; }
    public int DailyLimit { get; init; } = 100;
    public string Account { get; init; } = "";
    public string ClientId { get; init; } = "";
    public string ClientSecret { get; init; } = "";
    public string RefreshToken { get; init; } = "";
}

public sealed class GoogleContactsClient(HttpClient http, IOptions<GoogleContactsOptions> options)
{
    private const string People = "https://people.googleapis.com/v1/";
    private readonly GoogleContactsOptions config = options.Value;
    private readonly Dictionary<string, string> groups = new(StringComparer.OrdinalIgnoreCase);
    private bool agendaRead;

    public async Task<HashSet<string>> ReadAgendaAsync(CancellationToken ct)
    {
        agendaRead = false;
        http.DefaultRequestHeaders.Authorization = null;
        using var response = await http.PostAsync("https://oauth2.googleapis.com/token", new FormUrlEncodedContent(
            new Dictionary<string, string>
            {
                ["client_id"] = config.ClientId, ["client_secret"] = config.ClientSecret,
                ["refresh_token"] = config.RefreshToken, ["grant_type"] = "refresh_token"
            }), ct);
        var token = await ReadAsync(response, ct);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Required(token, "access_token"));
        var profile = await http.GetFromJsonAsync<JsonObject>("https://openidconnect.googleapis.com/v1/userinfo", ct);
        if (profile?["email_verified"]?.GetValue<bool>() != true ||
            !Required(profile, "email").Equals(config.Account, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("La cuenta de Google no corresponde al restaurante.");

        HashSet<string> phones = [];
        await foreach (var person in ListAsync("people/me/connections?personFields=phoneNumbers&sources=READ_SOURCE_TYPE_CONTACT", "connections", ct))
        {
            var numbers = person["phoneNumbers"]?.AsArray() ?? [];
            if (numbers.Count >= 100)
                throw new InvalidDataException("Posible truncamiento de teléfonos en Google.");
            foreach (var number in numbers)
            {
                foreach (var field in new[] { "canonicalForm", "value" })
                {
                    var raw = number?[field]?.GetValue<string>()?.Trim();
                    if (raw?.StartsWith("0057") == true) raw = raw[4..];
                    if (ColombianPhoneNormalizer.TryNormalize(raw, out var mobile))
                        phones.Add(mobile);
                }
            }
        }
        groups.Clear();
        if (!config.DryRun)
            await foreach (var group in ListAsync("contactGroups?groupFields=name,groupType", "contactGroups", ct))
                if (group["groupType"]?.GetValue<string>() == "USER_CONTACT_GROUP")
                    groups.TryAdd(Required(group, "name").Trim(), Required(group, "resourceName"));
        agendaRead = true;
        return phones;
    }

    public async Task<string?> GetGroupAsync(string? neighborhood, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(neighborhood)) return null;
        var name = $"Clientes - {neighborhood.Trim()}";
        if (groups.TryGetValue(name, out var id)) return id;
        var group = await CreateAsync("contactGroups", new { contactGroup = new { name } }, ct);
        return groups[name] = Required(group, "resourceName");
    }

    public async Task CreateContactAsync(string name, string[] phones, string? group, CancellationToken ct)
    {
        var person = new Dictionary<string, object>
        {
            ["names"] = new[] { new { givenName = name.Trim() } },
            ["phoneNumbers"] = phones.Select(n => new { value = "+57" + n, type = "mobile" })
        };
        if (group != null)
            person["memberships"] = new[] { "contactGroups/myContacts", group }
                .Select(id => new { contactGroupMembership = new { contactGroupResourceName = id } });
        var result = await CreateAsync("people:createContact?personFields=phoneNumbers", person, ct);
        Required(result, "resourceName");
    }

    private async IAsyncEnumerable<JsonObject> ListAsync(string path, string field,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        string? next = null;
        int? expected = null;
        var received = 0;
        HashSet<string> seen = [];
        do
        {
            var url = People + path + "&pageSize=1000";
            if (next != null) url += "&pageToken=" + Uri.EscapeDataString(next);
            using var response = await http.GetAsync(url, ct);
            var page = await ReadAsync(response, ct);
            expected ??= page["totalItems"]?.GetValue<int>();
            foreach (var row in page[field]?.AsArray() ?? [])
            {
                received++;
                yield return row?.AsObject() ?? throw new InvalidDataException();
            }
            next = page["nextPageToken"]?.GetValue<string>();
            if (!seen.Add(next ?? "")) throw new InvalidDataException("Paginación repetida de Google.");
        } while (!string.IsNullOrEmpty(next));
        if (expected.HasValue && received != expected.Value)
            throw new InvalidDataException("La cantidad recibida difiere de la informada por Google.");
    }

    private async Task<JsonObject> CreateAsync(string path, object body, CancellationToken ct)
    {
        if (!config.Enabled || config.DryRun || !agendaRead)
            throw new InvalidOperationException("Escritura deshabilitada.");
        using var response = await http.PostAsJsonAsync(People + path, body, ct);
        return await ReadAsync(response, ct);
    }

    private static async Task<JsonObject> ReadAsync(HttpResponseMessage response, CancellationToken ct) =>
        await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonObject>(ct)
        ?? throw new InvalidDataException("Respuesta vacía de Google.");

    private static string Required(JsonObject value, string key) =>
        value[key]?.GetValue<string>() is { Length: > 0 } text ? text : throw new InvalidDataException(key);
}
