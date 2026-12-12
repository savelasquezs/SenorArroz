using System.Net.Http.Headers;
using System.Text.Json;

namespace SenorArroz.Infrastructure.Services;

public partial class OpenAiProvider
{
    public const int MaxTranscriptionBytes = 25_000_000;

    public async Task<string?> TranscribeAudioAsync(byte[] audio, string? fileName, string? mimeType, string apiKey, CancellationToken ct)
    {
        if (audio.Length is 0 or > MaxTranscriptionBytes) return null;
        var extension = Path.GetExtension(fileName)?.ToLowerInvariant();
        if (extension is not (".flac" or ".mp3" or ".mp4" or ".mpeg" or ".mpga" or ".m4a" or ".ogg" or ".wav" or ".webm"))
            extension = mimeType?.Split(';')[0].ToLowerInvariant() switch
            {
                "audio/ogg" or "audio/opus" => ".ogg",
                "audio/wav" or "audio/x-wav" => ".wav",
                "audio/mpeg" or "audio/mp3" => ".mp3",
                "audio/mp4" or "audio/aac" or "audio/x-m4a" => ".m4a",
                "audio/webm" => ".webm",
                "audio/flac" => ".flac",
                _ => null
            };
        if (extension is null) return null;

        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(audio);
        if (MediaTypeHeaderValue.TryParse(mimeType, out var contentType)) file.Headers.ContentType = contentType;
        form.Add(file, "file", "whatsapp" + extension);
        form.Add(new StringContent("gpt-transcribe"), "model");
        form.Add(new StringContent("es"), "languages[]");
        form.Add(new StringContent("Nota de voz de un cliente en español de Colombia. Transcribe lo que se oye. Conserva las negaciones y los nombres. Escribe los precios y números de dirección con cifras cuando sean claros."), "prompt");
        foreach (var keyword in new[] { "ropa vieja", "paisa", "carbonara", "chicharrón", "dúo", "piso", "apartamento" })
            form.Add(new StringContent(keyword), "keywords[]");

        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/audio/transcriptions") { Content = form };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        return json.RootElement.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String
            ? text.GetString()?.Trim() : null;
    }
}
