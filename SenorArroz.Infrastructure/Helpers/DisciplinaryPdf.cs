using System.Globalization;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using QRCoder;
using SenorArroz.Application.Features.Discipline;
using SenorArroz.Domain.Entities;

namespace SenorArroz.Infrastructure.Helpers;

public static class DisciplinaryPdf
{
    private const double Left = 45, Width = 522, Right = Left + Width, Bottom = 711;
    private static readonly CultureInfo Spanish = CultureInfo.GetCultureInfo("es-CO");

    public static byte[] Render(DisciplinaryCase row, CaseContent data, CasePublication? issued = null, string? evidenceUrl = null)
    {
        InvoicePdf.EnsureFonts();
        using var doc = new PdfDocument();
        using var stream = typeof(DisciplinaryPdf).Assembly.GetManifestResourceStream("SenorArroz.Infrastructure.Assets.SenorArroz.png")!;
        using var logo = XImage.FromStream(stream);
        var preview = issued == null && row.State is "draft" or "amending";
        var warning = issued?.Kind == "warn" || preview && data.DraftKind == "warn";
        var title = issued?.Kind switch
        {
            "warn" => "Llamado de atención escrito",
            null when warning => "Borrador de llamado de atención",
            null when preview => "Borrador de apertura",
            "approve" => "Apertura de proceso disciplinario",
            "receipt" => "Constancia de entrega",
            "deadline" => "Plazo de respuesta",
            "verbal" => "Acta de descargos verbales",
            "response" => "Acuse de descargos",
            "decide" => "Decisión motivada",
            "appeal" => "Acuse de impugnación",
            "resolve" => "Resolución de impugnación",
            "requestVerbal" => "Solicitud de diligencia verbal",
            _ => "Reporte de novedad"
        };
        doc.Info.Title = title;
        doc.Info.Author = "El Señor Arroz";
        var date = (issued?.At ?? row.UpdatedAt).AddHours(-5);
        var version = issued?.Version ?? row.Version;
        var reference = row.Id.ToString("N")[..8].ToUpperInvariant();
        var ink = new XSolidBrush(XColor.FromArgb(24, 42, 54));
        var muted = new XSolidBrush(XColor.FromArgb(74, 96, 109));
        var green = new XSolidBrush(XColor.FromArgb(0, 94, 73));
        var tint = new XSolidBrush(XColor.FromArgb(236, 246, 242));
        var amber = new XSolidBrush(XColor.FromArgb(168, 66, 8));
        var separator = new XPen(XColor.FromArgb(190, 209, 207), .7);
        var heading = new XFont("Vera Serif", 21);
        var brand = new XFont("InvoiceVera", 13, XFontStyleEx.Bold);
        var bold = new XFont("InvoiceVera", 10.7, XFontStyleEx.Bold);
        var body = new XFont("InvoiceVera", 10.3);
        var label = new XFont("InvoiceVera", 9.3, XFontStyleEx.Bold);
        var small = new XFont("InvoiceVera", 9.2);
        var footer = new XFont("InvoiceVera", 8.1);
        XGraphics g = null!;
        double y = 0;

        void RightText(string text, XFont font, XBrush brush, double baseline) =>
            g.DrawString(text, font, brush, Right - g.MeasureString(text, font).Width, baseline);

        List<string> Wrap(string text, XFont font, double width)
        {
            var lines = new List<string>();
            foreach (var paragraph in text.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var line = "";
                foreach (var word in paragraph.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                {
                    var candidate = line.Length == 0 ? word : line + " " + word;
                    if (g.MeasureString(candidate, font).Width <= width)
                    {
                        line = candidate;
                        continue;
                    }
                    if (line.Length != 0) lines.Add(line);
                    line = word;
                    if (g.MeasureString(word, font).Width <= width) continue;
                    line = "";
                    foreach (var rune in word.EnumerateRunes())
                    {
                        if (g.MeasureString(line + rune, font).Width > width)
                        {
                            lines.Add(line);
                            line = "";
                        }
                        line += rune;
                    }
                }
                if (line.Length != 0) lines.Add(line);
            }
            return lines;
        }

        static string Stamp(DateTime instant) => instant.AddHours(-5).ToString("d 'de' MMMM 'de' yyyy  ·  HH:mm", Spanish);

        void Delivery(CasePublication publication)
        {
            if (publication.Delivery is not { } delivery || publication.DeliveredAt is not { } received) return;
            var name = publication.Kind switch { "warn" => "Llamado escrito", "approve" => "Apertura", "decide" => "Decisión", _ => "Resolución" };
            var channel = delivery.Channel == "Personal" ? "Entrega personal" : "Entrega por portal privado";
            g.DrawString($"{name} v{publication.Version}  ·  {channel}", label, green, Left, y + 16);
            g.DrawString(Stamp(received), small, ink, Left, y + 30);
            if (publication.Kind is "resolve" or "warn")
            {
                RightText("Cierre del expediente", label, green, y + 16);
                RightText(Stamp(publication.ClosedAt!.Value), small, ink, y + 30);
            }
            else
            {
                RightText(publication.Kind == "approve" ? "Plazo inicial de descargos" : "Plazo de impugnación", label, green, y + 16);
                RightText(delivery.Until is { } until ? "Hasta el " + Stamp(until) : "Inicio pendiente de confirmar", small, ink, y + 30);
            }
            y += 41;
            g.DrawLine(separator, Left, y, Right, y);
        }

        void Page()
        {
            g?.Dispose();
            var page = doc.AddPage();
            page.Width = XUnit.FromPoint(612);
            page.Height = XUnit.FromPoint(792);
            g = XGraphics.FromPdfPage(page);
            g.DrawImage(logo, Left - 9, 17, 61, 61);
            g.DrawString("El Señor Arroz", brand, ink, Left + 54, 43);
            var branch = Wrap(data.Branch, small, 230);
            for (int i = 0; i < branch.Count; i++) g.DrawString(branch[i], small, muted, Left + 54, 60 + 12 * i);
            RightText(preview ? "Vista previa · Sin aprobar ni entregar" : issued == null ? "Borrador privado · Sin comunicar" : "Comunicación privada",
                label, issued == null ? amber : green, 42);
            RightText($"Expediente {reference}   /   Versión {version}", small, muted, 60);
            y = 80 + Math.Max(0, branch.Count - 1) * 12;
            g.DrawLine(separator, Left, y, Right, y);
            if (doc.PageCount > 1)
            {
                g.DrawString(title, bold, ink, Left, y + 22);
                RightText("Continuación", small, muted, y + 22);
                y += 40;
                return;
            }
            g.DrawString(title, heading, ink, Left, y + 37);
            y += 63;
            RightText(date.ToString("d 'de' MMMM 'de' yyyy", Spanish), body, muted, y);
            foreach (var line in Wrap("Para " + row.Employee, bold, 330))
            {
                g.DrawString(line, bold, ink, Left, y);
                y += 16;
            }
            g.DrawLine(separator, Left, y, Right, y);
            if (issued != null) Delivery(issued);
            y += issued?.Delivery == null ? 17 : 13;
        }

        void Keep(double height)
        {
            if (y + height > Bottom) Page();
        }

        void Section(string text)
        {
            Keep(70);
            y += 13;
            g.DrawString(text, bold, green, Left, y + 11);
            y += 21;
        }

        void Paragraph(string? text, double inset = 0, bool secondary = false, double reserve = 0, double rightInset = 0)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            var font = secondary ? small : body;
            var step = secondary ? 14 : 16.5;
            var lines = Wrap(text, font, Width - inset - rightInset);
            for (int i = 0; i < lines.Count; i++)
            {
                var remaining = lines.Count - i;
                Keep(remaining <= 2 ? step * remaining + reserve : step);
                g.DrawString(lines[i], font, secondary ? muted : ink, Left + inset, y + font.Size);
                y += step;
            }
            y += 3;
        }

        void Transcript(string text)
        {
            var count = 0;
            foreach (var raw in text.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var line = raw.Trim();
                var question = line.StartsWith("Pregunta:", StringComparison.OrdinalIgnoreCase);
                var answer = line.StartsWith("Respuesta:", StringComparison.OrdinalIgnoreCase);
                if (question || answer) line = line[(line.IndexOf(':') + 1)..].TrimStart();
                else
                {
                    question = line.Contains(" preguntó ", StringComparison.OrdinalIgnoreCase) || line.StartsWith('¿');
                    answer = !question && line.Contains(" respondió ", StringComparison.OrdinalIgnoreCase);
                }
                if (!question && !answer)
                {
                    Paragraph(line, reserve: 40);
                    y += 6;
                    continue;
                }
                var font = question ? bold : body;
                var lines = Wrap(line, font, Width - 95);
                if (lines.Count == 0) continue;
                Keep(Math.Min(130, 15 + lines.Count * 16 + (question ? 34 : 0)));
                if (question)
                {
                    y += 6;
                    g.DrawLine(separator, Left, y, Right, y);
                    y += 10;
                }
                else y += 5;
                g.DrawString(question ? $"Pregunta {++count}" : "Respuesta", label, question ? green : muted, Left, y + 10);
                foreach (var value in lines)
                {
                    Keep(16);
                    g.DrawString(value, font, ink, Left + 95, y + 11);
                    y += 16;
                }
                y += 6;
            }
        }

        void Highlight(string caption, string text, double reserve = 0)
        {
            var lines = Wrap(text, body, Width - 32);
            for (int first = 0; first < lines.Count;)
            {
                var total = 46 + (lines.Count - first) * 16;
                if (total + reserve < 560) Keep(16 + total + reserve);
                else Keep(110);
                y += 16;
                int count = Math.Min(lines.Count - first, (int)((Bottom - y - 46) / 16));
                if (lines.Count - first - count == 1 && count > 1) count--;
                var height = 46 + count * 16;
                g.DrawRoundedRectangle(tint, Left, y, Width, height, 12, 12);
                g.DrawString(caption, bold, green, Left + 16, y + 22);
                for (var i = 0; i < count; i++)
                    g.DrawString(lines[first + i], body, ink, Left + 16, y + 41 + i * 16);
                y += height;
                first += count;
            }
        }

        void EvidenceLink(string link, string caption)
        {
            using var code = QRCodeGenerator.GenerateQrCode(link, QRCodeGenerator.ECCLevel.M);
            InvoicePdf.DrawQr(g, code, Right - 64, y, 64);
            var page = doc.Pages[doc.PageCount - 1];
            page.AddWebLink(new PdfRectangle(g.Transformer.WorldToDefaultPage(new XRect(Right - 64, y, 64, 64))), link);
            var width = g.MeasureString(caption, label).Width;
            g.DrawString(caption, label, green, Left, y + 10);
            g.DrawLine(new XPen(XColor.FromArgb(0, 94, 73), .6), Left, y + 12, Left + width, y + 12);
            page.AddWebLink(new PdfRectangle(g.Transformer.WorldToDefaultPage(new XRect(Left, y, width, 15))), link);
            g.DrawString("Solicite el código en el enlace o pida copia en la sede.", small, muted, Left + width + 10, y + 10);
        }

        Page();
        var hasStay = data.Facts.Any(f => f.StayContext != null);
        if (!warning && (preview || issued?.Kind == "approve") && !hasStay)
            Paragraph("Abrimos una investigación sobre los hechos descritos a continuación. La valoración es provisional. Antes de decidir, escucharemos su versión y revisaremos las pruebas.");
        if (issued?.ClosedAt is { } closed && CaseProcedure.ResultLabel(issued.Outcome) is { } result)
        {
            Highlight("Resultado definitivo  ·  Expediente cerrado", result, 72);
            Section(issued.Kind == "resolve" ? "Fundamento de la resolución" : "Decisión definitiva");
            Paragraph(issued.Text, reserve: 45);
            if (issued.Kind == "decide") Paragraph($"Cierre sin impugnación el {Stamp(closed)} (Colombia).", secondary: true);
        }
        else if (issued?.Kind is "decide" or "resolve") Highlight("Resultado", issued.Text);
        if (issued == null || issued.Kind is "warn" or "approve" or "decide")
        {
            for (int i = 0; i < data.Facts.Count; i++)
            {
                var fact = data.Facts[i];
                var day = fact.Day?.ToString("d 'de' MMMM 'de' yyyy", Spanish) ?? "Fecha por confirmar";
                var subject = data.Facts.Count > 1 ? $"Hecho {i + 1}" : issued?.Kind == "decide" ? "Hecho revisado" : warning ? "Hecho observado" : "Hecho que se revisa";
                Section($"{subject}   ·   {day}");
                Paragraph(string.IsNullOrWhiteSpace(fact.Story) ? "Relato pendiente" : fact.Story);
                if (issued?.Kind == "decide")
                {
                    Paragraph("Fundamento en el RIT · " + string.Join(", ", fact.Articles.Select(c => "Art. " + c)), secondary: true);
                    Section("Valoración de las pruebas y los descargos");
                    Paragraph(issued.Findings[i]);
                    continue;
                }
                if (fact.StayContext is { } stay)
                {
                    var link = issued == null || evidenceUrl == null ? null : $"{evidenceUrl}/evidencia/{i + 1}";
                    var margin = link == null ? 0 : 70;
                    Keep(74);
                    var top = y;
                    var firstPage = doc.PageCount;
                    if (link != null)
                    {
                        EvidenceLink(link, "Abrir evidencia GPS");
                        y += 18;
                    }
                    if (stay.Orders.Length == 0) Paragraph("Sin pedido vinculado a la permanencia.", rightInset: margin);
                    foreach (var order in stay.Orders)
                    {
                        Keep(35);
                        Paragraph($"{order.Label}  ·  {order.Address ?? "Dirección no registrada"}", secondary: true, rightInset: margin);
                    }
                    if (link != null && doc.PageCount == firstPage) y = Math.Max(y, top + 65);
                    Paragraph($"Almuerzo · {stay.Lunch}     /     Permisos · {stay.Leave}");
                    Paragraph(stay.Assessment);
                    var consult = link == null ? " · Consulte la evidencia en la sede." : "";
                    Paragraph($"Registro GPS #{fact.IncidentId} · {fact.Observation}{consult}", secondary: true);
                }
                else Paragraph(fact.Observation, secondary: true);
                if (fact.Articles.Length > 0)
                {
                    Keep(82);
                    Section(warning ? "Reglamento interno de trabajo" : "Posible falta y fundamento en el reglamento");
                    foreach (var code in fact.Articles)
                    {
                        var rule = Regulation.Catalog[code];
                        Keep(37);
                        g.DrawString($"Art. {code}", label, ink, Left, y + 10);
                        g.DrawString($"Pág. {rule.Page}", small, muted, Left, y + 24);
                        var start = y;
                        Paragraph(rule.Text.TrimEnd().TrimEnd('.') + ".", 81);
                        y = Math.Max(start + 32, y) + 3;
                    }
                }
                var files = data.Files.Where(x => x.FactId == fact.Id).Select(x => x.Name).ToList();
                if (fact.IncidentId.HasValue && fact.StayContext == null) files.Add($"Tramo de seguimiento {fact.IncidentId}");
                if (files.Count == 0) continue;
                Section(issued == null ? "Soportes del reporte" : "Pruebas que acompañan esta comunicación");
                for (int j = 0; j < files.Count; j++)
                {
                    Keep(34);
                    g.DrawString($"{j + 1}.", label, ink, Left, y + 10);
                    Paragraph(files[j], 21);
                }
            }
        }

        if (!hasStay && data.Files.Count > 0 && evidenceUrl != null && issued?.Kind is "warn" or "approve")
        {
            Keep(90);
            y += 12;
            EvidenceLink(evidenceUrl, "Consultar soportes");
            y += 66;
        }
        switch (issued?.Kind)
        {
            case "warn":
            case null when warning:
                Highlight("Qué debe corregir", issued?.Text ?? (string.IsNullOrWhiteSpace(data.Guidance) ? "Orientación pendiente" : data.Guidance), 115);
                y += 12;
                Paragraph("Este llamado es una medida de orientación del artículo 122, parágrafo 1 del RIT. No impone sanción ni requiere descargos. Recibirlo no implica aceptar los hechos. Puede aclararlos o solicitar los soportes en la sede.", secondary: true, reserve: 44);
                break;
            case null when !preview:
                Highlight("Borrador pendiente de revisión", $"Dispondrá de {data.DefenseDays} días hábiles para sus descargos. Este borrador no inicia el plazo ni implica una sanción.");
                break;
            case null:
            case "approve":
                if (issued != null) Paragraph(issued.Text);
                var term = issued?.Delivery?.Until == null
                    ? $"El plazo ordinario es de {data.DefenseDays} días hábiles desde el día hábil siguiente a la entrega completa. "
                    : "";
                if(issued is {Delivery:null,VacationUntil:{} end})
                    term = $"Tiene {data.DefenseDays} días hábiles desde el día hábil siguiente a la entrega completa o al fin de vacaciones ({end:dd/MM/yyyy}), lo que ocurra después. ";
                var options = "Puede responder, aportar o controvertir pruebas en la sede o en Mi caso, o solicitar una diligencia verbal con acta.";
                var decision = hasStay ? " Si no responde, se valorarán las pruebas entregadas. Solo podrá sancionarse una falta demostrada." : "";
                Highlight(hasStay ? "Explique el motivo de la permanencia" : "Cómo presentar sus descargos", term + options + decision, 82);
                y += 12;
                Paragraph(preview
                    ? "Esta vista previa no inicia el plazo ni implica una sanción. Revise el contenido antes de aprobar la apertura."
                    : "Si falta un anexo, avise a la administración de la sede. Puede solicitar ajustes de accesibilidad y acompañamiento sindical cuando corresponda.", secondary: true, reserve: 40);
                break;
            case "decide":
                Highlight(issued.ClosedAt.HasValue ? "Información de impugnación al emitir la decisión" : "Cómo impugnar la decisión", issued.Review!, 42);
                break;
            case "resolve":
                break;
            case "receipt":
            case "deadline":
                Highlight(issued.Kind == "receipt" ? "Entrega y plazo" : "Plazo para responder", issued.Text, 52);
                break;
            default:
                Section(issued.Kind switch
                {
                    "requestVerbal" => "Solicitud recibida",
                    "verbal" => "Transcripción de la diligencia",
                    "appeal" => "Motivos de la impugnación",
                    _ => "Versión del trabajador"
                });
                if (issued.Kind == "verbal") Transcript(issued.Text);
                else Paragraph(issued.Text, reserve: 49);
                if (issued.Kind is "response" or "appeal" or "verbal" && data.Responses.Count > 0)
                {
                    Section("Soportes recibidos");
                    foreach (var item in data.Responses) Paragraph(item.Name, reserve: 49);
                }
                break;
        }

        if (!string.IsNullOrWhiteSpace(issued?.Signer))
        {
            var signature = Wrap(issued.Signer, label, Width);
            Keep(23 + signature.Count * 14);
            y += 23;
            foreach (var line in signature)
            {
                g.DrawString(line, label, ink, Left, y + 10);
                y += 14;
            }
        }
        var identity = Wrap($"{data.Employer} / RIT {data.Regulation}", footer, Width - 90);
        if (identity.Count > 2)
        {
            Paragraph(data.Employer, secondary: true);
            identity = [$"Reglamento Interno de Trabajo   /   {data.Regulation}"];
        }
        g.Dispose();
        for (int i = 0; i < doc.PageCount; i++)
        {
            using var page = XGraphics.FromPdfPage(doc.Pages[i], XGraphicsPdfPageOptions.Append);
            page.DrawLine(separator, Left, 731, Right, 731);
            for (int line = 0; line < identity.Count; line++)
                page.DrawString(identity[line], footer, muted, Left, 749 + 11 * line);
            page.DrawString($"Exp. {row.Id:N}   ·   {date:dd/MM/yyyy HH:mm} (Colombia)", footer, muted, Left, 752 + 11 * identity.Count);
            var number = $"Página {i + 1} de {doc.PageCount}";
            page.DrawString(number, label, muted, Right - page.MeasureString(number, label).Width, 749);
        }
        using var output = new MemoryStream();
        doc.Save(output, false);
        return output.ToArray();
    }
}
