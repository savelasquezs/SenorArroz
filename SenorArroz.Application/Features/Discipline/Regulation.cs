using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Common.Models;

namespace SenorArroz.Application.Features.Discipline;

public record Rule(string Code, int Page, string Text);
public record Suggestion(string Code, string Reason, string Question);
public record Assessment(string Mode, Suggestion[] Items, string? Message = null);

public static class Regulation
{
    public const string Version = "2026-07-31";
    public static readonly IReadOnlyDictionary<string, Rule> Catalog = Load();
    private static IReadOnlyDictionary<string, Rule> Load()
    {
        using var stream = typeof(Regulation).Assembly.GetManifestResourceStream("discipline.rit-2026-07.json")!;
        return JsonSerializer.Deserialize<Rule[]>(stream)!.ToDictionary(x => x.Code);
    }

    static string Normalize(string input) => new(input.ToLowerInvariant().Normalize(NormalizationForm.FormD)
        .Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark).ToArray());
    static readonly Dictionary<string,string[]> Topics = new()
    {
        ["retraso|tarde|tardanza|retardo|puntual|marcacion|llego .{1,24}despues"] = ["117.1","124.1","117.13"],
        ["permanencia|parada|ubicacion|gps|desvio|ruta"] = ["118.22","124.20"],
        ["celular|llamada|telefono"] = ["117.12","124.3","124.16"],
        ["conducia|conduciendo|transito|impruden"] = ["117.24","124.21"],
        ["insult|groser|irrespet|despect|maltrato|sobrenombre"] = ["117.5","124.15","124.27"],
        ["uniforme|dotacion"] = ["117.6","124.2"],
        ["inasistencia|ausencia|falto al trabajo"] = ["117.13","118.7","124.13"]
    };

    public static bool WrittenFirst(string code) => code.StartsWith("124.",StringComparison.Ordinal)
        && int.TryParse(code.AsSpan(4),out var n) && n is >=1 and <=12 or 17 or 19 or 22 or 23 or 26 or 27 or >=29 and <=32 or >=44 and <=47;

    public static bool Allowed(string code, string story)
    {
        if (!Catalog.ContainsKey(code)) return false;
        if (code != "124.1") return true;
        var text = Normalize(story);
        if (Regex.IsMatch(text, @"mas de (30|treinta)|\b(una hora|[1-9]\d* horas?)\b")) return false;
        var match = Regex.Match(text, @"\b(\d{1,6})\s*min");
        return !match.Success || int.Parse(match.Groups[1].Value) is >= 10 and <= 30;
    }

    public static async Task<Assessment> Review(string story, IAiChatProvider? provider, string? model, string? key, CancellationToken ct,
        bool reviewRoute = false)
    {
        var text = Normalize(story);
        var topics = Topics.Where(x => Regex.IsMatch(text,x.Key)).SelectMany(x => x.Value).Distinct().ToArray();
        if (reviewRoute && !topics.Contains("124.20")) topics = ["118.22","124.20",..topics];
        if (!reviewRoute && topics.Contains("124.20") && !Regex.IsMatch(text,"desvi|apag|cerr[oa] la aplicacion|manipul|abandono"))
            return new("context", [], "Sin una incidencia vinculada no se puede contrastar la parada con la ruta y los horarios del día.");
        var minutes = Regex.Match(text,@"\b(\d{1,4})\s*min");
        var knownWords = Regex.Matches(text,@"\b[a-z]{5,}\b").Select(m=>m.Value).ToHashSet();
        var candidates = Catalog.Values.Where(r=>Allowed(r.Code,story))
            .Where(r=>r.Code switch {
                "124.1" => topics.Contains("117.1") && minutes.Success,
                "117.13" => Regex.IsMatch(text,"avis|report|inform|ausencia"),
                "124.3" => topics.Contains("117.12") && !Regex.IsMatch(text,"reiter|varias veces|repetid"),
                "124.16" => Regex.IsMatch(text,"reiter|varias veces|repetid") && Regex.IsMatch(text,"afect|interrump"),
                "124.21" or "117.24" => topics.Contains("117.24"),
                "118.22" or "124.20" => topics.Contains("124.20"),
                _ => true })
            .Select(r=>new { Rule=r, Rank=Array.IndexOf(topics,r.Code),
                Words=Regex.Matches(Normalize(r.Text),@"\b[a-z]{5,}\b").Select(m=>m.Value).Distinct().Where(knownWords.Contains).ToArray() })
            .Where(x=>x.Rank>=0 || x.Words.Length>=2).OrderBy(x=>x.Rank<0?99:x.Rank).ThenByDescending(x=>x.Words.Length)
            .Take(10).ToArray();
        var warning=topics.Contains("117.12") && !reviewRoute
            ? "El uso del celular por sí solo no determina la falta. Verifica si fue personal, si se repitió y qué efecto tuvo en el servicio."
            : reviewRoute ? "La permanencia no coincide con los horarios registrados de almuerzo ni de permisos aprobados. Falta aclarar el motivo de la parada."
            : topics.Contains("117.1") && !Allowed("124.1",story)
            ? "El numeral 124.1 solo cubre retrasos de 10 a 30 minutos. Verifica el turno comunicado." : null;
        Assessment Manual() => new("local", candidates.Where(x=>x.Rank>=0).Take(3).Select(x=>
            reviewRoute && x.Rule.Code=="118.22"
                ? new Suggestion("118.22","Este numeral aplicaría si se confirma una diligencia personal durante el reparto.",
                    "¿Qué actividad realizó durante la parada y cómo se relacionaba con los pedidos?")
            : reviewRoute && x.Rule.Code=="124.20"
                ? new Suggestion("124.20","Este numeral solo aplicaría si se acredita que se apartó de la ruta sin causa.",
                    "¿Qué circunstancia del recorrido motivó la parada?")
            : new Suggestion(x.Rule.Code,x.Rule.Code switch {
                "117.1"=>"El reporte menciona un posible incumplimiento del horario.",
                "124.1"=>"Los minutos reportados están entre 10 y 30. Falta valorar la justificación.",
                "117.12"=>"El RIT exige uso responsable del dispositivo durante la jornada.",
                "124.3"=>"Solo aplica al uso personal ocasional sin afectación a la operación.",
                "124.16"=>"Exige uso personal reiterado con afectación a la atención o la operación.",
                "124.20" or "118.22"=>"Se reporta una posible alteración del recorrido o rastreo.",
                "124.15" or "117.5" or "124.27"=>"El relato alude al trato entre personas.",
                _=>"Coincidencia temática con el relato. Revisa las condiciones del numeral."},
                "¿Qué prueba confirma la conducta y qué explicación falta escuchar?")).ToArray(),
                warning ?? "Revisión local. También puedes buscar por palabra o numeral.");
        if (provider == null || string.IsNullOrWhiteSpace(model) || string.IsNullOrWhiteSpace(key) || candidates.Length==0) return Manual();

        // Only vocabulary from the regulation and derived categories leave the server.
        var context = new {
            permanencia = reviewRoute ? "Ruta asignada. Parada GPS fuera de los horarios registrados de almuerzo y permisos aprobados. Sin entrega registrada durante el intervalo. Motivo pendiente de aclarar." : null,
            temas = topics.Where(code=>candidates.Any(c=>c.Rule.Code==code)),
            rangoDeRetardo = minutes.Success && topics.Contains("117.1") ? (Allowed("124.1",story)?"10 a 30":"fuera de rango") : "desconocido",
            fragmentos = candidates.Select(x=>new { x.Rule.Code, x.Rule.Text, coincidencias=x.Words })
        };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var reply = await provider.GenerateAsync(new AiChatRequest(model,key,[
                new("system","Asiste al revisor del reglamento. Devuelve únicamente un array JSON válido, sin Markdown, de cero a tres objetos con code, reason y question en español. Conserva code como texto con el numeral exacto. Usa únicamente los códigos aportados. Explica la coincidencia temática y pregunta qué condición verificar. Los temas son indicios, nunca hechos probados. No inventes hechos, no califiques gravedad, no propongas sanciones ni repitas conductas." +
                    (reviewRoute ? " Hay señal GPS y una parada, sin desvío demostrado. Los horarios, permisos y entregas ya se contrastaron y se muestran aparte. Omítelos en la respuesta. Limita el 118.22 a diligencias personales y el 124.20 a desvíos sin causa. En reason indica en una frase breve bajo qué condición aplicaría cada numeral. En question pregunta por la actividad durante la parada o su relación con el recorrido, sin presuponer una falta." : "")),
                new("user",JsonSerializer.Serialize(context))],[],0),timeout.Token);
            if (reply.Error != null || string.IsNullOrWhiteSpace(reply.Text)) return Manual();
            var items=JsonSerializer.Deserialize<Suggestion[]>(reply.Text,JsonSerializerOptions.Web);
            if (items == null || (reviewRoute && items.Length == 0)) return Manual();
            var valid=items.Where(x=>x is {Reason.Length: >0 and <=400,Question.Length: >0 and <=300}
                    && !string.IsNullOrWhiteSpace(x.Reason) && !string.IsNullOrWhiteSpace(x.Question)
                    && candidates.Any(c=>c.Rule.Code==x.Code)
                    && (!reviewRoute || !Regex.IsMatch(Normalize(x.Question+" "+x.Reason),
                        "almuerz|descanso|permiso|horario|precision|autorizacion|apag|desactiv|desconex|manipul|interrupcion")))
                .DistinctBy(x=>x.Code).Take(3).ToArray();
            return valid.Length!=items.Length ? Manual() : new("ai",valid,warning ?? (valid.Length==0?"Sin coincidencias suficientes.":null));
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return Manual(); }
    }
}
