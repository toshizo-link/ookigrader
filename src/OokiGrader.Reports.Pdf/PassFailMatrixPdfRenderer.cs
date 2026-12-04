using PdfSharp.Drawing;
using PdfSharp.Pdf;

namespace OokiGrader.Reports.Pdf;

public sealed record PassFailMatrixPdfRow(string? StudentNumber, IReadOnlyDictionary<int, bool?> Results);

public static class PassFailMatrixPdfRenderer
{
    private const int ColumnsPerBand = 5;
    private const double Margin = 32;
    private const double NumberWidth = 112;
    private const double LineHeight = 12;

    public static byte[] Render(IReadOnlyList<string> titles, IReadOnlyList<PassFailMatrixPdfRow> rows,
        CancellationToken cancellationToken = default)
    {
        NotoSansJpFontResolver.EnsureRegistered();
        using var document = new PdfDocument();
        document.Info.Title = "合否表";
        document.Info.Elements.Remove("/CreationDate");
        var regular = new XFont(NotoSansJpFontResolver.FamilyName, 9);
        var bold = new XFont(NotoSansJpFontResolver.FamilyName, 9, XFontStyleEx.Bold);
        var header = new XSolidBrush(XColor.FromArgb(23, 89, 99));
        var border = new XPen(XColor.FromArgb(180, 195, 197), 0.5);
        var ink = new XSolidBrush(XColor.FromArgb(23, 42, 44));
        var fail = new XSolidBrush(XColor.FromArgb(145, 43, 45));

        for (int first = 0; first < titles.Count; first += ColumnsPerBand)
        {
            var count = Math.Min(ColumnsPerBand, titles.Count - first);
            // Avoid printing whole sheets of dashes when different cohorts take different sets of tests.
            var bandRows = rows.Chunk(24).Where(group => group.Any(row =>
                Enumerable.Range(first, count).Any(row.Results.ContainsKey))).SelectMany(group => group).ToArray();
            for (int cursor = 0; cursor < bandRows.Length;)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var page = document.AddPage();
                page.Size = PdfSharp.PageSize.A4;
                if (titles.Count > 3) page.Orientation = PdfSharp.PageOrientation.Landscape;
                using var graphics = XGraphics.FromPdfPage(page);
                var tableWidth = page.Width.Point - 2 * Margin;
                var width = (tableWidth - NumberWidth) / count;
                var labels = titles.Skip(first).Take(count).Select(title =>
                    ResultPdfRenderer.WrapText(graphics, title.ReplaceLineEndings(" "), bold, width - 10)).ToArray();
                var height = Math.Max(26, labels.Max(label => label.Count) * LineHeight + 8);
                double y = Margin;
                graphics.DrawRectangle(header, Margin, y, tableWidth, height);
                DrawCell(graphics, ["生徒番号"], bold, XBrushes.White, Margin, y, NumberWidth, height);
                for (int col = 0; col < count; col++)
                    DrawCell(graphics, labels[col], bold, XBrushes.White, Margin + NumberWidth + width * col, y, width, height);
                y += height;
                int firstRowOnPage = cursor;
                while (cursor < bandRows.Length)
                {
                    var row = bandRows[cursor];
                    var number = ResultPdfRenderer.WrapText(graphics, row.StudentNumber?.ReplaceLineEndings(" ") ?? "-", regular, NumberWidth - 8);
                    var rowHeight = Math.Max(22, number.Count * LineHeight + 6);
                    if (cursor > firstRowOnPage && y + rowHeight > page.Height.Point - Margin) break;
                    graphics.DrawRectangle(border, Margin, y, tableWidth, rowHeight);
                    DrawCell(graphics, number, regular, ink, Margin, y, NumberWidth, rowHeight);
                    for (int col = 0; col < count; col++)
                    {
                        var x = Margin + NumberWidth + col * width;
                        var status = row.Results.TryGetValue(first + col, out var value)
                            ? value switch { true => "合格", false => "不合格", null => "判定なし" } : "-";
                        graphics.DrawLine(border, x, y, x, y + rowHeight);
                        graphics.DrawString(status, regular, value == false ? fail : ink,
                            new XRect(x, y, width, rowHeight), XStringFormats.Center);
                    }
                    cursor++;
                    y += rowHeight;
                }
            }
        }
        using var output = new MemoryStream();
        document.Save(output, closeStream: false);
        return output.ToArray();
    }

    private static void DrawCell(XGraphics graphics, List<string> lines, XFont font, XBrush brush,
        double x, double y, double width, double height)
    {
        var top = y + (height - lines.Count * LineHeight) / 2;
        for (var i = 0; i < lines.Count; i++)
            graphics.DrawString(lines[i], font, brush, new XRect(x + 3, top + i * LineHeight, width - 6, LineHeight),
                XStringFormats.Center);
    }
}
