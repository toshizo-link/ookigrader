using PdfSharp.Drawing;
using PdfSharp.Pdf;

namespace OokiGrader.Reports.Pdf;

public sealed partial class ResultPdfRenderer
{
    private static void DrawHistory(PdfDocument document, List<PageCanvas> pages, ref PageCanvas canvas,
        ResultReportDocument report, ReportFonts fonts)
    {
        if (report.History is not { } history || history.Rows.All(row => row.Cells.Count == 0))
        {
            return;
        }

        var title = WrapText(canvas.Graphics, $"合否の記録　｜　{history.SeriesName}", fonts.Body, ContentWidth);
        var cells = history.Rows.SelectMany(row => row.Cells);
        var legend = "○ 合格　× 不合格　空欄は結果なし";
        if (cells.Any(cell => cell.Attempts.Contains(null))) legend += "　－ 判定なし";
        if (cells.Any(cell => cell.Attempts.Count > 1)) legend += "　同じ回は左から受験順";
        const double titleLineHeight = 15;
        var headingHeight = titleLineHeight * title.Count + 17;
        var drawHeading = true;
        foreach (var row in history.Rows.Where(row => row.Cells.Count > 0))
        {
            // Long test titles need more room than numbered rounds such as 上12回.
            var layoutGraphics = canvas.Graphics;
            var maxLabelWidth = row.Cells.Max(cell => layoutGraphics.MeasureString(
                NormalizeVisibleText(cell.Label).Replace('\n', ' '), fonts.Small).Width);
            var preferredWidth = Math.Clamp(maxLabelWidth + 9, 40, ContentWidth / 3);
            var columns = Math.Min(row.Cells.Count, Math.Min(12, (int)(ContentWidth / preferredWidth)));
            var width = ContentWidth / columns;
            foreach (var band in row.Cells.Chunk(columns))
            {
                var graphics = canvas.Graphics;
                var labels = band.Select(cell => WrapText(graphics, cell.Label, fonts.Small, width - 6)).ToArray();
                var labelHeight = 6 + labels.Max(lines => lines.Count) * 10;
                const double markPitch = 11;
                const double lineHeight = 15;
                var marksPerLine = Math.Max(1, (int)((width - 5) / markPitch));
                var lines = Math.Max(1, (band.Max(cell => cell.Attempts.Count) + marksPerLine - 1) / marksPerLine);
                for (var offset = 0; offset < lines;)
                {
                    var required = labelHeight + lineHeight + 5 + (drawHeading ? headingHeight : 0);
                    if (canvas.Y + required > ContentBottom)
                    {
                        canvas = AddPage(document, pages, report, fonts);
                        drawHeading = true;
                    }
                    if (drawHeading)
                    {
                        DrawLines(canvas.Graphics, title, fonts.Body, new XSolidBrush(Ink), MarginLeft, canvas.Y, titleLineHeight);
                        canvas.Y += titleLineHeight * title.Count;
                        canvas.Graphics.DrawString(legend, fonts.Small, new XSolidBrush(MutedInk),
                            new XPoint(MarginLeft, canvas.Y + 10));
                        canvas.Y += 17;
                        drawHeading = false;
                    }

                    var capacity = (int)((ContentBottom - canvas.Y - labelHeight - 5) / lineHeight);
                    var count = Math.Min(lines - offset, Math.Max(1, capacity));
                    var marksHeight = 5 + lineHeight * count;
                    for (var col = 0; col < band.Length; col++)
                    {
                        var x = MarginLeft + col * width;
                        var pen = new XPen(Border, 0.55);
                        canvas.Graphics.DrawRectangle(pen, new XSolidBrush(AccentPale), x, canvas.Y, width, labelHeight);
                        for (var i = 0; i < labels[col].Count; i++)
                        {
                            canvas.Graphics.DrawString(labels[col][i], fonts.Small, new XSolidBrush(Ink),
                                new XRect(x + 2, canvas.Y + 2 + 10 * i, width - 4, 11), XStringFormats.Center);
                        }
                        var y = canvas.Y + labelHeight;
                        canvas.Graphics.DrawRectangle(pen, XBrushes.White, x, y, width, marksHeight);
                        var attempts = band[col].Attempts;
                        for (var i = 0; i < count; i++)
                        {
                            var start = (offset + i) * marksPerLine;
                            var visible = Math.Min(marksPerLine, attempts.Count - start);
                            var left = x + (width - visible * markPitch) / 2;
                            for (var mark = 0; mark < visible; mark++)
                            {
                                var (symbol, ink) = attempts[start + mark] switch
                                {
                                    true => ("○", PassInk),
                                    false => ("×", FailInk),
                                    null => ("－", MutedInk),
                                };
                                canvas.Graphics.DrawString(symbol, fonts.Body, new XSolidBrush(ink),
                                    new XRect(left + mark * markPitch, y + 2 + i * lineHeight, markPitch, lineHeight),
                                    XStringFormats.Center);
                            }
                        }
                    }
                    canvas.Y += labelHeight + marksHeight + 4;
                    offset += count;
                }
            }
        }
        canvas.Y += 10;
    }
}
