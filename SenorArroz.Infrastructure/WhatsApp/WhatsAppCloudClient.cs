using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Common.Models;
using SenorArroz.Application.Options;

namespace SenorArroz.Infrastructure.WhatsApp;

public class WhatsAppCloudClient : IWhatsAppCloudClient
{
    private readonly HttpClient _httpClient;
    private readonly WhatsAppCloudOptions _options;
    private readonly ILogger<WhatsAppCloudClient> _logger;

    public WhatsAppCloudClient(
        HttpClient httpClient,
        IOptions<WhatsAppCloudOptions> options,
        ILogger<WhatsAppCloudClient> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<WhatsAppCloudTestResult> TestConnectionAsync(
        string phoneNumberId,
        string accessToken,
        CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            BuildGraphUrl($"{phoneNumberId}?fields=id,display_phone_number,verified_name"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        try
        {
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
                return new WhatsAppCloudTestResult(false, null, CreateMetaHttpError("test_connection", body, response.StatusCode, accessToken));

            using var document = JsonDocument.Parse(body);
            var display = TryGetString(document.RootElement, "display_phone_number");
            return new WhatsAppCloudTestResult(true, display, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return new WhatsAppCloudTestResult(false, null, CreateClientError("test_connection", ex, accessToken));
        }
    }

    public Task<WhatsAppCloudSendResult> SendTextMessageAsync(
        string phoneNumberId,
        string accessToken,
        string toPhoneNumber,
        string text,
        CancellationToken cancellationToken = default) =>
        SendContentAsync(phoneNumberId, accessToken, toPhoneNumber, "text", new { body = text }, null, cancellationToken);

    public Task<WhatsAppCloudSendResult> SendTextReplyAsync(string phoneNumberId, string accessToken, string recipient,
        string text, string quotedMessageId, CancellationToken ct) =>
        SendContentAsync(phoneNumberId, accessToken, recipient, "text", new { body = text }, quotedMessageId, ct);

    public Task<WhatsAppCloudSendResult> SendReactionAsync(string phoneNumberId, string accessToken, string recipient,
        string quotedMessageId, string emoji, CancellationToken ct) =>
        SendContentAsync(phoneNumberId, accessToken, recipient, "reaction", new { message_id = quotedMessageId, emoji }, null, ct);

    public Task<WhatsAppCloudSendResult> SendSharedContentAsync(string phoneNumberId, string accessToken, string recipient,
        string type, JsonElement content, CancellationToken cancellationToken) =>
        SendContentAsync(phoneNumberId, accessToken, recipient, type, content, null, cancellationToken);

    public Task<WhatsAppCloudSendResult> SendMediaReplyAsync(string phoneNumberId, string accessToken, string recipient,
        string mediaType, string mediaId, string? caption, string? fileName, string quotedMessageId, CancellationToken ct)
    {
        var type = NormalizeMediaType(mediaType);
        return SendContentAsync(phoneNumberId, accessToken, recipient, type, BuildMediaReference(type, mediaId, caption, fileName), quotedMessageId, ct);
    }

    private async Task<WhatsAppCloudSendResult> SendContentAsync(string phoneNumberId, string accessToken,
        string recipient, string type, object content, string? quotedMessageId, CancellationToken cancellationToken)
    {
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                if (attempt > 0)
                    await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);

                using var request = new HttpRequestMessage(HttpMethod.Post, BuildGraphUrl($"{phoneNumberId}/messages"));
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                request.Content = CreateMessageContent(recipient, type, content, quotedMessageId);

                using var response = await _httpClient.SendAsync(request, cancellationToken);
                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    var error = CreateMetaHttpError($"send_{type}", body, response.StatusCode, accessToken, out var providerCode);
                    if (attempt == 0 && type == "text" && providerCode == 131000)
                        continue;

                    return new WhatsAppCloudSendResult(false, null, error);
                }

                using var document = JsonDocument.Parse(body);
                return new WhatsAppCloudSendResult(true, TryGetFirstMessageId(document.RootElement), null);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return new WhatsAppCloudSendResult(false, null, CreateClientError($"send_{type}", ex, accessToken));
        }
    }

    public async Task<WhatsAppCloudSendResult> SendUrlButtonMessageAsync(string phoneNumberId, string accessToken, string toPhoneNumber, string body, string buttonText, string url, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, BuildGraphUrl($"{phoneNumberId}/messages"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Content = CreateMessageContent(toPhoneNumber, "interactive", new
        {
            type = "cta_url",
            body = new { text = body },
            action = new { name = "cta_url", parameters = new { display_text = buttonText, url } }
        });
        try
        {
            using var response = await _httpClient.SendAsync(request, cancellationToken); var json = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode) return new(false, null, CreateMetaHttpError("send_url_button", json, response.StatusCode, accessToken));
            using var document = JsonDocument.Parse(json); return new(true, TryGetFirstMessageId(document.RootElement), null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        { return new(false, null, CreateClientError("send_url_button", ex, accessToken)); }
    }

    public async Task<WhatsAppCloudSendResult> SendReplyButtonsMessageAsync(string phoneNumberId,string accessToken,string toPhoneNumber,string body,IReadOnlyList<WhatsAppReplyButton> buttons,CancellationToken cancellationToken=default)
    {
        var safe=buttons.Take(3).Select(x=>new{type="reply",reply=new{id=x.Id[..Math.Min(256,x.Id.Length)],title=x.Title[..Math.Min(20,x.Title.Length)]}}).ToArray();
        if(safe.Length==0)return new(false,null,"Se requiere al menos un botón.");
        using var request = new HttpRequestMessage(HttpMethod.Post, BuildGraphUrl($"{phoneNumberId}/messages"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Content = CreateMessageContent(toPhoneNumber, "interactive", new
        {
            type = "button",
            body = new { text = body },
            action = new { buttons = safe }
        });
        try{using var response=await _httpClient.SendAsync(request,cancellationToken);var json=await response.Content.ReadAsStringAsync(cancellationToken);if(!response.IsSuccessStatusCode)return new(false,null,CreateMetaHttpError("send_reply_buttons",json,response.StatusCode,accessToken));using var document=JsonDocument.Parse(json);return new(true,TryGetFirstMessageId(document.RootElement),null);}catch(Exception ex)when(ex is HttpRequestException or TaskCanceledException or JsonException){return new(false,null,CreateClientError("send_reply_buttons",ex,accessToken));}
    }

    public async Task<WhatsAppCloudSendResult> SendListMessageAsync(string phoneNumberId, string accessToken, string to,
        string body, string button, IReadOnlyList<WhatsAppListOption> options, CancellationToken cancellationToken = default)
    {
        if (options.Count is < 1 or > 10) return new(false, null, "La lista debe tener entre una y diez opciones.");
        using var request = new HttpRequestMessage(HttpMethod.Post, BuildGraphUrl($"{phoneNumberId}/messages"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Content = CreateMessageContent(to, "interactive", new
        {
            type = "list",
            body = new { text = body },
            action = new
            {
                button,
                sections = new[] { new { rows = options.Select(x => new { id = x.Id, title = x.Title, description = x.Description }).ToArray() } }
            }
        });
        try
        {
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode) return new(false, null, CreateMetaHttpError("send_list", json, response.StatusCode, accessToken));
            using var document = JsonDocument.Parse(json);
            return new(true, TryGetFirstMessageId(document.RootElement), null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return new(false, null, CreateClientError("send_list", ex, accessToken));
        }
    }

    public async Task<WhatsAppCloudSendResult> SendImageLinkMessageAsync(string phoneNumberId, string accessToken, string toPhoneNumber, string imageUrl, string? caption, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, BuildGraphUrl($"{phoneNumberId}/messages")); request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Content = CreateMessageContent(toPhoneNumber, "image", new { link = imageUrl, caption });
        try { using var response = await _httpClient.SendAsync(request, cancellationToken); var json = await response.Content.ReadAsStringAsync(cancellationToken); if (!response.IsSuccessStatusCode) return new(false, null, CreateMetaHttpError("send_image_link", json, response.StatusCode, accessToken)); using var doc = JsonDocument.Parse(json); return new(true, TryGetFirstMessageId(doc.RootElement), null); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException) { return new(false, null, CreateClientError("send_image_link", ex, accessToken)); }
    }

    public async Task<WhatsAppCloudSendResult> SendFlowMessageAsync(string phoneNumberId,string accessToken,string toPhoneNumber,string body,string buttonText,string flowId,string flowToken,string initialScreen,CancellationToken cancellationToken=default)
    {
        using var request=new HttpRequestMessage(HttpMethod.Post,BuildGraphUrl($"{phoneNumberId}/messages"));
        request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",accessToken);
        request.Content = CreateMessageContent(toPhoneNumber, "interactive", new
        {
            type = "flow",
            body = new { text = body },
            action = new
            {
                name = "flow",
                parameters = new
                {
                    flow_message_version = "3",
                    flow_token = flowToken,
                    flow_id = flowId,
                    flow_cta = buttonText,
                    flow_action = "data_exchange"
                }
            }
        });
        try
        {
            using var response=await _httpClient.SendAsync(request,cancellationToken);
            var json=await response.Content.ReadAsStringAsync(cancellationToken);
            if(!response.IsSuccessStatusCode)return new(false,null,CreateMetaHttpError("send_flow",json,response.StatusCode,accessToken));
            using var document=JsonDocument.Parse(json);
            return new(true,TryGetFirstMessageId(document.RootElement),null);
        }
        catch(Exception ex)when(ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return new(false,null,CreateClientError("send_flow",ex,accessToken));
        }
    }

    public async Task<WhatsAppCloudTemplateSyncResult> GetMessageTemplatesAsync(
        string businessAccountId,
        string accessToken,
        CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            BuildGraphUrl($"{businessAccountId}/message_templates?fields=id,name,language,category,status,components&limit=100"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        try
        {
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
                return new WhatsAppCloudTemplateSyncResult(false, [], CreateMetaHttpError("get_templates", body, response.StatusCode, accessToken));

            using var document = JsonDocument.Parse(body);
            if (!document.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                return new WhatsAppCloudTemplateSyncResult(true, [], null);

            var templates = new List<WhatsAppCloudTemplate>();
            foreach (var element in data.EnumerateArray())
            {
                var id = TryGetString(element, "id");
                var name = TryGetString(element, "name");
                var language = TryGetString(element, "language");
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(language))
                    continue;

                var componentsJson = element.TryGetProperty("components", out var components)
                    ? components.GetRawText()
                    : "[]";

                templates.Add(new WhatsAppCloudTemplate(
                    id,
                    name,
                    language,
                    TryGetString(element, "category") ?? string.Empty,
                    TryGetString(element, "status") ?? string.Empty,
                    componentsJson));
            }

            return new WhatsAppCloudTemplateSyncResult(true, templates, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return new WhatsAppCloudTemplateSyncResult(false, [], CreateClientError("get_templates", ex, accessToken));
        }
    }

    public Task<WhatsAppCloudSendResult> SendTemplateMessageAsync(
        string phoneNumberId, string accessToken, string recipient, string templateName, string language,
        IReadOnlyList<string> parameters, CancellationToken cancellationToken = default) =>
        SendReplyTemplateMessageAsync(phoneNumberId, accessToken, recipient, templateName, language,
            parameters, [], cancellationToken);

    public Task<WhatsAppCloudSendResult> SendPrivateLinkAsync(string phoneNumberId, string accessToken,
        string recipient, string templateName, string language, string suffix, CancellationToken ct) =>
        SendTemplateCoreAsync(phoneNumberId, accessToken, recipient, templateName, language, [], [], suffix, ct);

    public Task<WhatsAppCloudSendResult> SendReplyTemplateMessageAsync(
        string phoneNumberId, string accessToken, string toPhoneNumber, string templateName, string language,
        IReadOnlyList<string> parameters, IReadOnlyList<string> replies, CancellationToken cancellationToken = default) =>
        SendTemplateCoreAsync(phoneNumberId, accessToken, toPhoneNumber, templateName, language, parameters, replies, null, cancellationToken);

    private async Task<WhatsAppCloudSendResult> SendTemplateCoreAsync(
        string phoneNumberId,
        string accessToken,
        string toPhoneNumber,
        string templateName,
        string language,
        IReadOnlyList<string> parameters,
        IReadOnlyList<string> replies,
        string? urlSuffix,
        CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, BuildGraphUrl($"{phoneNumberId}/messages"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        var template = new Dictionary<string, object>
        {
            ["name"] = templateName,
            ["language"] = new { code = language }
        };
        var components = new List<object>();
        if (parameters.Count > 0)
            components.Add(new
            {
                type = "body",
                parameters = parameters.Select(x => new { type = "text", text = x ?? string.Empty }).ToArray()
            });
        if (urlSuffix != null)
            components.Add(new { type = "button", sub_type = "url", index = "0",
                parameters = new[] { new { type = "text", text = urlSuffix } } });
        components.AddRange(replies.Select((payload, index) => new
        {
            type = "button",
            sub_type = "quick_reply",
            index = index.ToString(System.Globalization.CultureInfo.InvariantCulture),
            parameters = new[] { new { type = "payload", payload } }
        }));
        if (components.Count > 0) template["components"] = components;
        request.Content = CreateMessageContent(toPhoneNumber, "template", template);

        try
        {
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
                return new WhatsAppCloudSendResult(false, null, CreateMetaHttpError("send_template", body, response.StatusCode, accessToken));

            using var document = JsonDocument.Parse(body);
            return new WhatsAppCloudSendResult(true, TryGetFirstMessageId(document.RootElement), null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return new WhatsAppCloudSendResult(false, null, CreateClientError("send_template", ex, accessToken));
        }
    }

    public async Task<WhatsAppCloudSendResult> SendAuthenticationTemplateMessageAsync(
        string phoneNumberId,
        string accessToken,
        string toPhoneNumber,
        string templateName,
        string language,
        string code,
        CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, BuildGraphUrl($"{phoneNumberId}/messages"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Content = JsonContent.Create(new
        {
            messaging_product = "whatsapp",
            to = toPhoneNumber,
            type = "template",
            template = new
            {
                name = templateName,
                language = new { code = language },
                components = new object[]
                {
                    new
                    {
                        type = "body",
                        parameters = new[] { new { type = "text", text = code } }
                    },
                    new
                    {
                        type = "button",
                        sub_type = "url",
                        index = "0",
                        parameters = new[] { new { type = "text", text = code } }
                    }
                }
            }
        });

        try
        {
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _ = ExtractMetaProviderMessage(body, out var providerCode);
                _logger.LogWarning("Meta WhatsApp authentication request failed StatusCode={StatusCode} ProviderCode={ProviderCode}",
                    (int)response.StatusCode, providerCode);
                return new WhatsAppCloudSendResult(false, null, $"Meta WhatsApp HTTP {(int)response.StatusCode}: authentication_request_rejected");
            }

            using var document = JsonDocument.Parse(body);
            return new WhatsAppCloudSendResult(true, TryGetFirstMessageId(document.RootElement), null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return new WhatsAppCloudSendResult(false, null, CreateClientError("send_authentication_template", ex, accessToken));
        }
    }

    public async Task<WhatsAppCloudUploadMediaResult> UploadMediaAsync(
        string phoneNumberId,
        string accessToken,
        byte[] content,
        string fileName,
        string contentType,
        CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, BuildGraphUrl($"{phoneNumberId}/media"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("whatsapp"), "messaging_product");
        var bytes = new ByteArrayContent(content);
        bytes.Headers.ContentType = new MediaTypeHeaderValue(string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType);
        form.Add(bytes, "file", string.IsNullOrWhiteSpace(fileName) ? "archivo" : fileName);
        request.Content = form;

        try
        {
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
                return new WhatsAppCloudUploadMediaResult(false, null, CreateMetaHttpError("upload_media", body, response.StatusCode, accessToken));

            using var document = JsonDocument.Parse(body);
            return new WhatsAppCloudUploadMediaResult(true, TryGetString(document.RootElement, "id"), null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return new WhatsAppCloudUploadMediaResult(false, null, CreateClientError("upload_media", ex, accessToken));
        }
    }

    public async Task<WhatsAppCloudSendResult> SendMediaMessageAsync(
        string phoneNumberId,
        string accessToken,
        string toPhoneNumber,
        string mediaType,
        string mediaId,
        string? caption,
        string? fileName,
        CancellationToken cancellationToken = default)
    {
        var normalizedType = NormalizeMediaType(mediaType);
        using var request = new HttpRequestMessage(HttpMethod.Post, BuildGraphUrl($"{phoneNumberId}/messages"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Content = CreateMessageContent(toPhoneNumber, normalizedType, BuildMediaReference(normalizedType, mediaId, caption, fileName));

        try
        {
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
                return new WhatsAppCloudSendResult(false, null, CreateMetaHttpError("send_media", body, response.StatusCode, accessToken));

            using var document = JsonDocument.Parse(body);
            return new WhatsAppCloudSendResult(true, TryGetFirstMessageId(document.RootElement), null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return new WhatsAppCloudSendResult(false, null, CreateClientError("send_media", ex, accessToken));
        }
    }

    public async Task<WhatsAppCloudMediaInfoResult> GetMediaInfoAsync(
        string mediaId,
        string accessToken,
        CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, BuildGraphUrl(mediaId));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        try
        {
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
                return new WhatsAppCloudMediaInfoResult(false, mediaId, null, null, null, null, CreateMetaHttpError("get_media_info", body, response.StatusCode, accessToken));

            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            return new WhatsAppCloudMediaInfoResult(
                true,
                TryGetString(root, "id") ?? mediaId,
                TryGetString(root, "url"),
                TryGetString(root, "mime_type"),
                TryGetString(root, "sha256"),
                TryGetLong(root, "file_size"),
                null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return new WhatsAppCloudMediaInfoResult(false, mediaId, null, null, null, null, CreateClientError("get_media_info", ex, accessToken));
        }
    }

    public async Task<WhatsAppCloudDownloadedMedia> DownloadMediaAsync(
        string downloadUrl,
        string accessToken,
        CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, downloadUrl);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        try
        {
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                return new WhatsAppCloudDownloadedMedia(false, null, null, CreateMetaHttpError("download_media", body, response.StatusCode, accessToken));
            }

            var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            var contentType = response.Content.Headers.ContentType?.MediaType;
            return new WhatsAppCloudDownloadedMedia(true, bytes, contentType, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new WhatsAppCloudDownloadedMedia(false, null, null, CreateClientError("download_media", ex, accessToken));
        }
    }

    private string BuildGraphUrl(string path)
    {
        var baseUrl = (_options.BaseUrl ?? "https://graph.facebook.com").TrimEnd('/');
        var version = string.IsNullOrWhiteSpace(_options.GraphApiVersion) ? "v20.0" : _options.GraphApiVersion.Trim('/');
        return $"{baseUrl}/{version}/{path.TrimStart('/')}";
    }

    private string CreateMetaHttpError(string operation, string body, HttpStatusCode statusCode, string accessToken) =>
        CreateMetaHttpError(operation, body, statusCode, accessToken, out _);

    private string CreateMetaHttpError(string operation, string body, HttpStatusCode statusCode, string accessToken, out long? providerCode)
    {
        providerCode = null;
        if (operation == "send_flow")
        {
            _logger.LogWarning("Meta WhatsApp Flow request failed StatusCode={StatusCode}", (int)statusCode);
            return $"Meta WhatsApp HTTP {(int)statusCode}: flow_request_rejected";
        }
        var safeBody = Sanitize(body, accessToken);
        var providerMessage = ExtractMetaProviderMessage(safeBody, out providerCode);
        _logger.LogWarning(
            "Meta WhatsApp request failed Operation={Operation} StatusCode={StatusCode} ProviderError={ProviderError} ResponseBody={ResponseBody}",
            operation,
            (int)statusCode,
            providerMessage,
            safeBody);

        return $"Meta WhatsApp HTTP {(int)statusCode}: {providerMessage} | body: {safeBody}";
    }

    private string CreateClientError(string operation, Exception exception, string accessToken)
    {
        var failureType = exception switch
        {
            TaskCanceledException => "timeout",
            HttpRequestException => "network_error",
            JsonException => "invalid_response",
            _ => "client_error"
        };
        var safeMessage = operation is "send_flow" or "send_authentication_template"
            ? failureType : Sanitize(exception.Message, accessToken);
        _logger.LogWarning(
            "Meta WhatsApp client failure Operation={Operation} FailureType={FailureType} ExceptionType={ExceptionType} Error={ProviderError}",
            operation,
            failureType,
            exception.GetType().Name,
            safeMessage);
        return $"Meta WhatsApp {failureType}: {safeMessage}";
    }

    private static string ExtractMetaProviderMessage(string body, out long? providerCode)
    {
        providerCode = null;
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("error", out var error))
            {
                if (error.ValueKind == JsonValueKind.String) return error.GetString() ?? body;
                if (error.ValueKind != JsonValueKind.Object) return body;
                var message = TryGetString(error, "message");
                var type = TryGetString(error, "type");
                var userMessage = TryGetString(error, "error_user_msg");
                providerCode = TryGetLong(error, "code");
                var subcode = error.TryGetProperty("error_subcode", out var subcodeElement) ? subcodeElement.ToString() : null;
                var details = string.Join(", ", new[]
                {
                    type is null ? null : $"type={type}",
                    providerCode is null ? null : $"code={providerCode}",
                    subcode is null ? null : $"subcode={subcode}"
                }.Where(x => !string.IsNullOrWhiteSpace(x)));
                var primary = string.Join(" ", new[] { message, userMessage }.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct());
                if (!string.IsNullOrWhiteSpace(primary))
                    return string.IsNullOrWhiteSpace(details) ? primary : $"{primary} [{details}]";
            }
        }
        catch (JsonException)
        {
            // The raw provider body is retained by the caller.
        }

        return string.IsNullOrWhiteSpace(body) ? "Respuesta de error vacía de Meta." : body;
    }

    private static string Sanitize(string? value, string? accessToken)
    {
        if (string.IsNullOrEmpty(value))
            return "<empty>";

        var safe = value;
        if (!string.IsNullOrWhiteSpace(accessToken))
            safe = safe.Replace(accessToken, "[REDACTED]", StringComparison.Ordinal);
        safe = Regex.Replace(safe, "(?i)(Authorization\\s*[:=]\\s*Bearer\\s+)[^\\s\\\"']+", "$1[REDACTED]");
        safe = Regex.Replace(safe, "(?i)(\\\"access_token\\\"\\s*:\\s*\\\")[^\\\"]*(\\\")", "$1[REDACTED]$2");
        safe = Regex.Replace(safe, "(?i)(access_token=)[^&\\s\\\"']+", "$1[REDACTED]");
        return safe;
    }

    private static string? TryGetString(JsonElement element, string propertyName)
    {
        return element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static long? TryGetLong(JsonElement element, string propertyName)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(propertyName, out var value))
            return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number))
            return number;
        if (value.ValueKind == JsonValueKind.String && long.TryParse(value.GetString(), out var parsed))
            return parsed;
        return null;
    }

    private static string? TryGetFirstMessageId(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("messages", out var messages) || messages.ValueKind != JsonValueKind.Array)
            return null;

        var first = messages.EnumerateArray().FirstOrDefault();
        return first.ValueKind == JsonValueKind.Object ? TryGetString(first, "id") : null;
    }

    private static JsonContent CreateMessageContent(string destination, string type, object message, string? quotedMessageId = null)
    {
        var isBsuid = Regex.IsMatch(destination, @"\A[A-Z]{2}\.(?:ENT\.)?[A-Za-z0-9]+\z");
        var payload = new Dictionary<string, object>
        {
            ["messaging_product"] = "whatsapp",
            [isBsuid ? "recipient" : "to"] = destination,
            ["type"] = type,
            [type] = message
        };
        if (quotedMessageId is not null) payload["context"] = new { message_id = quotedMessageId };
        return JsonContent.Create(payload);
    }

    private static Dictionary<string, string> BuildMediaReference(string mediaType, string mediaId, string? caption, string? fileName)
    {
        var media = new Dictionary<string, string> { ["id"] = mediaId };
        if (mediaType is "image" or "video" or "document" && NullIfWhiteSpace(caption) is { } mediaCaption)
            media["caption"] = mediaCaption;
        if (mediaType == "document" && NullIfWhiteSpace(fileName) is { } documentName)
            media["filename"] = documentName;
        return media;
    }

    private static string NormalizeMediaType(string mediaType)
    {
        var value = (mediaType ?? string.Empty).Trim().ToLowerInvariant();
        return value is "image" or "audio" or "video" or "document" or "sticker"
            ? value
            : "document";
    }

    private static string? NullIfWhiteSpace(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

}
