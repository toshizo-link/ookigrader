using System.Text;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;

namespace OokiGrader.Preprocessing;

/// <summary>Reads visible, horizontal text from the original PDF, indexed by its one-based page numbers.</summary>
public static class PdfSourceText
{
    private const int MaxCharactersPerPage = 32_768;
    private const int MaxCharactersPerRange = 1_000_000;

    public static IReadOnlyDictionary<int, string> Read(
        Stream source, int firstPage, int lastPage, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(firstPage);
        ArgumentOutOfRangeException.ThrowIfLessThan(lastPage, firstPage);
        cancellationToken.ThrowIfCancellationRequested();
        var pages = new Dictionary<int, string>();
        if (!source.CanRead || !source.CanSeek || source.Length > PreprocessingOptions.DefaultMaxInputBytes)
        {
            return pages;
        }

        var position = source.Position;
        try
        {
            source.Position = 0;
            using var pdf = PdfDocument.Open(source);
            var end = Math.Min(lastPage, pdf.NumberOfPages);
            var remaining = MaxCharactersPerRange;
            for (var number = firstPage; number <= end; number++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (ReadPage(pdf.GetPage(number), cancellationToken) is { } text)
                {
                    if (text.Length > remaining) break;
                    pages.Add(number, text);
                    remaining -= text.Length;
                }
            }
        }
        // A document can render correctly even if its optional text layer cannot be decoded.
        catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException))
        {
            pages.Clear();
        }
        finally
        {
            source.Position = position;
        }
        return pages;
    }

    private static string? ReadPage(Page page, CancellationToken cancellationToken)
    {
        var letters = page.Letters;
        if (letters.Count is 0 or > MaxCharactersPerPage)
        {
            return null;
        }

        var text = new StringBuilder(letters.Count);
        Letter? previous = null;
        foreach (var letter in letters)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (letter.TextOrientation != TextOrientation.Horizontal ||
                letter.RenderingMode is TextRenderingMode.Neither or TextRenderingMode.NeitherClip ||
                letter.Value.Length == 0 || letter.Value.Contains('\uFFFD', StringComparison.Ordinal) ||
                letter.Value.Any(char.IsControl))
            {
                return null;
            }

            if (previous is not null)
            {
                var size = Math.Max(previous.PointSize, letter.PointSize);
                var baselineChange = Math.Abs(previous.StartBaseLine.Y - letter.StartBaseLine.Y);
                if (baselineChange > size * 0.55)
                {
                    text.Append('\n');
                }
                else if (letter.StartBaseLine.X - previous.EndBaseLine.X > size * 0.25 &&
                    !char.IsWhiteSpace(previous.Value[^1]) && !char.IsWhiteSpace(letter.Value[0]))
                {
                    // Separate adjacent text runs. Only spaces actually encoded by the PDF
                    // can form the wide answer gaps used by the downstream matcher.
                    text.Append(' ');
                }
            }
            text.Append(letter.Value);
            if (text.Length > MaxCharactersPerPage)
            {
                return null;
            }
            previous = letter;
        }
        return text.ToString();
    }
}
