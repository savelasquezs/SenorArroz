using PdfSharp.Drawing;
using PdfSharp.Pdf;
using SenorArroz.Application.Features.Discipline;
using SenorArroz.Domain.Entities;

namespace SenorArroz.Infrastructure.Helpers;

public static class DisciplinaryPdf
{
    public static byte[] Render(DisciplinaryCase row, CaseContent data)
    {
        InvoicePdf.EnsureFonts();
        using var doc = new PdfDocument();
        var regular = new XFont("InvoiceVera", 10);
        var bold = new XFont("InvoiceVera", 10, XFontStyleEx.Bold);
        var title = new XFont("InvoiceVera", 17, XFontStyleEx.Bold);
        var green = new XSolidBrush(XColor.FromArgb(0, 90, 72));
        XGraphics gfx = null!;
        double y = 0;
        string heading = "Borrador privado · Sin comunicar";
        void Page()
        {
            gfx?.Dispose();
            var page = doc.AddPage();
            page.Width = XUnit.FromPoint(612);
            page.Height = XUnit.FromPoint(792);
            gfx = XGraphics.FromPdfPage(page);
            gfx.DrawString(heading, bold, green, 43, 43);
            gfx.DrawString($"Exp. {row.Id:N}  ·  v{row.Version}  ·  Pág. {doc.PageCount}", regular, XBrushes.DimGray, 43, 758);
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
        Write("Reporte de novedad",title);
        Write($"{data.Employer} · {data.Branch}");
        Write($"Para {row.Employee} · RIT {data.Regulation}",bold);
        int n = 0;
        foreach (var fact in data.Facts)
        {
            Write($"Hecho {++n} · {fact.Day?.ToString("dd/MM/yyyy") ?? "Fecha por confirmar"}",bold);
            Write(string.IsNullOrWhiteSpace(fact.Story) ? "Relato pendiente" : fact.Story);
            if (!string.IsNullOrWhiteSpace(fact.Observation)) Write(fact.Observation);
            foreach (var code in fact.Articles) Write($"Art. {code} (p. {Regulation.Catalog[code].Page}). {Regulation.Catalog[code].Text}");
            var files = data.Files.Where(x=>x.FactId==fact.Id).Select(x=>x.Name).ToList();
            if (fact.IncidentId.HasValue) files.Add($"Tramo de seguimiento {fact.IncidentId}");
            if (files.Count>0) Write("Anexos · " + string.Join(", ",files));
        }
        Write("Pendiente de valoración. Este borrador no implica una sanción ni inicia plazos.");
        gfx.Dispose();
        using var output = new MemoryStream();
        doc.Save(output,false);
        return output.ToArray();
    }
}
