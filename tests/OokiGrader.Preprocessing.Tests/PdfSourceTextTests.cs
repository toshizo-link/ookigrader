using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace OokiGrader.Preprocessing.Tests;

public sealed class PdfSourceTextTests
{
    [Fact]
    public void ReadsRequestedOriginalPageAndPreservesPrintedAnswerSpaces()
    {
        using var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        builder.AddPage(300, 300).AddText("First page", 12, new PdfPoint(10, 260), font);
        var page = builder.AddPage(300, 300);
        page.AddText("(1) Heading", 12, new PdfPoint(10, 260), font);
        page.AddText("A        B", 12, new PdfPoint(10, 230), font);
        page.AddText("C", 12, new PdfPoint(220, 230), font);
        using var stream = new MemoryStream(builder.Build());
        stream.Position = stream.Length;

        var result = Assert.Single(PdfSourceText.Read(stream, 2, 2));

        Assert.Equal(2, result.Key);
        Assert.Equal("(1) Heading\nA        B C", result.Value);
        Assert.Equal(stream.Length, stream.Position);
    }

    [Fact]
    public void SkipsPagesWithNoTextOrAnInvisibleOcrLayer()
    {
        using var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        builder.AddPage(300, 300);
        var page = builder.AddPage(300, 300);
        page.SetTextRenderingMode(TextRenderingMode.Neither);
        page.AddText("hidden OCR", 12, new PdfPoint(10, 260), font);
        using var stream = new MemoryStream(builder.Build());

        Assert.Empty(PdfSourceText.Read(stream, 1, 2));
    }

    [Fact]
    public void UndecodablePdfReturnsNoTextAndDoesNotConsumeTheStream()
    {
        using var source = new MemoryStream("%PDF-broken"u8.ToArray());
        source.Position = 2;

        Assert.Empty(PdfSourceText.Read(source, 1, 1));
        Assert.Equal(2, source.Position);
        Assert.Throws<OperationCanceledException>(() =>
            PdfSourceText.Read(source, 1, 1, new CancellationToken(canceled: true)));
    }
}
