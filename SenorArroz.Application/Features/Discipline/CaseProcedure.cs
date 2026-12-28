using SenorArroz.Application.Common.Helpers;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Exceptions;

namespace SenorArroz.Application.Features.Discipline;

public sealed record CaseStep(long Version, string Action, string? Text = null, DateTime? At = null, DateTime? Until = null,
    string[]? Findings = null, string? Review = null, bool Confirmed = false, string? Outcome = null, string? NotifyContact = null,
    DateOnly? VacationUntil = null);

public static class CaseProcedure
{
    public static string? ResultLabel(string? outcome) => outcome switch
    {
        "archive" => "Archivo sin sanción. Este expediente no genera antecedente disciplinario.",
        "sanction" => "Sanción con antecedente disciplinario en este expediente.",
        "sanctionNoRecord" => "Sanción sin antecedente disciplinario en este expediente.",
        _ => null
    };

    public static string? Closure(DisciplinaryCase row, CaseContent data)
    {
        if (row.State != "closed") return null;
        if (data.Publications.Any(p=>p.Kind=="warn" && p.DeliveredAt!=null)) return "Llamado de atención escrito comunicado. Sin sanción disciplinaria.";
        if (data.Publications.Count == 0) return "Borrador archivado sin sanción ni antecedente disciplinario.";
        return ResultLabel(data.Publications.LastOrDefault(p => p.ClosedAt.HasValue)?.Outcome);
    }

    public static DateOnly Day(DateTime utc) => DateOnly.FromDateTime(utc.AddHours(-5));

    public static DateOnly Earliest(DateTime start,int days)
    {
        return Earliest(Day(start),days);
    }

    private static DateOnly Earliest(DateOnly day,int days)
    {
        for(var count=0;count<days;)
        {
            day=day.AddDays(1);
            if(day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) && !ColombiaTimeHelper.IsColombianHoliday(day)) count++;
        }
        return day;
    }

    public static DateTime DefenseDeadline(DateTime received,int days,DateOnly? vacationUntil=null)
    {
        var day=Day(received);
        if(vacationUntil>day)day=vacationUntil.Value;
        var end=Earliest(day,days).ToDateTime(new TimeOnly(23,59,59,999));
        return ColombiaTimeHelper.ConvertColombiaToUtc(end);
    }

    private static void Check(bool allowed,string message)
    {
        if(!allowed) throw new BusinessException(message);
    }
    public static CasePublication? Apply(DisciplinaryCase row,CaseContent data,CaseStep input,DateTime now,string signer,DateOnly? effective,bool viaPortal=false,bool digital=false,int configuredDays=5)
    {
        var state=row.State;
        var text=input.Text?.Trim()??"";
        var last=data.Publications.LastOrDefault(p=>p.Kind is "warn" or "approve" or "decide" or "resolve");
        var opening=data.Publications.LastOrDefault(x=>x.Kind=="approve");
        var until=input.Until?.ToUniversalTime();
        if(input.VacationUntil is {} vacation)
        {
            Check(input.Action is "approve" or "deadline" && vacation>=Day(now) && vacation.Year<9999,
                "Indica el último día de vacaciones, hoy o una fecha posterior.");
            if(input.Action=="deadline")
            {
                Check(until==null,"Indica el fin de las vacaciones o un vencimiento manual.");
                until=DefenseDeadline(now,data.DefenseDays,vacation);
                text=$"Vacaciones hasta el {vacation:dd/MM/yyyy}. {text}".TrimEnd();
            }
        }
        Check(text.Length<=12000 && input.Review?.Length is not >1200,"Acorta el texto de la actuación.");
        Check(input.Version==row.Version && state!="closed","El expediente cambió o está cerrado.");
        if(last?.Kind=="warn")Check(input.Action=="deliver","El llamado solo admite registrar la entrega.");
        if(input.Action is not ("approve" or "deadline" or "warn"))Check(text.Length>0,"Registra la actuación y su fundamento.");
        string Result(string? existing = null)
        {
            var outcome = existing ?? input.Outcome;
            Check(ResultLabel(outcome) != null, "Selecciona el resultado e indica si el caso genera un antecedente disciplinario.");
            return outcome!;
        }
        CasePublication Replace(CasePublication copy)
        {
            data.Publications[data.Publications.IndexOf(last!)]=copy;
            return copy;
        }
        if(input.Action is "decide" or "resolve" || input.Action=="deliver" && state=="resolved")
            Result(input.Action=="deliver" ? last?.Outcome : null);
        if(input.Action=="verbal")
        {
            foreach(var line in text.ReplaceLineEndings("\n").Split('\n',StringSplitOptions.TrimEntries))
                Check(!line.Equals("Pregunta:",StringComparison.OrdinalIgnoreCase) && !line.Equals("Respuesta:",StringComparison.OrdinalIgnoreCase),
                    "Completa las preguntas y las respuestas del acta.");
        }
        void Deadline(DateTime start)
        {
            Check(input.Confirmed && until.HasValue && Day(until.Value)>=Earliest(start,data.DefenseDays) && until>now &&
                (data.Deadline==null || until>data.Deadline),
                $"El plazo de descargos es de {data.DefenseDays} días hábiles. Revisa los descansos y no reduzcas un plazo ya concedido.");
            data.Deadline=until;
        }
        CasePublication Publish(string kind)
        {
            var publication=new CasePublication(Guid.NewGuid(),kind,row.Version+1,now,signer,text,
                kind=="decide"?input.Findings!:[],kind=="decide"?input.Review:null,
                data.Files.Select(f=>f.Id).ToArray(),
                data.Facts.Where(f=>f.IncidentId.HasValue).Select(f=>f.IncidentId!.Value).ToArray(),
                Outcome:kind is "decide" or "resolve" ? input.Outcome : null,VacationUntil:input.VacationUntil);
            data.Publications.Add(publication);
            return publication;
        }
        switch(input.Action)
        {
            case "archive":
                Check(state=="draft","Solo se archiva directamente un borrador.");
                row.State="closed";
                break;
            case "correctTerm":
                Check(state=="approved" && input.Confirmed && opening is { DeliveredAt:null, Delivery:null } &&
                    data.Publications.Count==1 && data.Responses.Count==0 && data.Deadline==null &&
                    configuredDays is 3 or 5 && configuredDays!=data.DefenseDays,
                    "Solo se puede corregir el plazo de una apertura sin entregar ni consultar.");
                data.ReplacedOpenings.Add(opening!);
                data.Publications.Clear();
                data.DefenseDays=configuredDays;
                data.DraftKind="approve";
                row.State="draft";
                break;
            case "warn":
            case "approve":
                if(input.Action=="warn")
                {
                    Check(state=="draft" && data.DraftKind=="warn" && data.Publications.Count==0 &&
                        input.Outcome==null && until==null && !string.IsNullOrWhiteSpace(data.Guidance) && data.Guidance.Length<=600,
                        "Revisa el llamado y escribe la orientación concreta para el trabajador.");
                    Check(data.Facts.All(f=>f.Articles.Any(Regulation.WrittenFirst) &&
                        f.Articles.All(code=>!code.StartsWith("124.") || Regulation.WrittenFirst(code))),
                        "Cada hecho necesita un numeral del artículo 124 que contemple llamado escrito. Revisa la escala del RIT.");
                    text=data.Guidance!.Trim();
                }
                else Check(data.DraftKind!="warn","Cambia el tipo de comunicación antes de aprobar una apertura.");
                Check(state is "draft" or "amending" && input.Confirmed,"Comprueba el contenido y los soportes antes de aprobar.");
                Check(effective.HasValue && !string.IsNullOrWhiteSpace(data.Employer) && !string.IsNullOrWhiteSpace(signer) &&
                    data.Regulation==Regulation.Version,"Falta validar el empleador, la firma o la vigencia del reglamento.");
                Check(data.Facts.Count>0 && data.Facts.All(f=>f.Day>=effective && f.Day<=Day(now) && !string.IsNullOrWhiteSpace(f.Story)
                    && f.Articles.Length>0 && f.Articles.All(c=>Regulation.Allowed(c,f.Story)) &&
                    (f.IncidentId!=null || data.Files.Any(a=>a.FactId==f.Id))),
                    "Confirma fecha, vigencia, relato, fundamento y al menos un soporte por hecho.");
                Check(state!="amending" || data.Files.Any(f=>!opening!.Files.Contains(f.Id)),"Añade la prueba nueva antes de emitir otra apertura.");
                row.State="approved";
                data.Deadline=null;
                return Publish(input.Action);
            case "deliver":
                Check(state is "approved" or "decided" or "resolved" && last!=null && last.DeliveredAt==null,"No hay una comunicación pendiente.");
                var at=input.At?.ToUniversalTime();
                Check(input.Confirmed && at!=null && at>=last!.At.AddSeconds(-59) && at<=now,
                    "Confirma la fecha real y la entrega de todos los anexos después de la emisión.");
                if(last!.Kind=="warn")
                {
                    Check(state=="approved" && until==null && input.Outcome==null,"El llamado no establece plazo ni sanción.");
                    row.State="closed";
                    return Replace(last with {DeliveredAt=at,Receipt=text,ClosedAt=now,
                        Delivery=new(Guid.NewGuid(),digital ? "Portal privado" : "Personal",null,signer)});
                }
                if(state=="approved")
                {
                    if(last!.VacationUntil is {} end)
                    {
                        var minimum=DefenseDeadline(at!.Value,data.DefenseDays,end);
                        until??=minimum;
                        Check(until>=minimum,"Respeta los días hábiles de defensa después de las vacaciones.");
                    }
                    if(until!=null)Deadline(at!.Value);
                    row.State="waiting";
                }
                else if(state=="decided")
                {
                    Check(until>now && until>at,"Indica un plazo de impugnación vigente.");
                    data.ReviewUntil=until;
                    row.State=data.Publications.Any(p=>p.Kind=="appeal" && p.Version>last!.Version)?"appealed":"review";
                }
                else row.State="closed";
                return Replace(last! with
                {
                    DeliveredAt=at, Receipt=text,
                    Delivery=new(Guid.NewGuid(), digital ? "Portal privado" : "Personal", state=="resolved" ? null : until, signer),
                    ClosedAt=state=="resolved" ? now : null,
                    Outcome=state=="resolved" ? last!.Outcome ?? input.Outcome : last!.Outcome
                });
            case "deadline":
                Check(state=="waiting" && opening?.DeliveredAt!=null,"Primero registra la entrega.");
                Deadline(now);
                text=$"Plazo para descargos hasta el {until!.Value.AddHours(-5):dd/MM/yyyy HH:mm} (Colombia). {text}";
                return Publish("deadline");
            case "amend":
                Check(state is "waiting" or "approved","Solo una apertura admite traslado de pruebas nuevas.");
                row.State="amending";
                break;
            case "response":
            case "verbal":
            case "requestVerbal":
                Check(state=="waiting" || viaPortal && state=="approved","No se están recibiendo descargos en este estado.");
                return Publish(input.Action);
            case "decide":
                Check(state=="waiting" && data.Deadline<=now && input.Confirmed,"Comprueba el plazo de defensa y valora la respuesta antes de decidir.");
                Check(data.History.FindLastIndex(x=>x.Kind=="requestVerbal")<=data.History.FindLastIndex(x=>x.Kind=="verbal"),
                    "Hay una diligencia verbal pendiente.");
                Check(input.Findings?.Length==data.Facts.Count && input.Findings.All(f=>!string.IsNullOrWhiteSpace(f)&&f.Length<=2000)
                    && !string.IsNullOrWhiteSpace(input.Review),"Motiva cada hecho y registra cómo y ante quién se puede impugnar.");
                row.State="decided";
                return Publish("decide");
            case "appeal":
                Check(state is "review" or "appealed" || viaPortal && state=="decided","La decisión debe haberse comunicado.");
                if(state!="decided")row.State="appealed";
                return Publish("appeal");
            case "resolve":
                Check(state=="appealed" && input.Confirmed && data.ReviewUntil<=now,"Valora las impugnaciones y espera el plazo completo.");
                row.State="resolved";
                return Publish("resolve");
            case "close":
                Check(state=="review" && data.ReviewUntil<=now && input.Confirmed,"El plazo está abierto o hay una impugnación pendiente.");
                Check(last?.Kind=="decide" && last.DeliveredAt!=null,"Falta la constancia de entrega de la decisión.");
                var final=Replace(last! with {ClosureId=Guid.NewGuid(), ClosedAt=now, Outcome=Result(last!.Outcome)});
                row.State="closed";
                return final;
            default: throw new BusinessException("Actuación no válida.");
        }
        return null;
    }
}
