namespace SenorArroz.Domain.Helpers;

public static class WhatsAppMessagePreview
{
    public const int MaxLength = 500;

    public static string? Limit(string? text)
    {
        if (text is null || text.Length <= MaxLength)
            return text;

        var length = 0;
        var count = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (count == MaxLength)
                return text[..length];

            length += rune.Utf16SequenceLength;
            count++;
        }

        return text;
    }
}
