using PdfSharp.Drawing;
using PdfSharp.Pdf;
using SenorArroz.Application.Features.Discipline;
using SenorArroz.Domain.Entities;

namespace SenorArroz.Infrastructure.Helpers;

public static class DisciplinaryPdf
{
    public static byte[] Render(DisciplinaryCase row, CaseContent data, CasePublication? issued = null)
    {
        InvoicePdf.EnsureFonts();
        using var doc = new PdfDocument();
        var regular = new XFont("InvoiceVera", 10);
        var bold = new XFont("InvoiceVera", 10, XFontStyleEx.Bold);
        var title = new XFont("InvoiceVera", 17, XFontStyleEx.Bold);
        var green = new XSolidBrush(XColor.FromArgb(0, 90, 72));
        XGraphics gfx = null!;
        double y = 0;
        string heading = issued==null ? "Borrador privado · Sin comunicar" :
            $"Documento privado · {issued.At.AddHours(-5):dd/MM/yyyy HH:mm} · Colombia";
        void Page()
        {
            gfx?.Dispose();
            var page = doc.AddPage();
            page.Width = XUnit.FromPoint(612);
            page.Height = XUnit.FromPoint(792);
            gfx = XGraphics.FromPdfPage(page);
            gfx.DrawString(heading, bold, green, 43, 43);
            gfx.DrawString($"Exp. {row.Id:N}  ·  v{issued?.Version??row.Version}  ·  Pág. {doc.PageCount}", regular, XBrushes.DimGray, 43, 758);
            gfx.DrawLine(new XPen(green.Color), 43, 53, 569, 53);
            y = 77;
        }
        void Write(string text, XFont? face = null)
        {
            var font = face ?? regular;
            void Line(string value)
            {
                if (y > 722) Page();
                gfx.DrawString(value, font, font == regular ? XBrushes.Black : green, 43, y);
                y += font.Size + 4;
            }
            var line = "";
            foreach (var word in text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            {
                if (gfx.MeasureString(line + word, font).Width > 520 && line.Length > 0)
                {
                    Line(line);
                    line = "";
                }
                if (gfx.MeasureString(word, font).Width <= 520)
                {
                    line += word + " ";
                    continue;
                }
                foreach (var c in word)
                {
                    if (gfx.MeasureString(line + c, font).Width > 520) { Line(line); line = ""; }
                    line += c;
                }
                line += " ";
            }
            if (line.Length > 0) Line(line);
            y += 4;
        }
        Page();
        Write(issued?.Kind switch {
            "receipt"=>"Constancia de entrega","deadline"=>"Plazo de respuesta","approve"=>"Apertura de proceso disciplinario","verbal"=>"Acta de descargos verbales",
            "response"=>"Acuse de descargos","decide"=>"Decisión motivada","appeal"=>"Acuse de impugnación",
            "resolve"=>"Resolución de impugnación","requestVerbal"=>"Solicitud de diligencia verbal",
            _=>"Reporte de novedad"},title);
        Write($"{data.Employer} · {data.Branch}");
        Write($"Para {row.Employee} · RIT {data.Regulation}",bold);
        int n = 0;
        if (issued?.Kind=="approve") Write("Se abre una investigación sobre los hechos siguientes. La calificación es provisional y usted puede controvertirla.");
        if (issued==null || issued.Kind is "approve" or "decide")
        foreach (var fact in data.Facts)
        {
            Write($"Hecho {++n} · {fact.Day?.ToString("dd/MM/yyyy") ?? "Fecha por confirmar"}",bold);
            Write(string.IsNullOrWhiteSpace(fact.Story) ? "Relato pendiente" : fact.Story);
            if (issued?.Kind=="decide")
            {
                Write("Fundamento · " + string.Join(", ",fact.Articles.Select(code=>"Art. "+code)));
                Write("Valoración de la prueba y de los descargos",bold);
                Write(issued.Findings[n-1]);
                continue;
            }
            if (!string.IsNullOrWhiteSpace(fact.Observation)) Write(fact.Observation);
            foreach (var code in fact.Articles) Write($"Art. {code} (p. {Regulation.Catalog[code].Page}). {Regulation.Catalog[code].Text}");
            var files = data.Files.Where(x=>x.FactId==fact.Id).Select(x=>x.Name).ToList();
            if (fact.IncidentId.HasValue) files.Add($"Tramo de seguimiento {fact.IncidentId}");
            if (files.Count>0) Write("Anexos · " + string.Join(", ",files));
        }
        if(issued==null) Write("Pendiente de valoración. Este borrador no implica una sanción ni inicia plazos.");
        else
        {
            if(issued.Kind=="approve")
            {
                Write("Cómo presentar sus descargos",bold);
                Write("Puede controvertir las pruebas, aportar soportes o pedir una diligencia verbal con acta en la administración de la sede o en Mi caso si está habilitado. Dispone de al menos cinco días hábiles desde la entrega completa. Verifique la fecha final en la constancia de entrega. Si falta un anexo, avise a la sede. Puede pedir ajustes de accesibilidad y acompañamiento sindical cuando corresponda.");
            }
            Write(issued.Text);
            if(issued.Kind=="decide") { Write("Impugnación",bold); Write(issued.Review!); }
            if(issued.Kind is "response" or "appeal" or "verbal")
                foreach(var item in data.Responses)Write("Soporte recibido · "+item.Name);
            Write(issued.Signer,bold);
        }
        gfx.Dispose();
        using var output = new MemoryStream();
        doc.Save(output,false);
        return output.ToArray();
    }
}
